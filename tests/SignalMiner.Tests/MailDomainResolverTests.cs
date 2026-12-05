using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DnsClient;
using SignalMiner.Verification;
using Xunit;

namespace SignalMiner.Tests;

public sealed class MailDomainResolverTests
{
    [Fact]
    public async Task MxRecordsAreOrderedByPriority()
    {
        var result = await Resolve("example.com", 0, [(20, "backup.example.com"), (10, "primary.example.com")]);
        Assert.Equal("ok", result.Status);
        Assert.Equal(new[] { "primary.example.com", "backup.example.com" }, result.Hosts);
    }

    [Fact]
    public async Task NullMxRejectsDomain()
    {
        var result = await Resolve("example.com", 0, [(0, ".")]);
        Assert.Equal("does_not_accept_mail", result.Status); Assert.Empty(result.Hosts);
    }

    [Theory]
    [InlineData(3, "no_dns_entries")]
    [InlineData(2, "dns_error")]
    public async Task NxDomainAndServerFailuresAreDistinct(int code, string status)
    {
        var result = await Resolve("example.com", code, []);
        Assert.Equal(status, result.Status); Assert.Empty(result.Hosts);
    }

    [Fact]
    public async Task MissingMxFallsBackToAddressRecords()
    {
        var result = await Resolve("localhost", 0, []);
        Assert.Equal("ok", result.Status); Assert.Equal("localhost", Assert.Single(result.Hosts));
    }

    private static async Task<MailDomainResult> Resolve(string domain, int responseCode, (ushort Priority, string Host)[] records)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)server.Client.LocalEndPoint!;
        var serve = Task.Run(async () =>
        {
            var request = await server.ReceiveAsync(deadline.Token);
            var questionEnd = 12;
            while (request.Buffer[questionEnd] != 0) questionEnd += request.Buffer[questionEnd] + 1;
            questionEnd += 5;
            using var bytes = new MemoryStream();
            bytes.Write(request.Buffer.AsSpan(0, 2));
            bytes.Write(new byte[] { 0x81, (byte)(0x80 | responseCode), 0, 1, 0, (byte)records.Length, 0, 0, 0, 0 });
            bytes.Write(request.Buffer.AsSpan(12, questionEnd - 12));
            foreach (var record in records)
            {
                using var data = new MemoryStream();
                var priority = new byte[2]; BinaryPrimitives.WriteUInt16BigEndian(priority, record.Priority); data.Write(priority);
                foreach (var label in record.Host.TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries))
                { data.WriteByte((byte)label.Length); data.Write(Encoding.ASCII.GetBytes(label)); }
                data.WriteByte(0);
                bytes.Write(new byte[] { 0xc0, 0x0c, 0, 15, 0, 1, 0, 0, 0, 60 });
                var length = new byte[2]; BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)data.Length); bytes.Write(length);
                bytes.Write(data.ToArray());
            }
            await server.SendAsync(bytes.ToArray(), request.RemoteEndPoint, deadline.Token);
        }, deadline.Token);
        var client = new LookupClient(new LookupClientOptions(endpoint)
        { UseCache = false, Retries = 0, Timeout = TimeSpan.FromSeconds(2), ThrowDnsErrors = false, UseTcpFallback = false });
        var result = await new MailDomainResolver(client).ResolveAsync(domain, deadline.Token);
        await serve;
        return result;
    }
}
