using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SignalMiner.Application;
using SignalMiner.Infrastructure;
using SignalMiner.Verification;
using Xunit;

namespace SignalMiner.Tests;

public sealed class EmailVerificationTests
{
    private static readonly MailVerificationOptions Options = new("sender.example", "hello@sender.example", 5, ["blocked.example"]);

    [Theory]
    [InlineData("valid", "mailbox_accepted", true)]
    [InlineData("valid", "", false)]
    [InlineData("valid", "accept_all", false)]
    [InlineData("valid", "future_status", false)]
    [InlineData("invalid", "mailbox_not_found", false)]
    [InlineData("unknown", "timeout", false)]
    [InlineData("catch-all", "accept_all", false)]
    [InlineData("do_not_mail", "blocked_domain", false)]
    public void OnlyConfirmedMailboxPasses(string status, string subStatus, bool allowed) =>
        Assert.Equal(allowed, new EmailVerificationResult(status, subStatus).CanReceiveMail);

    [Theory]
    [InlineData("bad@@example.com", "failed_syntax_check")]
    [InlineData("alex@example.com\r\nRCPT TO:<other@example.com>", "failed_syntax_check")]
    [InlineData("Alex <alex@example.com>", "failed_syntax_check")]
    [InlineData("alex@localhost", "failed_syntax_check")]
    [InlineData("alex@blocked.example", "blocked_domain")]
    [InlineData("alex@sub.blocked.example", "blocked_domain")]
    [InlineData("áléx@example.com", "unsupported_mailbox_syntax")]
    public async Task LocalChecksPreventNetworkCalls(string email, string expected)
    {
        var dns = new FakeDns(); var probe = new FakeProbe();
        var result = await new LocalEmailVerifier(dns, probe, Options).VerifyAsync(email, default);
        Assert.Equal(expected, result.SubStatus);
        Assert.Empty(dns.Calls); Assert.Empty(probe.Hosts);
    }

    [Theory]
    [InlineData("no_dns_entries", "invalid")]
    [InlineData("does_not_accept_mail", "invalid")]
    [InlineData("dns_error", "unknown")]
    public async Task DnsFailuresBlockSmtp(string dnsStatus, string expected)
    {
        var dns = new FakeDns { Result = new(dnsStatus, []) }; var probe = new FakeProbe();
        var result = await new LocalEmailVerifier(dns, probe, Options).VerifyAsync("alex@example.com", default);
        Assert.Equal(expected, result.Status); Assert.Equal(dnsStatus, result.SubStatus); Assert.Empty(probe.Hosts);
    }

    [Fact]
    public async Task BackupMxIsUsedOnlyForConnectionFailure()
    {
        var dns = new FakeDns { Result = new("ok", ["mx1.example.com", "mx2.example.com"]) };
        var probe = new FakeProbe { Respond = host => host == "mx1.example.com" ? new("unknown", "connection_failed") : new("valid", "mailbox_accepted") };
        Assert.True((await new LocalEmailVerifier(dns, probe, Options).VerifyAsync("alex@example.com", default)).CanReceiveMail);
        Assert.Equal(dns.Result.Hosts, probe.Hosts);
        probe.Hosts.Clear(); probe.Respond = _ => new("unknown", "temporary_rejection");
        Assert.False((await new LocalEmailVerifier(dns, probe, Options).VerifyAsync("alex@example.com", default)).CanReceiveMail);
        Assert.Single(probe.Hosts);
    }

