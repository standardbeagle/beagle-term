import { describe, it, expect } from 'vitest';
import {
  resolveActivityState, demandsAttention, STALL_AFTER_MS, ACTIVITY_STATE_LABEL
} from '$lib/utils/activity-state';

const base = { connected: true, busy: false, blockedOnUser: false, lastActivityAt: 0, now: 0 };

describe('resolveActivityState', () => {
  it('reports disconnected regardless of anything else', () => {
    // Nothing else is meaningful about a dead connection — including a stale "busy".
    expect(resolveActivityState({ ...base, connected: false, busy: true })).toBe('disconnected');
    expect(resolveActivityState({ ...base, connected: false, blockedOnUser: true })).toBe('disconnected');
  });

  it('ranks blocked-on-user above busy', () => {
    // A turn is technically still open while a permission prompt is up, but the agent is not
    // working — reporting it as working is what let prompts sit unanswered behind a spinner.
    expect(resolveActivityState({ ...base, busy: true, blockedOnUser: true })).toBe('needs-input');
  });

  it('is ready when connected and idle', () => {
    expect(resolveActivityState({ ...base })).toBe('ready');
  });

  it('is working while busy and recently productive', () => {
    expect(resolveActivityState({ ...base, busy: true, lastActivityAt: 1_000, now: 1_000 + STALL_AFTER_MS }))
      .toBe('working');
  });

  it('becomes stalled only after the silence threshold', () => {
    // Measured from the last OUTPUT, not from when the request began: slow is not dead.
    const justUnder = { ...base, busy: true, lastActivityAt: 0, now: STALL_AFTER_MS };
    const justOver = { ...base, busy: true, lastActivityAt: 0, now: STALL_AFTER_MS + 1 };
    expect(resolveActivityState(justUnder)).toBe('working');
    expect(resolveActivityState(justOver)).toBe('stalled');
  });

  it('never calls an idle thing stalled, however long it has been quiet', () => {
    expect(resolveActivityState({ ...base, busy: false, lastActivityAt: 0, now: 10 * STALL_AFTER_MS }))
      .toBe('ready');
  });

  it('has a label for every state', () => {
    for (const s of ['disconnected', 'needs-input', 'stalled', 'working', 'ready'] as const) {
      expect(ACTIVITY_STATE_LABEL[s]).toBeTruthy();
    }
  });
});

describe('demandsAttention', () => {
  it('always demands attention when blocked on the user', () => {
    expect(demandsAttention('needs-input')).toBe(true);
    expect(demandsAttention('needs-input', { idleAwaitsUser: false })).toBe(true);
  });

  it('treats idle as waiting only for conversations', () => {
    // An idle AGENT is waiting for your next prompt; an idle widget panel is just a panel.
    expect(demandsAttention('ready', { idleAwaitsUser: true })).toBe(true);
    expect(demandsAttention('ready')).toBe(false);
  });

  it('never demands attention for states where the thing is still moving', () => {
    expect(demandsAttention('working', { idleAwaitsUser: true })).toBe(false);
    expect(demandsAttention('stalled', { idleAwaitsUser: true })).toBe(false);
    expect(demandsAttention('disconnected', { idleAwaitsUser: true })).toBe(false);
  });
});
