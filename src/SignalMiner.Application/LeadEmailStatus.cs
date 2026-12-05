using System.Linq.Expressions;
using SignalMiner.Domain;

namespace SignalMiner.Application;

public static class LeadEmailStatus
{
    // The same expression drives DTOs and SQL filtering so totals and badges agree.
    public static readonly Expression<Func<Lead, EmailSendStatus>> Selector = lead =>
        lead.OutreachEvents.Any(evt => evt.Type == OutreachEventType.ManualEmailSent) ? EmailSendStatus.Sent :
        lead.EmailVerificationStatus == "invalid" ? EmailSendStatus.InvalidEmail :
        (lead.EmailVerificationStatus != "not_checked" && !lead.IsEmailVerified) ||
        lead.OutreachEvents.Any(evt => evt.Type == OutreachEventType.ManualEmailFailed ||
            (evt.Type == OutreachEventType.Note && evt.Body.StartsWith("Email submission failed or is uncertain; no automatic retry. ")))
            ? EmailSendStatus.Failed : EmailSendStatus.NotSent;

    private static readonly Func<Lead, EmailSendStatus> Evaluate = Selector.Compile();
    public static EmailSendStatus From(Lead lead) => Evaluate(lead);
    public static Expression<Func<Lead, bool>> Matches(EmailSendStatus status) =>
        Expression.Lambda<Func<Lead, bool>>(Expression.Equal(Selector.Body, Expression.Constant(status)), Selector.Parameters);
}
