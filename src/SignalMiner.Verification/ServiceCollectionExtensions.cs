using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SignalMiner.Application;

namespace SignalMiner.Verification;

public static class VerificationServiceCollectionExtensions
{
    public static IServiceCollection AddSignalMinerVerification(this IServiceCollection services, IConfiguration configuration)
    {
        var remoteUrl = configuration["Email:Verification:RemoteUrl"];
        if (string.IsNullOrWhiteSpace(remoteUrl)) return services.AddSignalMinerLocalVerifier(configuration);
        services.AddSingleton(RemoteVerificationOptions.Create(remoteUrl, configuration["Email:Verification:RemoteApiKey"] ?? ""));
        services.AddHttpClient<IEmailVerifier, RemoteEmailVerifier>(client => client.Timeout = TimeSpan.FromSeconds(150))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        return services;
    }

    public static IServiceCollection AddSignalMinerLocalVerifier(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(MailVerificationOptions.From(configuration));
        services.AddSingleton<IMailDomainResolver, MailDomainResolver>();
        services.AddSingleton<ISmtpProbeConnectionFactory, SmtpProbeConnectionFactory>();
        services.AddSingleton<ISmtpMailboxProbe, SmtpMailboxProbe>();
        services.AddSingleton<IEmailVerifier, LocalEmailVerifier>();
        return services;
    }
}
