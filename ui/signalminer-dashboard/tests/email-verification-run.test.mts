import test from 'node:test';
import assert from 'node:assert/strict';
import { runEmailVerification } from '../src/app/email-verification-run.ts';

const targets = Array.from({ length: 5 }, (_, i) => ({ leadId: String(i), email: `person${i}@example.com` }));
const valid = { isEmailVerified: true, emailVerificationStatus: 'valid' };

test('verification classifies invalid separately from unknown and catches every target', async () => {
  const statuses = ['valid', 'invalid', 'unknown', 'catch-all', 'do_not_mail'];
  const calls: string[] = [];
  const result = await runEmailVerification(targets, async target => {
    calls.push(target.leadId);
    const status = statuses[Number(target.leadId)];
    return { isEmailVerified: status === 'valid', emailVerificationStatus: status };
  }, new AbortController().signal, () => {});
  assert.equal(calls.length, 5); assert.equal(result.checked, 5);
  assert.equal(result.valid, 1); assert.equal(result.invalid, 1); assert.equal(result.unknown, 2);
  assert.equal(result.blocked, 1); assert.equal(result.remaining, 0); assert.equal(result.stopped, false);
});

test('stop preserves completed results and starts no further request', async () => {
  const stop = new AbortController(); let calls = 0;
  const result = await runEmailVerification(targets, async () => { calls++; stop.abort(); return valid; }, stop.signal, () => {});
  assert.equal(calls, 1); assert.equal(result.checked, 1); assert.equal(result.remaining, 4); assert.equal(result.stopped, true);
});

test('changed and deleted records are skipped without invalidating them', async () => {
  const result = await runEmailVerification(targets, async target => {
    if (target.leadId === '1') throw { status: 409 };
    if (target.leadId === '2') throw { status: 404 };
    return valid;
  }, new AbortController().signal, () => {});
  assert.equal(result.skipped, 2); assert.equal(result.checked, 3); assert.equal(result.invalid, 0); assert.equal(result.remaining, 0);
});

test('remote outage stops remaining checks without marking addresses invalid or retrying', async () => {
  let calls = 0;
  const result = await runEmailVerification(targets, async () => {
    calls++; throw { status: 503, error: { message: 'Verifier unavailable', lead: { isEmailVerified: false, emailVerificationStatus: 'unavailable' } } };
  }, new AbortController().signal, () => {});
  assert.equal(calls, 1); assert.equal(result.checked, 1); assert.equal(result.unknown, 1);
  assert.equal(result.invalid, 0); assert.equal(result.remaining, 4); assert.equal(result.stopped, true);
});

test('network failure leaves the current address unchecked and stops', async () => {
  const result = await runEmailVerification(targets, async () => { throw { status: 0 }; }, new AbortController().signal, () => {});
  assert.equal(result.checked, 0); assert.equal(result.remaining, 5); assert.equal(result.invalid, 0); assert.equal(result.stopped, true);
});
