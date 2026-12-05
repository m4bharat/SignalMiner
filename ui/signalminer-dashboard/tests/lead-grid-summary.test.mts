import test from 'node:test';
import assert from 'node:assert/strict';
import { leadGridSummary, contactStatusLabel } from '../src/app/lead-grid-summary.ts';

test('unknown verification explains the connection problem without calling a domain invalid', () => {
  const summary = leadGridSummary({ publicEmail: 'hello@example.com', contactStatus: 'NotContacted',
    emailSendStatus: 'Failed', emailVerificationStatus: 'unknown', emailVerificationSubStatus: 'smtp_greeting_rejected' });
  assert.equal(summary.checkLabel, 'Could not verify');
  assert.equal(summary.checkDetail, 'Mail server refused the check');
  assert.equal(summary.checkTone, 'warning');
  assert.equal(summary.sendingDetail, 'Email check blocked sending');
});

test('last activity excludes test messages and finds the newest actual send or failure', () => {
  const summary = leadGridSummary({ contactStatus: 'Replied', emailSendStatus: 'Sent', emailLogs: [
    { kind: 'Sent email', occurredAt: '2026-12-01T10:00:00Z', isTest: false },
    { kind: 'Test email', occurredAt: '2026-12-03T10:00:00Z', isTest: true },
    { kind: 'Failed', occurredAt: '2026-12-02T10:00:00Z', isTest: false }
  ] });
  assert.equal(summary.sendingLabel, 'Sent');
  assert.equal(summary.sendingDetail, 'Submitted to email provider');
  assert.equal(summary.latestActivity?.kind, 'Failed');
  assert.equal(summary.latestActivity?.occurredAt, '2026-12-02T10:00:00Z');
});

test('suppressed verified contacts never display ready to send', () => {
  const summary = leadGridSummary({ publicEmail: 'a@example.com', contactStatus: 'DoNotContact', isEmailVerified: true });
  assert.equal(summary.checkLabel, 'Verified');
  assert.equal(summary.sendingDetail, 'Further sending blocked');
  assert.equal(contactStatusLabel('DoNotContact'), 'Do not contact');
});

test('missing email and a confirmed invalid address have different labels', () => {
  assert.equal(leadGridSummary({ contactStatus: 'NotContacted' }).checkLabel, 'No email');
  assert.equal(leadGridSummary({ contactStatus: 'NotContacted', publicEmail: '   ', isEmailVerified: true }).checkLabel, 'No email');
  const invalid = leadGridSummary({ publicEmail: 'a@example.com', contactStatus: 'NotContacted',
    emailSendStatus: 'InvalidEmail', emailVerificationStatus: 'invalid' });
  assert.equal(invalid.checkLabel, 'Invalid');
  assert.equal(invalid.checkTone, 'bad');
});
