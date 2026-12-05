# Remote verifier service

This is a separate deployable application. It exposes only `GET /health` and authenticated `POST /api/email-verification`. It does not register database repositories, migrations, Hangfire, SMTP delivery, or lead endpoints. It never sends SMTP DATA or email content.

## Server configuration

Set `Verifier__ApiKey` to a cryptographically random secret of 32–512 printable non-space ASCII characters. Use the same value only in the local API's `Email__Verification__RemoteApiKey`. Store both as secrets; never put the value in Git, a URL, frontend code, or deployment archives.

The included probe identity is `hello@zextri.com` with EHLO `zextri.com`. Override `Email__Verification__ProbeSender` and `Email__Verification__HeloDomain` if needed. No mailbox password, SMTP relay credentials, or database connection is needed on this server. `Email__Verification__TimeoutSeconds` defaults to 40. Existing strict result classification is unchanged.

## Azure deployment

Create a **separate** App Service, for example `zextri-email-verifier`; do not overwrite the existing Zextri API application. Enable HTTPS Only. Install a runtime compatible with the published net9.0 application; verify current runtime availability/support on the target before choosing a plan. On Linux, use startup command `dotnet SignalMiner.Verifier.dll`.

Before provisioning paid networking, confirm the subscription supports outbound TCP port 25 with the selected networking configuration. Azure App Service requires SMTP traffic routed through supported VNet integration or App Service Environment v3; subscription restrictions still apply. Authenticated SMTP relay port 587 does not replace port 25 for mailbox probes. A successful `/health` response proves only HTTP availability, not SMTP egress or recipient acceptance. See [Azure SMTP restrictions](https://learn.microsoft.com/en-us/troubleshoot/azure/virtual-network/troubleshoot-outbound-smtp-connectivity).

Build the verifier-only archive from the repository root:

```powershell
./scripts/Publish-Verifier.ps1
```

Upload `artifacts/verifier/SignalMiner.Verifier.zip` through Azure's ZIP deployment to the **new verifier app**. Configure `Verifier__ApiKey` in Azure application settings before starting it. The archive excludes `appsettings.Local.json` and has no SMTP password or database configuration. The service limits request bodies to 4 KiB and allows one probe at a time per instance; overlapping requests receive 429. Use a single instance initially. Requests require `X-Verifier-Key`; wrong/missing keys return 401. Do not enable logging of that header or request bodies.

After deployment, check `/health`, then POST to `/api/email-verification` with a header containing the shared key and JSON `{ "email": "hello@zextri.com" }`. This performs a mailbox probe, not an email send. Confirm DNS/MX and port 25 connectivity from the hosted service. A result of `unknown` must remain blocked; deployment alone does not establish that the remote IP is accepted by recipient servers.

## Local API configuration

After the hosted verifier is tested, merge into the local API's ignored `appsettings.Local.json`:

```json
{
  "Email": {
    "Verification": {
      "RemoteUrl": "https://YOUR-VERIFIER.azurewebsites.net/api/email-verification",
      "RemoteApiKey": "YOUR-SHARED-SECRET"
    }
  }
}
```

Restart the **local** API. When `RemoteUrl` is set, it uses only the HTTPS verifier client and does not register local DNS/SMTP probes. No local fallback is used for remote outages. HTTPS, credentials and result-address matching are mandatory; redirects, unauthorized/overloaded/error responses, malformed/oversized replies and timeouts fail closed with HTTP 503. The lead's result is saved locally, and actual emails still go through the local API's authenticated SMTP delivery service. Remote settings belong on the backend, never in Angular. Leave `RemoteUrl` absent until a verified endpoint is available.
