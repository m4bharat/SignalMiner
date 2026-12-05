namespace SignalMiner.Application;

public sealed record EmailVerificationResult(string Status, string SubStatus)
{
    public bool CanReceiveMail => Status == "valid" && SubStatus == "mailbox_accepted";
}

public interface IEmailVerifier
{
    Task<EmailVerificationResult> VerifyAsync(string email, CancellationToken cancellationToken);
}

public sealed record VerifyEmailRequest(string Email);
public sealed record VerifyEmailResponse(string Email, string Status, string SubStatus);

public sealed record EmailVerificationTarget(Guid LeadId, string Email);
public sealed record VerifyLeadEmailRequest(string ExpectedEmail);
public sealed record LeadVerificationOutcome(SignalMiner.Domain.Lead Lead, bool ServiceUnavailable);

public interface ILeadEmailVerificationService
{
    Task<IReadOnlyList<EmailVerificationTarget>> GetTargetsAsync(CancellationToken cancellationToken);
    Task<LeadVerificationOutcome> VerifyAsync(Guid leadId, string expectedEmail, CancellationToken cancellationToken);
}
