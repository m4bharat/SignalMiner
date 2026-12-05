using DnsClient;
using DnsClient.Protocol;
using System.Net;
using System.Net.Sockets;

namespace SignalMiner.Verification;

public sealed class MailDomainResolver : IMailDomainResolver
{
    private readonly ILookupClient dns;

    public MailDomainResolver() : this(new LookupClient(new LookupClientOptions
        { Timeout = TimeSpan.FromSeconds(5), Retries = 1, UseCache = true, ThrowDnsErrors = false })) { }

    public MailDomainResolver(ILookupClient dns) => this.dns = dns;

    public async Task<MailDomainResult> ResolveAsync(string domain, CancellationToken token)
    {
        try
        {
            var response = await dns.QueryAsync(domain, QueryType.MX, cancellationToken: token);
            if (response.Header.ResponseCode == DnsHeaderResponseCode.NotExistentDomain) return new("no_dns_entries", []);
            if (response.HasError) return new("dns_error", []);
            var records = response.Answers.OfType<MxRecord>().OrderBy(x => x.Preference).ToArray();
            // RFC 7505 null MX explicitly declares that this domain does not accept email.
            if (records.Any(x => x.Exchange.Value == ".")) return new("does_not_accept_mail", []);
            if (records.Length > 0)
            {
                var hosts = records.Select(x => x.Exchange.Value.TrimEnd('.')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (hosts.Any(x => !MailVerificationOptions.IsDomain(x))) return new("dns_error", []);
                return new("ok", hosts);
            }
            // RFC 5321 implicit MX fallback, only when no explicit MX exists.
            var addresses = await Dns.GetHostAddressesAsync(domain, token);
            return addresses.Length > 0 ? new("ok", [domain]) : new("no_dns_entries", []);
        }
        catch (DnsResponseException) { return new("dns_error", []); }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        { return new("no_dns_entries", []); }
    }
}
