import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const linkHandlers = new Set<(c: { status: string }) => void>();
const disposers: Array<ReturnType<typeof vi.fn>> = [];

vi.mock('$lib/stores/messages', () => ({
  onConnectionChange: (h: (c: { status: string }) => void) => {
    linkHandlers.add(h);
    return () => linkHandlers.delete(h);
  }
}));

vi.mock('$lib/stores/rpc', () => ({
  silenceDeadline: (_id: string, ms: number, onSilence: () => void) => {
    const timer = setTimeout(onSilence, ms);
    const dispose = vi.fn(() => clearTimeout(timer));
    disposers.push(dispose);
    return dispose;
  }
}));

import {
  createAttemptHolder, provesSessionGone, startPendingAttempt, heldElsewhereHolder, takeoverOffer
} from './agent-attempt';

describe('agent attempt lifecycle', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    linkHandlers.clear();
    disposers.length = 0;
  });
  afterEach(() => vi.useRealTimers());

  it('treats only the typed code as proof the session is gone', () => {
    expect(provesSessionGone({ code: 'session-gone' })).toBe(true);
    expect(provesSessionGone({ code: undefined })).toBe(false);
    expect(provesSessionGone({ code: 'other' })).toBe(false);
    expect(provesSessionGone({})).toBe(false);
    expect(provesSessionGone(null)).toBe(false);
  });

  it('fires once on silence and once only', () => {
    const onSilence = vi.fn();
    startPendingAttempt({ correlationId: 'a', timeoutMs: 100, onSilence });
    vi.advanceTimersByTime(150);
    expect(onSilence).toHaveBeenCalledTimes(1);
    for (const h of linkHandlers) h({ status: 'disconnected' });
    expect(onSilence).toHaveBeenCalledTimes(1);
  });

  it('settles when the transport link drops, without waiting for the deadline', () => {
    const onSilence = vi.fn();
    startPendingAttempt({ correlationId: 'a', timeoutMs: 60_000, onSilence });
    for (const h of linkHandlers) h({ status: 'connected' });
    expect(onSilence).not.toHaveBeenCalled();
    for (const h of linkHandlers) h({ status: 'disconnected' });
    expect(onSilence).toHaveBeenCalledTimes(1);
  });

  it('disposing removes both the deadline and the link subscription', () => {
    const onSilence = vi.fn();
    const dispose = startPendingAttempt({ correlationId: 'a', timeoutMs: 100, onSilence });
    dispose();
    dispose(); // idempotent
    vi.advanceTimersByTime(500);
    expect(onSilence).not.toHaveBeenCalled();
    expect(linkHandlers.size).toBe(0);
    expect(disposers[0]).toHaveBeenCalledTimes(1);
  });

  it('beginning a new attempt disposes the previous one so its timer cannot fire', () => {
    const first = vi.fn();
    const second = vi.fn();
    const holder = createAttemptHolder();
    holder.begin({ correlationId: 'one', timeoutMs: 100, onSilence: first });
    holder.begin({ correlationId: 'two', timeoutMs: 100, onSilence: second });
    expect(disposers[0]).toHaveBeenCalledTimes(1);
    expect(linkHandlers.size).toBe(1);

    vi.advanceTimersByTime(150);
    expect(first).not.toHaveBeenCalled();
    expect(second).toHaveBeenCalledTimes(1);
  });

  it('settle disposes the current attempt and leaves nothing subscribed', () => {
    const holder = createAttemptHolder();
    holder.begin({ correlationId: 'one', timeoutMs: 100, onSilence: vi.fn() });
    holder.settle();
    expect(linkHandlers.size).toBe(0);
    holder.settle(); // safe with nothing pending
  });
});

describe('held elsewhere', () => {
  it('names the holder only for a typed refusal that carries one', () => {
    expect(heldElsewhereHolder({ code: 'held-elsewhere', holderClientId: 'client-a' })).toBe('client-a');
    // No holder, nothing to name in a takeover — so nothing to offer.
    expect(heldElsewhereHolder({ code: 'held-elsewhere' })).toBeNull();
    expect(heldElsewhereHolder({ code: 'held-elsewhere', holderClientId: '' })).toBeNull();
    // Another failure that happens to carry an id is not a refusal.
    expect(heldElsewhereHolder({ code: 'session-gone', holderClientId: 'client-a' })).toBeNull();
    expect(heldElsewhereHolder(null)).toBeNull();
  });

  it('offers the takeover as an act the user chooses, not a retry', () => {
    const takeOver = vi.fn();
    const offer = takeoverOffer(takeOver);
    expect(offer.actionLabel).toBe('Take over');
    expect(takeOver).not.toHaveBeenCalled();
    offer.onRetry();
    expect(takeOver).toHaveBeenCalledTimes(1);
  });
});
