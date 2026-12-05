using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.RateLimiting;
using SignalMiner.Application;
using SignalMiner.Verification;

namespace SignalMiner.Verifier;

public static class VerifierHost
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        var key = builder.Configuration["Verifier:ApiKey"];
        if (string.IsNullOrWhiteSpace(key) || key.Length is < 32 or > 512 || key.Any(c => c < 33 || c > 126))
            throw new InvalidOperationException("Set Verifier:ApiKey to a random secret of at least 32 characters before starting the verifier.");
        var keyHash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 4096);
        builder.Services.AddSignalMinerLocalVerifier(builder.Configuration);
        configureServices?.Invoke(builder.Services);
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = 429;
            options.AddConcurrencyLimiter("probes", limiter => { limiter.PermitLimit = 1; limiter.QueueLimit = 0; });
        });
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                var supplied = context.Request.Headers["X-Verifier-Key"].ToString();
                if (supplied.Length > 512 || !CryptographicOperations.FixedTimeEquals(keyHash, SHA256.HashData(Encoding.UTF8.GetBytes(supplied))))
                { context.Response.StatusCode = 401; return; }
            }
            await next(context);
        });
        app.UseRateLimiter();
        app.MapGet("/health", () => Results.Ok(new { status = "ready", service = "email-verifier" }));
        app.MapPost("/api/email-verification", async (VerifyEmailRequest request, IEmailVerifier verifier, CancellationToken token) =>
        {
            if (string.IsNullOrWhiteSpace(request.Email) || request.Email.Length > 254 || request.Email.Any(char.IsControl))
                return Results.BadRequest(new { message = "Supply one email address." });
            var email = request.Email.Trim().ToLowerInvariant();
            var result = await verifier.VerifyAsync(email, token);
            return Results.Ok(new VerifyEmailResponse(email, result.Status, result.SubStatus));
        }).RequireRateLimiting("probes");
        return app;
    }
}
