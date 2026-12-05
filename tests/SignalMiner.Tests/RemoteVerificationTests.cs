using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SignalMiner.Application;
using SignalMiner.Infrastructure;
using SignalMiner.Verification;
using SignalMiner.Verifier;
using Xunit;

namespace SignalMiner.Tests;

public sealed class RemoteVerificationTests
{
    private const string Key = "unit-test-only-not-a-real-key-123456789";
    private static RemoteVerificationOptions Options => RemoteVerificationOptions.Create("https://verifier.example/api/email-verification", Key);

    [Theory]
    [InlineData("valid", "mailbox_accepted", true)]
    [InlineData("unknown", "smtp_greeting_rejected", false)]
    [InlineData("catch-all", "accept_all", false)]
    [InlineData("invalid", "mailbox_not_found", false)]
    public async Task RemoteClientSendsOnlyAddressAndPreservesResult(string status, string subStatus, bool permitted)
    {
        using var client = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method); Assert.Equal(Options.Endpoint, request.RequestUri);
            Assert.Equal(Key, Assert.Single(request.Headers.GetValues("X-Verifier-Key")));
            Assert.DoesNotContain(Key, request.RequestUri!.ToString());
            var body = await request.Content!.ReadAsStringAsync(token);
            var payload = System.Text.Json.JsonSerializer.Deserialize<VerifyEmailRequest>(body, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            Assert.Equal("alex@example.com", payload!.Email);
            Assert.Equal("{\"email\":\"alex@example.com\"}", body);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new VerifyEmailResponse(payload.Email, status, subStatus)) };
        }));
        var result = await new RemoteEmailVerifier(client, Options).VerifyAsync("Alex@example.com", default);
        Assert.Equal(status, result.Status); Assert.Equal(subStatus, result.SubStatus); Assert.Equal(permitted, result.CanReceiveMail);
    }

    [Theory]
    [InlineData(401)] [InlineData(429)] [InlineData(503)] [InlineData(302)]
    public async Task RemoteFailuresNeverFallBackToLocalProbes(int status)
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status))));
        var error = await Assert.ThrowsAsync<ManualEmailException>(() => new RemoteEmailVerifier(client, Options).VerifyAsync("alex@example.com", default));
        Assert.Equal(503, error.StatusCode); Assert.DoesNotContain(Key, error.Message);
    }

    [Theory]
    [InlineData("{\"email\":\"other@example.com\",\"status\":\"valid\",\"subStatus\":\"mailbox_accepted\"}")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("not json")]
    public async Task BadOrMismatchedResponsesBlockSending(string body)
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) })));
        var error = await Assert.ThrowsAsync<ManualEmailException>(() => new RemoteEmailVerifier(client, Options).VerifyAsync("alex@example.com", default));
        Assert.Equal(503, error.StatusCode);
    }

    [Fact]
    public async Task OversizedResponsesAreRejected()
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(new string('x', 5000)) })));
        Assert.Equal(503, (await Assert.ThrowsAsync<ManualEmailException>(() => new RemoteEmailVerifier(client, Options).VerifyAsync("alex@example.com", default))).StatusCode);
    }

    [Theory]
    [InlineData("http://verifier.example/api/email-verification", Key)]
    [InlineData("https://user:password@verifier.example/api/email-verification", Key)]
    [InlineData("https://verifier.example/api?key=secret", Key)]
    [InlineData("https://verifier.example/api", "short")]
    public void InvalidRemoteConfigurationIsRejected(string url, string key) =>
        Assert.Throws<InvalidOperationException>(() => RemoteVerificationOptions.Create(url, key));

    [Fact]
    public void RemoteModeDoesNotRegisterLocalProbes()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Email:Verification:RemoteUrl"] = Options.Endpoint.ToString(), ["Email:Verification:RemoteApiKey"] = Key }).Build();
        var services = new ServiceCollection(); services.AddLogging(); services.AddSingleton<IConfiguration>(config);
        services.AddSignalMinerCore(config);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ISmtpMailboxProbe));
        using var provider = services.BuildServiceProvider();
        Assert.IsType<RemoteEmailVerifier>(provider.GetRequiredService<IEmailVerifier>());
    }

    [Fact]
    public async Task StandaloneHostAuthenticatesAndHasNoSendOrDatabaseServices()
    {
        var fake = new TestEmailVerifier();
        await using var app = VerifierHost.Build([], builder =>
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            { ["Verifier:ApiKey"] = Key, ["Email:Verification:ProbeSender"] = "hello@sender.example", ["Email:Verification:HeloDomain"] = "sender.example" });
        }, services => services.AddSingleton<IEmailVerifier>(fake));
        Assert.Null(app.Services.GetService<IEmailDeliveryService>());
        Assert.Null(app.Services.GetService<ILeadRepository>());
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/email-verification", new VerifyEmailRequest("alex@example.com"))).StatusCode);
        Assert.Empty(fake.Calls);
        client.DefaultRequestHeaders.Add("X-Verifier-Key", Key);
        using var response = await client.PostAsJsonAsync("/api/email-verification", new VerifyEmailRequest("Alex@example.com"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("alex@example.com", (await response.Content.ReadFromJsonAsync<VerifyEmailResponse>())!.Email);
        Assert.Equal("alex@example.com", Assert.Single(fake.Calls));
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/leads/anything/email", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/email-verification", new VerifyEmailRequest("bad\r\nRCPT TO:bad"))).StatusCode);
        await app.StopAsync();
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
}
