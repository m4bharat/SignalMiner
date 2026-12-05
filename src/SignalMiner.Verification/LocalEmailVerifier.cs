using System.Globalization;
using System.Net.Mail;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using SignalMiner.Application;

namespace SignalMiner.Verification;

public sealed record MailVerificationOptions(string HeloDomain, string ProbeSender, int TimeoutSeconds, string[] BlockedDomains)
{
    public static MailVerificationOptions From(IConfiguration configuration)
    {
        var section = configuration.GetSection("Email:Verification");
        var sender = section["ProbeSender"] ?? configuration["Email:Smtp:FromEmail"] ?? "";
        var helo = section["HeloDomain"] ?? sender.Split('@').Last();
        var timeout = section["TimeoutSeconds"] is null ? 40 : int.TryParse(section["TimeoutSeconds"], out var parsed) ? parsed : 0;
        if (timeout is < 5 or > 120 || !MailAddress.TryCreate(sender, out var address) || address.Address != sender ||
            sender.Any(c => c > 127 || char.IsControl(c)) || !IsDomain(helo))
            throw new InvalidOperationException("Email:Verification requires a valid ProbeSender, HeloDomain and TimeoutSeconds (5–120).");
        return new(helo, sender, timeout, section.GetSection("BlockedDomains").GetChildren().Select(x => x.Value!)
            .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim().ToLowerInvariant()).ToArray());
    }

    public static bool IsDomain(string domain) => domain.Length <= 253 && domain.Contains('.') &&
        domain.Split('.').All(label => label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-' &&
            label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
}

public sealed record MailDomainResult(string Status, IReadOnlyList<string> Hosts);
public interface IMailDomainResolver
{
    Task<MailDomainResult> ResolveAsync(string domain, CancellationToken token);
}
public interface ISmtpMailboxProbe
{
    Task<EmailVerificationResult> ProbeAsync(string host, string email, CancellationToken token);
}

public sealed class LocalEmailVerifier(IMailDomainResolver resolver, ISmtpMailboxProbe probe, MailVerificationOptions options) : IEmailVerifier
{
    // Bound concurrent probes across all requests in this API instance.
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<EmailVerificationResult> VerifyAsync(string email, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(email) || email.Any(char.IsControl) || !MailAddress.TryCreate(email, out var address) ||
            address.Address != email || email.Length > 254)
            return new("invalid", "failed_syntax_check");
        var at = email.LastIndexOf('@');
        if (at < 1 || at > 64) return new("invalid", "failed_syntax_check");
        var local = email[..at];
        // Quoted local parts and SMTPUTF8 require capabilities we do not claim to verify.
        if (local.Any(c => c > 127) || local.Contains('"')) return new("unknown", "unsupported_mailbox_syntax");
        if (local.StartsWith('.') || local.EndsWith('.') || local.Contains("..")) return new("invalid", "failed_syntax_check");
        string domain;
        try { domain = new IdnMapping().GetAscii(email[(at + 1)..]).ToLowerInvariant(); }
        catch (ArgumentException) { return new("invalid", "failed_syntax_check"); }
        if (!MailVerificationOptions.IsDomain(domain)) return new("invalid", "failed_syntax_check");
        if (options.BlockedDomains.Any(blocked => domain == blocked || domain.EndsWith("." + blocked, StringComparison.Ordinal)))
            return new("do_not_mail", "blocked_domain");

        await gate.WaitAsync(cancellationToken);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
            try
            {
                var routes = await resolver.ResolveAsync(domain, deadline.Token);
                if (routes.Status != "ok") return new(routes.Status == "dns_error" ? "unknown" : "invalid", routes.Status);
                foreach (var host in routes.Hosts.Take(3))
                {
                    var result = await probe.ProbeAsync(host, local + "@" + domain, deadline.Token);
                    // Only connection failures permit trying a backup MX; do not bypass policy/greylisting.
                    if (result.SubStatus != "connection_failed") return result;
                }
                return new("unknown", "connection_failed");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return new("unknown", "timeout"); }
            catch (SocketException) { return new("unknown", "dns_error"); }
        }
        finally { gate.Release(); }
    }
}
