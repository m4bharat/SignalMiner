using System.Net.Http.Json;
using System.Text.Json;
using SignalMiner.Application;

namespace SignalMiner.Verification;

public sealed record RemoteVerificationOptions(Uri Endpoint, string ApiKey)
{
    public static RemoteVerificationOptions Create(string url, string key)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment) ||
            string.IsNullOrWhiteSpace(key) || key.Length is < 32 or > 512 || key.Any(c => c < 33 || c > 126))
            throw new InvalidOperationException("Remote verification requires an HTTPS RemoteUrl and a RemoteApiKey of at least 32 characters.");
        return new(endpoint, key);
    }
}

public sealed class RemoteEmailVerifier(HttpClient client, RemoteVerificationOptions options) : IEmailVerifier
{
    public async Task<EmailVerificationResult> VerifyAsync(string email, CancellationToken cancellationToken)
    {
        email = EmailAddress.Normalize(email);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(150));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, options.Endpoint)
            { Content = JsonContent.Create(new VerifyEmailRequest(email)) };
            request.Headers.Add("X-Verifier-Key", options.ApiKey);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 4096) throw Unavailable();
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = new byte[4097];
            var used = 0;
            while (used < buffer.Length)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(used), deadline.Token);
                if (count == 0) break;
                used += count;
            }
            if (used > 4096) throw Unavailable();
            var result = JsonSerializer.Deserialize<VerifyEmailResponse>(buffer.AsSpan(0, used), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (result is null || result.Email != email || string.IsNullOrWhiteSpace(result.Status) || result.SubStatus is null ||
                result.Status.Length > 64 || result.SubStatus.Length > 128 || result.Status.Any(char.IsControl) || result.SubStatus.Any(char.IsControl)) throw Unavailable();
            return new(result.Status, result.SubStatus);
        }
        catch (HttpRequestException) { throw Unavailable(); }
        catch (IOException) { throw Unavailable(); }
        catch (JsonException) { throw Unavailable(); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw Unavailable(); }
    }

    private static ManualEmailException Unavailable() => new(
        "The remote email verifier is unavailable or returned an invalid response. No email sent. Check its connection and API key.", 503);
}
