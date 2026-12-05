export interface GridEmailActivity { occurredAt: string; kind: string; isTest: boolean; }
export interface GridLead {
  publicEmail?: string;
  emailSendStatus?: string;
  hasSentEmail?: boolean;
  isEmailVerified?: boolean;
  emailVerificationStatus?: string;
  emailVerificationSubStatus?: string;
  contactStatus: string;
  suppression?: unknown;
  emailLogs?: GridEmailActivity[];
}

export function leadGridSummary(lead: GridLead) {
  const hasEmail = !!lead.publicEmail?.trim();
  const latestActivity = (lead.emailLogs ?? []).filter(log => !log.isTest && Number.isFinite(Date.parse(log.occurredAt)))
    .sort((a, b) => Date.parse(b.occurredAt) - Date.parse(a.occurredAt))[0];
  const status = lead.emailSendStatus ?? (lead.hasSentEmail ? 'Sent' : 'NotSent');
  const sendingLabel = status === 'InvalidEmail' ? 'Invalid email' : status === 'Failed' ? 'Failed' : status === 'Sent' ? 'Sent' : 'Not sent';
  const blocked = !!lead.suppression || lead.contactStatus === 'DoNotContact';
  const sendingDetail = blocked ? 'Further sending blocked' : status === 'Sent' ? 'Submitted to email provider' :
    status === 'InvalidEmail' ? 'Address cannot be used' : status === 'Failed' ?
    ((lead.emailLogs ?? []).some(log => !log.isTest && log.kind === 'Failed') ? 'Review the failed attempt' : 'Email check blocked sending') :
    !hasEmail ? 'Add an email address' : lead.isEmailVerified ? 'Verified · ready for review' : 'Verify before sending';

  let checkLabel = 'Not checked';
  let checkDetail = 'Use Verify all emails';
  let checkTone: 'good' | 'bad' | 'warning' | 'neutral' = 'neutral';
  if (!hasEmail) { checkLabel = 'No email'; checkDetail = 'No address saved'; }
  else if (lead.isEmailVerified) { checkLabel = 'Verified'; checkDetail = 'Mailbox check passed'; checkTone = 'good'; }
  else if (lead.emailVerificationStatus === 'invalid') { checkLabel = 'Invalid'; checkDetail = 'Address or domain rejected'; checkTone = 'bad'; }
  else if (lead.emailVerificationStatus === 'catch-all') { checkLabel = 'Could not verify'; checkDetail = 'Server accepts any address'; checkTone = 'warning'; }
  else if (lead.emailVerificationStatus === 'do_not_mail') { checkLabel = 'Blocked'; checkDetail = 'Blocked by verification policy'; checkTone = 'bad'; }
  else if (lead.emailVerificationStatus && lead.emailVerificationStatus !== 'not_checked') {
    checkLabel = 'Could not verify'; checkTone = 'warning';
    checkDetail = ({ smtp_greeting_rejected: 'Mail server refused the check', timeout: 'Mail server did not respond',
      temporary_rejection: 'Mail server asked to try later', connection_failed: 'Could not reach the mail server',
      dns_error: 'Domain lookup unavailable', verification_service_unavailable: 'Verification service unavailable' } as Record<string, string>)
      [lead.emailVerificationSubStatus ?? ''] ?? 'Mailbox validity is still unknown';
  }
  return { sendingLabel, sendingDetail, checkLabel, checkDetail, checkTone, latestActivity };
}

export function contactStatusLabel(status: string): string {
  return ({ NotContacted: 'Not contacted', ReadyForManualOutreach: 'Ready for outreach', Contacted: 'Contacted',
    Replied: 'Replied', NotInterested: 'Not interested', DoNotContact: 'Do not contact' } as Record<string, string>)[status] ?? status;
}
