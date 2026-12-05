using SignalMiner.Domain;
using System.Net.Mail;

namespace SignalMiner.Application;

public sealed class ManualEmailService(
    ILeadRepository repository,
    IEmailDeliveryService delivery,
    IOutreachSafety safety,
    IEmailVerifier verifier) : IManualEmailService
{
    private const int MaxAttachmentCount = 5;
    private const int MaxTotalAttachmentBytes = 10 * 1024 * 1024;
    private const string TestRecipient = EmailStrings.SenderEmail;

    public async Task<Lead?> SendAsync(Guid leadId, SendManualEmailRequest request, CancellationToken cancellationToken)
    {
        var lead = await repository.GetAsync(leadId, cancellationToken);
        if (lead is null)
        {
            return null;
        }
        if (!request.IsTest && lead.ContactStatus == ContactStatus.DoNotContact)
        {
            throw new ManualEmailException(EmailStrings.DoNotContact);
        }

        var leadEmail = ParseOptionalEmail(lead.PublicEmail, "Lead email");
        var requestedEmail = ParseOptionalEmail(request.ToEmail, "To");
        var toEmail = request.IsTest ? TestRecipient : requestedEmail;
        if (string.IsNullOrWhiteSpace(toEmail))
        {
            throw new ManualEmailException(EmailStrings.RecipientRequired);
        }

        if (!request.IsTest)
        {
            if (string.IsNullOrWhiteSpace(leadEmail))
            {
                throw new ManualEmailException(EmailStrings.LeadEmailRequired);
            }

            if (!string.Equals(toEmail, leadEmail, StringComparison.OrdinalIgnoreCase))
            {
                throw new ManualEmailException(EmailStrings.RecipientMismatch);
            }
        }

        if (string.IsNullOrWhiteSpace(request.Subject))
        {
            throw new ManualEmailException(EmailStrings.SubjectRequired);
        }

        if (string.IsNullOrWhiteSpace(request.Body))
        {
            throw new ManualEmailException(EmailStrings.BodyRequired);
        }

        var cc = ParseEmailList(request.Cc, "CC");
        var bcc = ParseEmailList(request.Bcc, "BCC");
        var replyTo = ParseOptionalEmail(request.ReplyTo, "Reply-to");
        var bodyHtml = string.IsNullOrWhiteSpace(request.BodyHtml) ? null : request.BodyHtml.Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(request.Subject + request.Body + bodyHtml, @"\{\{.*?\}\}", System.Text.RegularExpressions.RegexOptions.Singleline))
            throw new ManualEmailException("Resolve all template variables before sending.");
        if (request.IsSelectedSend)
        {
            var firstName = lead.FirstName?.Trim();
            if (string.IsNullOrEmpty(firstName)) firstName = lead.DisplayName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(firstName) || !request.Body.Contains(firstName, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(request.TemplateId) || string.IsNullOrWhiteSpace(request.TemplateVersion))
                throw new ManualEmailException("Selected emails require a personalized opening and a reviewed template/version.");
            if (cc.Count > 0 || bcc.Count > 0)
                throw new ManualEmailException("Selected sending permits only the individually reviewed To recipients. Remove CC/BCC.");
        }

        if (request.Attachments.Count > MaxAttachmentCount)
        {
            throw new ManualEmailException(EmailStrings.AttachmentLimit(MaxAttachmentCount));
        }

        if (request.Attachments.Sum(attachment => attachment.Content.Length) > MaxTotalAttachmentBytes)
        {
            throw new ManualEmailException(EmailStrings.AttachmentsTooLarge);
        }

        var recipients = new[] { toEmail }.Concat(request.IsTest ? [] : cc).Concat(request.IsTest ? [] : bcc)
            .Select(EmailAddress.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var recipient in recipients)
        {
            // A test inbox or CC/BCC result must never overwrite the selected lead's mailbox status.
            var isLeadEmail = !request.IsTest && string.Equals(recipient, leadEmail, StringComparison.OrdinalIgnoreCase);
            EmailVerificationResult verification;
            try
            {
                verification = await verifier.VerifyAsync(recipient, cancellationToken);
            }
            catch (ManualEmailException ex) when (ex.StatusCode == 503)
            {
                if (isLeadEmail) await SaveVerificationAsync(lead, false, "unavailable", null);
                if (!request.IsTest) await RecordVerificationFailureAsync(lead, "Email verification is unavailable.");
                throw;
            }
            if (isLeadEmail)
                await SaveVerificationAsync(lead, verification.CanReceiveMail, verification.Status, verification.SubStatus);
            if (!verification.CanReceiveMail)
            {
                var explanation = verification.Status switch
                {
                    "unknown" => "Mailbox verification was inconclusive. This does not mean the address or domain is invalid. The receiving server may refuse verification, or the network check may have failed. Sending remains blocked because verified-only sending is enabled.",
                    "catch-all" => "The domain accepts mail for random addresses, so this specific mailbox could not be verified. This does not mean the domain is invalid. Sending remains blocked because verified-only sending is enabled.",
                    "do_not_mail" => "The address is blocked by the configured verification policy.",
                    "invalid" => "The verification check reported an invalid address or a domain that cannot receive mail.",
                    _ => "The verification result does not satisfy the verified-only sending policy."
                };
                var failure = $"Email not sent to {recipient}. {explanation} Result: {verification.Status}/{verification.SubStatus}.";
                if (!request.IsTest) await RecordVerificationFailureAsync(lead, failure);
                throw new ManualEmailException(failure, 422);
            }
        }

        await using var lease = request.IsTest ? null : await safety.BeginAsync(leadId,
            new[] { toEmail }.Concat(cc).Concat(bcc).ToArray(), cancellationToken);
        EmailDeliveryResult deliveryResult;
        try
        {
        deliveryResult = await delivery.SendAsync(
            new EmailMessage(
                toEmail,
                request.IsTest ? EmailStrings.TestInboxName : lead.DisplayName,
                request.Subject.Trim(),
                bodyHtml ?? request.Body.Trim(),
                bodyHtml is not null,
                replyTo,
                request.IsTest ? [] : cc,
                request.IsTest ? [] : bcc,
                request.Attachments),
            cancellationToken);
        }
        catch (Exception ex)
        {
            if (lease is not null) await lease.UncertainAsync(ex.Message);
            throw;
        }

        if (!request.IsTest)
        {
            lead.ContactStatus = ContactStatus.Contacted;
        }
        lead.UpdatedAt = DateTimeOffset.UtcNow;
        repository.AddOutreachEvent(lead, new OutreachEvent
        {
            Type = request.IsTest ? OutreachEventType.ManualEmailPrepared : OutreachEventType.ManualEmailSent,
            Body = BuildOutreachEventBody(request, toEmail, deliveryResult),
            NewContactStatus = request.IsTest ? null : ContactStatus.Contacted
        });

        if (lease is not null) await lease.SubmittedAsync(deliveryResult);
        await repository.SaveChangesAsync(CancellationToken.None);
        return lead;
    }

    private async Task SaveVerificationAsync(Lead lead, bool verified, string status, string? subStatus)
    {
        lead.IsEmailVerified = verified;
        lead.EmailVerificationStatus = status;
        lead.EmailVerificationSubStatus = subStatus;
        lead.EmailVerificationCheckedAt = DateTimeOffset.UtcNow;
        lead.UpdatedAt = lead.EmailVerificationCheckedAt.Value;
        // Persist the outcome even when sending is rejected or SMTP subsequently fails.
        await repository.SaveChangesAsync(CancellationToken.None);
    }

    private async Task RecordVerificationFailureAsync(Lead lead, string details)
    {
        repository.AddOutreachEvent(lead, new OutreachEvent { Type = OutreachEventType.ManualEmailFailed, Body = details });
        lead.UpdatedAt = DateTimeOffset.UtcNow;
        await repository.SaveChangesAsync(CancellationToken.None);
    }

    private static string BuildOutreachEventBody(SendManualEmailRequest request, string toEmail, EmailDeliveryResult deliveryResult)
    {
        var parts = new List<string>
        {
            $"{EmailStrings.SentTimeLabel} {deliveryResult.SubmittedAt:u}",
            $"{EmailStrings.DeliveryStatusLabel} {deliveryResult.Status}",
            $"{EmailStrings.SubjectLabel} {request.Subject.Trim()}",
            $"{EmailStrings.ToLabel} {toEmail}",
            request.Body.Trim()
        };

        if (!string.IsNullOrWhiteSpace(request.TemplateId))
        {
            parts.Insert(2, $"{EmailStrings.TemplateLabel} {BuildTemplateSummary(request)}");
        }

        if (!string.IsNullOrWhiteSpace(deliveryResult.ProviderMessageId))
        {
            parts.Insert(2, $"{EmailStrings.ProviderMessageIdLabel} {deliveryResult.ProviderMessageId}");
        }

        if (request.IsTest)
        {
            parts.Insert(0, EmailStrings.TestEmailLabel);
        }

        if (!string.IsNullOrWhiteSpace(request.ReplyTo))
        {
            parts.Add($"{EmailStrings.ReplyToLabel} {request.ReplyTo.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(request.Cc))
        {
            parts.Add($"{EmailStrings.CcLabel} {request.Cc.Trim()}");
        }

        if (request.Attachments.Count > 0)
        {
            parts.Add($"{EmailStrings.AttachmentsLabel} {string.Join(", ", request.Attachments.Select(attachment => attachment.FileName))}");
        }

        return string.Join(Environment.NewLine, parts);
    }

    private static string BuildTemplateSummary(SendManualEmailRequest request)
    {
        var templateId = request.TemplateId?.Trim() ?? string.Empty;
        var templateName = request.TemplateName?.Trim();
        var templateCategory = request.TemplateCategory?.Trim();
        var templateVersion = request.TemplateVersion?.Trim() ?? EmailStrings.UnknownTemplateVersion;
        var displayName = string.IsNullOrWhiteSpace(templateName) ? templateId : templateName;
        var category = string.IsNullOrWhiteSpace(templateCategory) ? string.Empty : $" ({templateCategory})";
        var idSuffix = string.IsNullOrWhiteSpace(templateName) ? string.Empty : $" [{templateId}]";

        return $"{displayName}{category} v{templateVersion}{idSuffix}";
    }

    private static string? ParseOptionalEmail(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return new MailAddress(value.Trim()).Address;
        }
        catch (FormatException)
        {
            throw new ManualEmailException(EmailStrings.InvalidEmail(fieldName));
        }
    }

    private static IReadOnlyList<string> ParseEmailList(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var emails = value
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var email in emails)
        {
            try
            {
                _ = new MailAddress(email);
            }
            catch (FormatException)
            {
                throw new ManualEmailException(EmailStrings.InvalidEmailInList(fieldName, email));
            }
        }

        return emails;
    }
}