    [Fact]
    public async Task CallerCancellationIsPreserved()
    {
        using var source = new CancellationTokenSource(); source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new LocalEmailVerifier(new FakeDns(), new FakeProbe(), Options)
            .VerifyAsync("alex@example.com", source.Token));
    }

    [Theory]
    [InlineData("250 recipient ok", "550 5.1.1 mailbox not found", "valid", "mailbox_accepted")]
    [InlineData("250 recipient ok", "250 accepted", "catch-all", "accept_all")]
    [InlineData("550 5.1.1 mailbox not found", "", "invalid", "mailbox_not_found")]
    [InlineData("550 5.7.1 blocked by policy", "", "unknown", "policy_or_mailbox_rejection")]
    [InlineData("550 no such user", "", "unknown", "policy_or_mailbox_rejection")]
    [InlineData("450 4.2.0 try later", "", "unknown", "temporary_rejection")]
    [InlineData("252 cannot verify", "", "unknown", "cannot_verify")]
    [InlineData("251 forwarded", "", "unknown", "policy_or_mailbox_rejection")]
    [InlineData("250 accepted", "550 5.7.1 policy", "unknown", "catch_all_check_failed")]
    [InlineData("250 accepted", "450 greylisted", "unknown", "catch_all_check_failed")]
    public async Task SmtpConversationClassifiesRepliesWithoutSendingMessage(string target, string control, string status, string subStatus)
    {
        var replies = "220 mx.example.com ready\r\n250-mx.example.com\r\n250 SIZE 10000\r\n250 sender ok\r\n" + target + "\r\n";
        if (control.Length > 0) replies += "250 reset\r\n250 sender ok\r\n" + control + "\r\n";
        var stream = new ScriptedStream(replies);
        var result = await new SmtpMailboxProbe(new FakeConnection(stream), Options).ProbeAsync("mx.example.com", "alex@example.com", default);
        Assert.Equal(status, result.Status); Assert.Equal(subStatus, result.SubStatus);
        var sent = stream.Commands;
        Assert.Contains("EHLO sender.example\r\n", sent);
        Assert.Contains("MAIL FROM:<hello@sender.example>\r\n", sent);
        Assert.Contains("RCPT TO:<alex@example.com>\r\n", sent);
        Assert.DoesNotContain("DATA", sent); Assert.DoesNotContain("AUTH", sent);
        if (control.Length > 0) Assert.Matches(@"RSET\r\nMAIL FROM:<hello@sender.example>\r\nRCPT TO:<signalminer-check-[a-f0-9]{32}@example.com>", sent);
    }

    [Theory]
    [InlineData("220 ready\r\n250-mx\r\n550 inconsistent multiline\r\n")]
    [InlineData("not smtp\r\n")]
    [InlineData("220 ready\r\n250 mx\r\n")]
    public async Task MalformedOrTruncatedRepliesNeverPass(string replies)
    {
        var result = await new SmtpMailboxProbe(new FakeConnection(new ScriptedStream(replies)), Options)
            .ProbeAsync("mx.example.com", "alex@example.com", default);
        Assert.False(result.CanReceiveMail); Assert.Equal("unknown", result.Status);
    }

    [Fact]
    public async Task OverlongReplyIsBounded()
    {
        var result = await new SmtpMailboxProbe(new FakeConnection(new ScriptedStream("220 " + new string('x', 2000) + "\r\n")), Options)
            .ProbeAsync("mx.example.com", "alex@example.com", default);
        Assert.False(result.CanReceiveMail);
    }

    [Fact]
    public async Task StartTlsFailureDoesNotFallBackToPlaintext()
    {
        var stream = new ScriptedStream("220 ready\r\n250-mx\r\n250 STARTTLS\r\n454 TLS not available\r\n");
        var result = await new SmtpMailboxProbe(new FakeConnection(stream), Options).ProbeAsync("mx.example.com", "alex@example.com", default);
        Assert.Equal("tls_unavailable", result.SubStatus); Assert.DoesNotContain("MAIL FROM", stream.Commands);
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.2.3.4", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("192.0.2.1", false)]
    [InlineData("198.51.100.1", false)]
    [InlineData("203.0.113.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void PrivateOrSpecialMailHostsAreBlocked(string ip, bool allowed) =>
        Assert.Equal(allowed, SmtpProbeConnectionFactory.IsPublicAddress(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("bad\r\nHELO evil", "hello@example.com", "40")]
    [InlineData("example.com", "bad@example.com\r\nRCPT", "40")]
    [InlineData("example.com", "hello@example.com", "0")]
    [InlineData("example.com", "hello@example.com", "not-a-number")]
    public void InvalidConfigurationFailsStartup(string helo, string sender, string timeout)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Email:Verification:HeloDomain"] = helo, ["Email:Verification:ProbeSender"] = sender, ["Email:Verification:TimeoutSeconds"] = timeout }).Build();
        Assert.Throws<InvalidOperationException>(() => MailVerificationOptions.From(config));
    }

    [Theory]
    [InlineData("SignalMiner.Api")]
    [InlineData("SignalMiner.Worker")]
    public void HostsResolveOurVerifierWithoutApiKey(string project)
    {
        var root = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "SignalMiner.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var config = new ConfigurationBuilder().AddJsonFile(Path.Combine(root.FullName, "src", project, "appsettings.json")).Build();
        var services = new ServiceCollection(); services.AddSingleton<IConfiguration>(config); services.AddLogging(); services.AddSignalMinerCore(config);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        Assert.IsType<LocalEmailVerifier>(provider.GetRequiredService<IEmailVerifier>());
    }

    private sealed class FakeDns : IMailDomainResolver
    {
        public List<string> Calls { get; } = [];
        public MailDomainResult Result { get; init; } = new("ok", ["mx.example.com"]);
        public Task<MailDomainResult> ResolveAsync(string domain, CancellationToken token) { Calls.Add(domain); return Task.FromResult(Result); }
    }
    private sealed class FakeProbe : ISmtpMailboxProbe
    {
        public List<string> Hosts { get; } = [];
        public Func<string, EmailVerificationResult> Respond { get; set; } = _ => new("valid", "mailbox_accepted");
        public Task<EmailVerificationResult> ProbeAsync(string host, string email, CancellationToken token) { Hosts.Add(host); return Task.FromResult(Respond(host)); }
    }
    private sealed class FakeConnection(Stream stream) : ISmtpProbeConnectionFactory
    {
        public Task<Stream> ConnectAsync(string host, CancellationToken token) => Task.FromResult(stream);
    }
    private sealed class ScriptedStream(string replies) : Stream
    {
        private readonly MemoryStream input = new(Encoding.ASCII.GetBytes(replies));
        private readonly MemoryStream output = new();
        public string Commands => Encoding.ASCII.GetString(output.ToArray());
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => input.ReadAsync(buffer, token);
        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => output.WriteAsync(buffer, token);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
