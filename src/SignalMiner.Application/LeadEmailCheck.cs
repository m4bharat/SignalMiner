using System.Linq.Expressions;
using SignalMiner.Domain;

namespace SignalMiner.Application;

public static class LeadEmailCheck
{
    public static readonly Expression<Func<Lead, EmailCheckStatus>> Selector = lead =>
        lead.PublicEmail == null || lead.PublicEmail.Trim() == "" ? EmailCheckStatus.NoEmail :
        lead.IsEmailVerified ? EmailCheckStatus.Verified :
        lead.EmailVerificationStatus == "invalid" ? EmailCheckStatus.Invalid :
        lead.EmailVerificationStatus == "do_not_mail" ? EmailCheckStatus.Blocked :
        lead.EmailVerificationStatus == "not_checked" || lead.EmailVerificationStatus == "" ? EmailCheckStatus.NotChecked :
        EmailCheckStatus.CouldNotVerify;

    private static readonly Func<Lead, EmailCheckStatus> Evaluate = Selector.Compile();
    public static EmailCheckStatus From(Lead lead) => Evaluate(lead);
    public static Expression<Func<Lead, bool>> Matches(EmailCheckStatus status) =>
        Expression.Lambda<Func<Lead, bool>>(Expression.Equal(Selector.Body, Expression.Constant(status)), Selector.Parameters);
}
