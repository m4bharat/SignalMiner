using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using SignalMiner.Application;

namespace SignalMiner.Verification;

public interface ISmtpProbeConnectionFactory
{
    Task<Stream> ConnectAsync(string host, CancellationToken token);
}

public sealed class SmtpProbeConnectionFactory : ISmtpProbeConnectionFactory
{
    public async Task<Stream> ConnectAsync(string host, CancellationToken token)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, token);
        // Connect only to the validated IP, preventing DNS rebinding into local services.
        if (addresses.Length == 0 || addresses.Any(ip => !IsPublicAddress(ip)))
            throw new IOException("Mail host must resolve exclusively to public addresses.");
        foreach (var ip in addresses.Take(3))
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                attempt.CancelAfter(TimeSpan.FromSeconds(8));
                await socket.ConnectAsync(new IPEndPoint(ip, 25), attempt.Token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { socket.Dispose(); }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new IOException("Mail host connection failed.");
    }

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && b[1] == 0x01 &&
                ((b[2] == 0x0d && b[3] == 0xb8) || b[2] < 2)) &&
                !(b[0] == 0x3f && b[1] == 0xff && (b[2] & 0xf0) == 0) &&
                !(b[0] == 0x20 && b[1] == 0x02); // exclude special-purpose ranges and 6to4
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        return !(b[0] is 0 or 10 or 127 || b[0] >= 224 ||
            (b[0] == 100 && b[1] is >= 64 and <= 127) ||
            (b[0] == 169 && b[1] == 254) || (b[0] == 172 && b[1] is >= 16 and <= 31) ||
            (b[0] == 192 && (b[1] == 168 || b[1] == 0 || (b[1] == 0 && b[2] == 2))) ||
            (b[0] == 198 && (b[1] is 18 or 19 || (b[1] == 51 && b[2] == 100))) ||
            (b[0] == 203 && b[1] == 0 && b[2] == 113));
    }
}

public sealed class SmtpMailboxProbe(ISmtpProbeConnectionFactory connections, MailVerificationOptions options) : ISmtpMailboxProbe
{
    public async Task<EmailVerificationResult> ProbeAsync(string host, string email, CancellationToken token)
    {
        // RCPT probes stop before DATA: no message, attachments, credentials or content are sent.
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            await using var connection = await connections.ConnectAsync(host, ct);
            Stream stream = connection;
            SslStream? tls = null;
            try
            {
                if ((await ReadReplyAsync(stream, ct)).Code != 220) return new("unknown", "smtp_greeting_rejected");
                var hello = await CommandAsync(stream, "EHLO " + options.HeloDomain, ct);
                if (hello.Code != 250) return new("unknown", "smtp_helo_rejected");
                if (hello.Text.Split('\n').Any(line => line.Length >= 4 && line[4..].Trim().Equals("STARTTLS", StringComparison.OrdinalIgnoreCase)))
                {
                    if ((await CommandAsync(stream, "STARTTLS", ct)).Code != 220) return new("unknown", "tls_unavailable");
                    tls = new SslStream(stream, leaveInnerStreamOpen: true);
                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, ct);
                    stream = tls;
                    if ((await CommandAsync(stream, "EHLO " + options.HeloDomain, ct)).Code != 250)
                        return new("unknown", "smtp_helo_rejected");
                }
                if ((await CommandAsync(stream, "MAIL FROM:<" + options.ProbeSender + ">", ct)).Code != 250)
                    return new("unknown", "sender_rejected");
                var recipient = await CommandAsync(stream, "RCPT TO:<" + email + ">", ct);
                if (IsMissingMailbox(recipient)) return new("invalid", "mailbox_not_found");
                if (recipient.Code != 250) return Unknown(recipient);

                // A random address in a fresh transaction must be explicitly rejected as nonexistent.
                if ((await CommandAsync(stream, "RSET", ct)).Code != 250 ||
                    (await CommandAsync(stream, "MAIL FROM:<" + options.ProbeSender + ">", ct)).Code != 250)
                    return new("unknown", "catch_all_check_failed");
                var controlEmail = "signalminer-check-" + Guid.NewGuid().ToString("N") + email[email.LastIndexOf('@')..];
                var control = await CommandAsync(stream, "RCPT TO:<" + controlEmail + ">", ct);
                // Close the connection instead of risking a DATA transaction. Nothing is queued.
                if (control.Code == 250) return new("catch-all", "accept_all");
                if (IsMissingMailbox(control)) return new("valid", "mailbox_accepted");
                return new("unknown", "catch_all_check_failed");
            }
            finally { if (tls is not null) await tls.DisposeAsync(); }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new("unknown", "timeout"); }
        catch (SocketException) { return new("unknown", "connection_failed"); }
        catch (System.Security.Authentication.AuthenticationException) { return new("unknown", "tls_failed"); }
        catch (IOException) { return new("unknown", "connection_failed"); }
    }

    private sealed record Reply(int Code, string Text);
    private static bool IsMissingMailbox(Reply reply) => reply.Code is 550 or 553 &&
        Regex.IsMatch(reply.Text, @"(?:^|\s)5\.1\.1(?:\s|$)");
    private static EmailVerificationResult Unknown(Reply reply) => new("unknown",
        reply.Code is >= 400 and < 500 ? "temporary_rejection" : reply.Code == 252 ? "cannot_verify" : "policy_or_mailbox_rejection");

    private static async Task<Reply> CommandAsync(Stream stream, string command, CancellationToken token)
    {
        if (command.Contains('\r') || command.Contains('\n')) throw new IOException("Invalid SMTP command.");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(command + "\r\n"), token);
        await stream.FlushAsync(token);
        return await ReadReplyAsync(stream, token);
    }

    private static async Task<Reply> ReadReplyAsync(Stream stream, CancellationToken token)
    {
        var text = new StringBuilder();
        int? expectedCode = null;
        var one = new byte[1];
        for (var lineIndex = 0; lineIndex < 32; lineIndex++)
        {
            var line = new StringBuilder();
            while (true)
            {
                if (line.Length >= 1024 || await stream.ReadAsync(one, token) == 0) throw new IOException("Invalid SMTP reply.");
                if (one[0] == '\n') break;
                line.Append((char)one[0]);
            }
            var value = line.ToString().TrimEnd('\r');
            if (value.Length < 4 || !int.TryParse(value[..3], out var code) || code is < 200 or > 599 ||
                value[3] is not (' ' or '-') || (expectedCode.HasValue && expectedCode != code))
                throw new IOException("Invalid SMTP reply.");
            expectedCode = code;
            text.AppendLine(value);
            if (value[3] == ' ') return new(code, text.ToString());
        }
        throw new IOException("SMTP reply too long.");
    }
}
