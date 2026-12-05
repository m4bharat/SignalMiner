export interface VerificationTarget { leadId: string; email: string; }
export interface VerificationProgress {
  total: number; checked: number; valid: number; invalid: number; unknown: number;
  blocked: number; skipped: number; remaining: number; current: string; stopped: boolean; error: string;
}

export async function runEmailVerification<T extends { isEmailVerified: boolean; emailVerificationStatus: string }>(
  targets: readonly VerificationTarget[], verify: (target: VerificationTarget) => Promise<T>,
  signal: AbortSignal, changed: (progress: VerificationProgress) => void
): Promise<VerificationProgress> {
  const state: VerificationProgress = { total: targets.length, checked: 0, valid: 0, invalid: 0,
    unknown: 0, blocked: 0, skipped: 0, remaining: targets.length, current: '', stopped: false, error: '' };
  for (const target of targets) {
    if (signal.aborted) { state.stopped = true; break; }
    state.current = target.email; changed({ ...state });
    try {
      const result = await verify(target);
      state.checked++;
      if (result.isEmailVerified) state.valid++;
      else if (result.emailVerificationStatus === 'invalid') state.invalid++;
      else if (result.emailVerificationStatus === 'do_not_mail') state.blocked++;
      else state.unknown++;
    } catch (error) {
      const failure = error as { status?: number; error?: { message?: string; lead?: T } };
      if (failure.status === 404 || failure.status === 409) state.skipped++;
      else {
        // An outage is not an invalid mailbox. Stop instead of repeating failing calls.
        if (failure.error?.lead) { state.checked++; state.unknown++; }
        state.error = failure.error?.message || 'Verification stopped because a request failed. Completed results were saved; no emails were sent.';
        state.stopped = true;
        state.remaining = state.total - state.checked - state.skipped;
        break;
      }
    }
    state.remaining = state.total - state.checked - state.skipped;
    changed({ ...state });
  }
  if (signal.aborted && state.remaining > 0) state.stopped = true;
  state.current = ''; changed({ ...state });
  return state;
}
