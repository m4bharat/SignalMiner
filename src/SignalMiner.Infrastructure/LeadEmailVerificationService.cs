using Microsoft.EntityFrameworkCore;
using SignalMiner.Application;

namespace SignalMiner.Infrastructure;

// Verification-only: deliberately has no dependency on delivery, sending limits or outreach history.
public sealed class LeadEmailVerificationService(SignalMinerDbContext db, IEmailVerifier verifier) : ILeadEmailVerificationService
{
    public async Task<IReadOnlyList<EmailVerificationTarget>> GetTargetsAsync(CancellationToken cancellationToken) =>
        await db.Leads.AsNoTracking().Where(lead => lead.PublicEmail != null && lead.PublicEmail.Trim() != "")
            .OrderBy(lead => lead.Id).Select(lead => new EmailVerificationTarget(lead.Id, lead.PublicEmail!))
            .ToListAsync(cancellationToken);

    public async Task<LeadVerificationOutcome> VerifyAsync(Guid leadId, string expectedEmail, CancellationToken cancellationToken)
    {
        var lead = await db.Leads.AsNoTracking().FirstOrDefaultAsync(lead => lead.Id == leadId, cancellationToken)
            ?? throw new ManualEmailException("This lead no longer exists.", 404);
        if (lead.PublicEmail != expectedEmail)
            throw new ManualEmailException("The email address changed. This check was skipped; start a new verification run to check the new address.", 409);

        EmailVerificationResult verification;
        var unavailable = false;
        try
        {
            var email = EmailAddress.Normalize(expectedEmail);
            verification = await verifier.VerifyAsync(email, cancellationToken);
        }
        catch (ManualEmailException ex) when (ex.StatusCode == 400)
        { verification = new("invalid", "failed_syntax_check"); }
        catch (ManualEmailException ex) when (ex.StatusCode == 503)
        { verification = new("unavailable", "verification_service_unavailable"); unavailable = true; }

        cancellationToken.ThrowIfCancellationRequested();
        var checkedAt = DateTimeOffset.UtcNow;
        // Pin the result to the address actually checked, including changes from another browser.
        var updated = await db.Leads.Where(lead => lead.Id == leadId && lead.PublicEmail == expectedEmail)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(lead => lead.IsEmailVerified, verification.CanReceiveMail)
                .SetProperty(lead => lead.EmailVerificationStatus, verification.Status)
                .SetProperty(lead => lead.EmailVerificationSubStatus, verification.SubStatus)
                .SetProperty(lead => lead.EmailVerificationCheckedAt, checkedAt)
                .SetProperty(lead => lead.UpdatedAt, checkedAt), cancellationToken);
        if (updated == 0) throw new ManualEmailException("The email address changed during verification. Its previous result was not saved.", 409);
        var refreshed = await db.Leads.AsNoTracking().Include(lead => lead.Company).Include(lead => lead.OutreachEvents)
            .Include(lead => lead.SourceProfiles).Include(lead => lead.WebsiteSnapshots)
            .FirstOrDefaultAsync(lead => lead.Id == leadId, cancellationToken)
            ?? throw new ManualEmailException("This lead no longer exists.", 404);
        return new(refreshed, unavailable);
    }
}
