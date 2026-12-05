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
