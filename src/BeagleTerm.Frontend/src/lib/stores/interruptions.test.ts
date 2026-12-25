import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

/**
 * The interruptions store finally has consumers — a pane marker and a tombstone — and both of
 * them act on it rather than just reading it. That turns two of its properties into contracts:
 * a dismissal has to RETIRE the record that produced the marker (or the same loss is reported
 * again on the next reload, forever), and the list has to be bounded (a page reconnecting against
 * a dead daemon reports one interruption per attachment per attempt).
 */

vi.mock('$lib/stores/notifications.svelte', () => ({
  notificationStore: { showToast: vi.fn(), record: vi.fn() }
}));

// The store subscribes to `sm:daemon-stopped` at module load, so the bus has to be stubbed
// before the import below — vi.mock is hoisted, which is what makes that work.
// vi.hoisted, not a plain const: the store subscribes while it is being imported, which happens
// before this module's body runs — a plain const would still be in its temporal dead zone.
const { handlers } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>()
}));
vi.mock('$lib/stores/messages', () => ({
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  // rail-cells (the Inbox projection) reaches rpc.ts, which subscribes to these at load.
  send: vi.fn(),
  onConnectionChange: vi.fn(() => () => {}),
  discardQueued: vi.fn()
}));

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

import { interruptions, describeInterruption, describeLostSession, lostSessionLine, QUIET_RETRY_DELAYS_MS } from './interruptions.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { hostRecovery } from './host-recovery.svelte';
import { projectInterruptions } from './rail-cells';

beforeEach(() => {
  interruptions.reset();
  hostRecovery.reset();
});

describe('reporting', () => {
  it('marks each session so its own pane can ask about itself', () => {
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1', 'p-2'], reason: 'daemon-restarted'
    });

    expect(interruptions.reasonFor('p-1')).toBe('daemon-restarted');
    expect(interruptions.reasonFor('p-2')).toBe('daemon-restarted');
    expect(interruptions.reasonFor('p-3')).toBeUndefined();
  });

  it('carries the holder, so a marker can offer a takeover', () => {
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'held-elsewhere',
      holderClientId: 'client-2'
    });

    expect(interruptions.entryFor('p-1')?.holderClientId).toBe('client-2');
  });

  it('drops a report with no sessions rather than rendering "0 sessions"', () => {
    interruptions.report({ sessionManagerId: 'sm-1', sessionIds: [], reason: 'daemon-restarted' });
    expect(interruptions.interruptions).toHaveLength(0);
  });

  it('is bounded — a page that reconnects in a loop cannot grow it forever', () => {
    for (let i = 0; i < 120; i++) {
      interruptions.report({
        sessionManagerId: 'sm-1', sessionIds: [`p-${i}`], reason: 'daemon-restarted'
      });
    }

    expect(interruptions.interruptions.length).toBeLessThanOrEqual(50);
    // The newest survive: they describe the state the user is in now.
    expect(interruptions.interruptions.at(-1)!.sessionIds).toEqual(['p-119']);
  });
});

describe('deduping repeat reports of the same casualty', () => {
  it('replaces rather than stacks a second report for the same owner+reason', () => {
    const firstRetry = vi.fn();
    const secondRetry = vi.fn();
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'unverified',
      ownerProcessId: 'proc-a', retry: firstRetry
    });
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'unverified',
      ownerProcessId: 'proc-a', retry: secondRetry
    });

    expect(interruptions.interruptions).toHaveLength(1);
    // Newest closures win: `entryFor` no longer answers with the stale first retry.
    interruptions.entryFor('p-1')?.retry?.();
    expect(firstRetry).not.toHaveBeenCalled();
    expect(secondRetry).toHaveBeenCalled();
  });

  it('does not re-toast a deduped repeat', () => {    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'unverified', ownerProcessId: 'proc-a'
    });
    (notificationStore.showToast as ReturnType<typeof vi.fn>).mockClear();

    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'unverified', ownerProcessId: 'proc-a'
    });

    expect(notificationStore.showToast).not.toHaveBeenCalled();
  });

  it('does not dedupe reports with the same owner but a different reason', () => {
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'unverified', ownerProcessId: 'proc-a'
    });
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'daemon-restarted', ownerProcessId: 'proc-a'
    });

    expect(interruptions.interruptions).toHaveLength(2);
  });

  it('falls back to the session id set when no owner is named', () => {
    interruptions.report({ sessionManagerId: 'sm-1', sessionIds: ['p-1', 'p-2'], reason: 'daemon-restarted' });
    interruptions.report({ sessionManagerId: 'sm-1', sessionIds: ['p-2', 'p-1'], reason: 'daemon-restarted' });

    expect(interruptions.interruptions).toHaveLength(1);
  });

  /**
   * Two reports for one owner with different lost sets are different casualties. Keying on the
   * owner alone let the second replace the first — the first entry's tombstones lost their
   * Dismiss/Restart while `lostSessions` still marked them.
   */
  it('keeps both entries when one owner reports two different lost sets', () => {
    const restartOne = vi.fn();
    const restartTwo = vi.fn();
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'daemon-restarted',
      ownerProcessId: 'proc-a', restart: restartOne
    });
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-2'], reason: 'daemon-restarted',
      ownerProcessId: 'proc-a', restart: restartTwo
    });

    expect(interruptions.interruptions).toHaveLength(2);
    interruptions.entryFor('p-1')?.restart?.('p-1');
    interruptions.entryFor('p-2')?.restart?.('p-2');
    expect(restartOne).toHaveBeenCalledWith('p-1');
    expect(restartTwo).toHaveBeenCalledWith('p-2');
  });
});

describe('dismissing one session', () => {
  it('retires the record behind it, so a reload does not report it again', () => {
    const retire = vi.fn();
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'daemon-restarted', retire
    });

    interruptions.dismissSession('p-1');

    expect(retire).toHaveBeenCalledWith('p-1');
    expect(interruptions.reasonFor('p-1')).toBeUndefined();
    expect(interruptions.interruptions).toHaveLength(0);
  });

  it('leaves the other casualties of the same interruption in place', () => {
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1', 'p-2'], reason: 'daemon-restarted'
    });

    interruptions.dismissSession('p-1');

    expect(interruptions.reasonFor('p-1')).toBeUndefined();
    expect(interruptions.reasonFor('p-2')).toBe('daemon-restarted');
    expect(interruptions.interruptions).toHaveLength(1);
  });

  it('is a no-op for a session nobody reported', () => {
    expect(() => interruptions.dismissSession('nothing')).not.toThrow();
  });
});

/**
 * A daemon that was stopped on purpose (`tman stop-daemon`, an install, a replace) broadcasts
 * `server.shuttingDown` before it tears down, and the GUI relays it as `sm:daemon-stopped`.
 * Until this existed the GUI learned of it only when the health watchdog timed out, and told the
 * user "disconnected" — the same thing it says for a crash and for a dropped VPN, neither of
 * which is true and both of which invite a retry that cannot work.
 */
describe('a daemon that was stopped deliberately', () => {
  it('says why, and that a retry will not bring it back', () => {
    emit('sm:daemon-stopped', {
      sessionId: 'sm-1', reason: '--stop-local', instanceId: 'daemon-a'
    });

    expect(interruptions.interruptions).toHaveLength(1);
    const entry = interruptions.interruptions[0];
    expect(entry.reason).toBe('daemon-stopped');
    expect(entry.detail).toBe('--stop-local');
    expect(entry.daemonInstanceId).toBe('daemon-a');
    const text = describeInterruption(entry);
    expect(text).toContain('--stop-local');
    expect(text).toContain('will not bring them back');
  });

  it('names the host that stopped, so a GUI on two of them is not ambiguous', () => {
    emit('sm:daemon-stopped', { sessionId: 'sm-wsl', reason: 'install', instanceId: 'daemon-a' });
    emit('sm:daemon-stopped', { sessionId: 'sm-ssh', reason: 'install', instanceId: 'daemon-b' });

    expect(interruptions.interruptions.map((i) => i.sessionManagerId))
      .toEqual(['sm-wsl', 'sm-ssh']);
    // `sessionManagerId` wins over the injected `sessionId` when the payload carries both, the
    // way RoutingSessionId resolves the same two names on the backend.
    emit('sm:daemon-stopped', {
      sessionManagerId: 'sm-real', sessionId: 'sm-injected', instanceId: 'daemon-c'
    });
    expect(interruptions.interruptions.at(-1)!.sessionManagerId).toBe('sm-real');
  });

  it('is dropped when nothing attributes it, rather than reported against no host', () => {
    emit('sm:daemon-stopped', { reason: 'install', instanceId: 'daemon-a' });
    expect(interruptions.interruptions).toHaveLength(0);
  });

  it('does not repeat itself for the same daemon', () => {
    emit('sm:daemon-stopped', { sessionId: 'sm-1', reason: 'install', instanceId: 'daemon-a' });
    emit('sm:daemon-stopped', { sessionId: 'sm-1', reason: 'install', instanceId: 'daemon-a' });

    expect(interruptions.interruptions).toHaveLength(1);
    // A genuinely different daemon on the same host is a second death, not a repeat.
    emit('sm:daemon-stopped', { sessionId: 'sm-1', reason: 'install', instanceId: 'daemon-b' });
    expect(interruptions.interruptions).toHaveLength(2);
  });

  it('leaves an existing casualty report and its pane markers alone', () => {
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'daemon-restarted', what: 'terminal'
    });

    emit('sm:daemon-stopped', { sessionId: 'sm-1', reason: 'install', instanceId: 'daemon-a' });

    expect(interruptions.interruptions).toHaveLength(2);
    expect(interruptions.reasonFor('p-1')).toBe('daemon-restarted');
    expect(interruptions.entryFor('p-1')?.what).toBe('terminal');
  });

  it('survives the sweep that removes interruptions emptied by a dismissal', () => {
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'daemon-restarted'
    });
    emit('sm:daemon-stopped', { sessionId: 'sm-1', reason: 'install', instanceId: 'daemon-a' });

    interruptions.dismissSession('p-1');

    // The casualty record is gone; the reason it happened is not.
    expect(interruptions.interruptions).toHaveLength(1);
    expect(interruptions.interruptions[0].reason).toBe('daemon-stopped');
  });
});

/**
 * The dock card is the one place a docked (hidden) process is visible, and it knows only its
 * process id. A loss that rendered only in the pane was invisible for exactly the processes in
 * the dock, so a report can name the owning process and the card asks by it.
 */
describe('forOwner', () => {
  it('answers by the owning process, not by session id', () => {
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'daemon-restarted',
      ownerProcessId: 'proc-a'
    });

    expect(interruptions.forOwner('proc-a')).toBe('daemon-restarted');
    expect(interruptions.forOwner('proc-b')).toBeUndefined();
  });

  it('is undefined for a report that named no owner', () => {
    interruptions.report({ sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'daemon-restarted' });
    expect(interruptions.forOwner('proc-a')).toBeUndefined();
  });

  it('clears once every session under the owner is dismissed', () => {
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1', 'p-2'], reason: 'daemon-restarted',
      ownerProcessId: 'proc-a'
    });

    interruptions.dismissSession('p-1');
    expect(interruptions.forOwner('proc-a')).toBe('daemon-restarted');
    interruptions.dismissSession('p-2');
    expect(interruptions.forOwner('proc-a')).toBeUndefined();
  });

  it('carries the reporter\'s restart, so the marker can offer it', () => {
    const restart = vi.fn();
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'daemon-restarted',
      ownerProcessId: 'proc-a', restart
    });

    interruptions.entryFor('p-1')?.restart?.('p-1');
    expect(restart).toHaveBeenCalledWith('p-1');
  });

  it('prefers the reason the user can act on over a restart', () => {
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'daemon-restarted', ownerProcessId: 'proc-a'
    });
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-2'], reason: 'held-elsewhere', ownerProcessId: 'proc-a',
      holderClientId: 'c-2'
    });

    expect(interruptions.forOwner('proc-a')).toBe('held-elsewhere');
  });

  it('carries whether the restart will have to ask where, and the user\'s choice through to it', () => {
    const restart = vi.fn(() => ({ ok: true as const }));
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'daemon-restarted',
      ownerProcessId: 'proc-a', restart, restartNeedsCwd: (id) => id === 'p-1'
    });
    const entry = interruptions.entryFor('p-1')!;
    expect(entry.restartNeedsCwd?.('p-1')).toBe(true);
    entry.restart?.('p-1', { cwd: '/home/u/proj' });
    expect(restart).toHaveBeenCalledWith('p-1', { cwd: '/home/u/proj' });
  });
});

/**
 * The reported case: one owner ("claude" on buildhost2) holding two lost inline terminals. Dismiss on
 * each must clear every surface that shows the loss — the dock card asks `forOwner`, the rail and
 * the Inbox's "To review" row read `projectInterruptions` through `stillLost` (rail.svelte.ts) —
 * and retire each record so a reload does not bring it back.
 */
describe('Dismiss clears the Inbox row and the dock card', () => {
  it('leaves nothing projected, owned or casualty once both tombstones are dismissed', () => {
    const retire = vi.fn();
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1', 'p-2'], reason: 'daemon-restarted',
      ownerProcessId: 'proc-claude', what: 'terminal', retire
    });
    const project = () => projectInterruptions(
      interruptions.interruptions,
      (s, reason) => interruptions.reasonFor(s) === reason,
      (p) => (p === 'proc-claude' ? 'desk-1' : undefined)
    );
    expect(project().get('desk-1')?.items).toHaveLength(1);

    interruptions.dismissSession('p-1');
    expect(project().get('desk-1')?.items[0].sessionIds).toEqual(['p-2']);
    expect(interruptions.forOwner('proc-claude')).toBe('daemon-restarted');

    interruptions.dismissSession('p-2');
    expect(project().size).toBe(0);
    expect(interruptions.forOwner('proc-claude')).toBeUndefined();
    expect(interruptions.restartCasualtiesFor('proc-claude')).toEqual([]);
    expect(retire.mock.calls).toEqual([['p-1'], ['p-2']]);
  });
});

/**
 * A notification the daemon had no room for (`server.busy`) is the daemon's own host notice now (HostNotices.Busy,
 * a post in the host's queue): the window keeps no handler of its own, so it neither toasts nor records it.
 */
describe('a refused daemon notification', () => {
  it('is not the window\'s to say: no toast, no history entry', () => {
    vi.mocked(notificationStore.showToast).mockClear();
    vi.mocked(notificationStore.record).mockClear();
    emit('sm:server-busy', { method: 'acp.permission_response' });
    expect(notificationStore.showToast).not.toHaveBeenCalled();
    expect(notificationStore.record).not.toHaveBeenCalled();
  });
});

/**
 * Quiet recovery: an `unverified` casualty whose reporter can retry is retried first, and shown
 * only when every attempt failed. Most are blips, and a marker for each trained users to ignore
 * them. Still on evidence — only the reporter's `clearSession` counts as recovered.
 */
describe('quiet recovery of an unverified casualty', () => {
  const total = QUIET_RETRY_DELAYS_MS.reduce((a, b) => a + b, 0);

  beforeEach(() => {
    vi.useFakeTimers();
    vi.mocked(notificationStore.showToast).mockClear();
    vi.mocked(notificationStore.record).mockClear();
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  function quietReport(retry: () => void | Promise<unknown>, onSurface = vi.fn()) {
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['s1'], reason: 'unverified', ownerProcessId: 'p1',
      retry, recoverQuietly: true, onSurface
    });
    return onSurface;
  }

  it('shows nothing while it retries, and nothing at all once the reporter proves it back', async () => {
    const retry = vi.fn(() => { interruptions.clearSession('s1'); });
    const onSurface = quietReport(retry);

    expect(interruptions.reasonFor('s1')).toBeUndefined();
    expect(interruptions.isRecovering('s1')).toBe(true);

    await vi.advanceTimersByTimeAsync(total * 2);

    expect(retry).toHaveBeenCalledTimes(1);
    expect(interruptions.isRecovering('s1')).toBe(false);
    expect(interruptions.reasonFor('s1')).toBeUndefined();
    expect(interruptions.interruptions).toHaveLength(0);
    expect(notificationStore.showToast).not.toHaveBeenCalled();
    expect(onSurface).not.toHaveBeenCalled();
  });

  it('surfaces exactly as an immediate report would once every attempt failed', async () => {
    const retry = vi.fn();
    const onSurface = quietReport(retry);

    await vi.advanceTimersByTimeAsync(total - 1);
    expect(interruptions.reasonFor('s1')).toBeUndefined();

    await vi.advanceTimersByTimeAsync(1);
    expect(retry).toHaveBeenCalledTimes(QUIET_RETRY_DELAYS_MS.length);
    expect(interruptions.reasonFor('s1')).toBe('unverified');
    expect(interruptions.forOwner('p1')).toBe('unverified');
    // Its pane marker and the Inbox say it; the history files it once; nothing is toasted.
    expect(notificationStore.record).toHaveBeenCalledTimes(1);
    expect(notificationStore.showToast).not.toHaveBeenCalled();
    expect(onSurface).toHaveBeenCalledTimes(1);
    // The marker's Retry is the reporter's, as before.
    expect(interruptions.entryFor('s1')?.retry).toBe(retry);
  });

  it('waits for each attempt to settle, so two attaches never race', async () => {
    let settle: () => void = () => {};
    const retry = vi.fn(() => new Promise<void>((r) => { settle = r; }));
    quietReport(retry);

    await vi.advanceTimersByTimeAsync(total * 3);
    expect(retry).toHaveBeenCalledTimes(1);

    settle();
    await vi.advanceTimersByTimeAsync(QUIET_RETRY_DELAYS_MS[1]);
    expect(retry).toHaveBeenCalledTimes(2);
  });

  it('a repeat while recovering keeps the schedule, so a flapping link cannot hide forever', async () => {
    const retry = vi.fn();
    quietReport(retry);
    await vi.advanceTimersByTimeAsync(total - 100);
    quietReport(retry);
    await vi.advanceTimersByTimeAsync(100);
    expect(interruptions.reasonFor('s1')).toBe('unverified');
    expect(interruptions.interruptions).toHaveLength(1);
  });

  it('does not spend its attempts while the host is still reconnecting', async () => {
    // Six sessions on one host used to burn their three attempts in ~9s of the host's reconnect
    // backoff, then surface together just before the host came back.
    hostRecovery.observe('me@buildhost2:22', 'reconnecting');
    const retry = vi.fn();
    interruptions.report({
      sessionManagerId: 'sm-1', connectionKey: 'me@buildhost2:22', sessionIds: ['s1'],
      reason: 'unverified', ownerProcessId: 'p1', retry, recoverQuietly: true
    });
    expect(hostRecovery.recoveringOn('me@buildhost2:22')).toBe(1);

    await vi.advanceTimersByTimeAsync(total * 10);
    expect(retry).not.toHaveBeenCalled();
    expect(interruptions.reasonFor('s1')).toBeUndefined();

    hostRecovery.observe('me@buildhost2:22', 'connected');
    await vi.advanceTimersByTimeAsync(total);
    expect(retry).toHaveBeenCalledTimes(QUIET_RETRY_DELAYS_MS.length);
    expect(interruptions.reasonFor('s1')).toBe('unverified');
    expect(hostRecovery.recoveringOn('me@buildhost2:22')).toBe(0);
  });

  it("surfaces at once when the host's reconnect gives up", async () => {
    hostRecovery.observe('me@buildhost2:22', 'reconnecting');
    const retry = vi.fn();
    interruptions.report({
      sessionManagerId: 'sm-1', connectionKey: 'me@buildhost2:22', sessionIds: ['s1'],
      reason: 'unverified', ownerProcessId: 'p1', retry, recoverQuietly: true
    });
    await vi.advanceTimersByTimeAsync(QUIET_RETRY_DELAYS_MS[0]);
    hostRecovery.observe('me@buildhost2:22', 'failed');
    await vi.advanceTimersByTimeAsync(0);
    expect(retry).not.toHaveBeenCalled();
    expect(interruptions.reasonFor('s1')).toBe('unverified');
  });

  it('a dismissal during the host wait releases the host count', async () => {
    hostRecovery.observe('me@buildhost2:22', 'reconnecting');
    interruptions.report({
      sessionManagerId: 'sm-1', connectionKey: 'me@buildhost2:22', sessionIds: ['s1'],
      reason: 'unverified', ownerProcessId: 'p1', retry: vi.fn(), recoverQuietly: true
    });
    await vi.advanceTimersByTimeAsync(QUIET_RETRY_DELAYS_MS[0]);
    interruptions.dismissSession('s1');
    await vi.advanceTimersByTimeAsync(0);
    expect(hostRecovery.recoveringOn('me@buildhost2:22')).toBe(0);
  });

  it('marks the pane and files one history entry per host, with no toast', async () => {
    vi.mocked(notificationStore.showToast).mockClear();
    vi.mocked(notificationStore.record).mockClear();
    interruptions.report({ sessionManagerId: 'a', connectionKey: 'h1', sessionIds: ['s1'], reason: 'daemon-restarted' });
    interruptions.report({ sessionManagerId: 'b', connectionKey: 'h2', sessionIds: ['s2'], reason: 'daemon-restarted' });
    expect(notificationStore.showToast).not.toHaveBeenCalled();
    expect(interruptions.reasonFor('s1')).toBe('daemon-restarted');
    const opts = vi.mocked(notificationStore.record).mock.calls.map((c) => c[2] as { dedupeKey?: string; scope?: string });
    expect(opts.map((o) => o.dedupeKey)).toEqual(['sessions-interrupted:h1|daemon-restarted', 'sessions-interrupted:h2|daemon-restarted']);
    expect(opts.every((o) => o.scope === 'host')).toBe(true);
  });

  it('stays hidden once dismissed during the window', async () => {
    const onSurface = quietReport(vi.fn());
    interruptions.dismissSession('s1');
    await vi.advanceTimersByTimeAsync(total * 2);
    expect(interruptions.reasonFor('s1')).toBeUndefined();
    expect(onSurface).not.toHaveBeenCalled();
  });

  it('never hides a verdict: other reasons, and a report with no retry, show at once', () => {
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['s2'], reason: 'unverified', recoverQuietly: true
    });
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['s3'], reason: 'held-elsewhere', retry: vi.fn(), recoverQuietly: true
    });
    expect(interruptions.reasonFor('s2')).toBe('unverified');
    expect(interruptions.reasonFor('s3')).toBe('held-elsewhere');
  });
});

describe('a host whose daemon restarted', () => {
  it('is filed once for the host, never toasted, and its casualties mark their panes', () => {
    const toast = vi.mocked(notificationStore.showToast);
    const record = vi.mocked(notificationStore.record);
    toast.mockClear();
    record.mockClear();

    emit('connection:daemonRestarted', { connectionKey: 'me@buildhost2:22', daemonInstanceId: 'd-2' });
    emit('connection:daemonRestarted', { connectionKey: 'me@buildhost2:22', daemonInstanceId: 'd-2' });
    expect(record).toHaveBeenCalledTimes(1);
    expect(record.mock.calls[0][0]).toBe('Session daemon restarted');
    expect(record.mock.calls[0][1]).toContain('buildhost2');

    for (const id of ['p-1', 'p-2', 'p-3']) {
      interruptions.report({
        sessionManagerId: 'sm-1', sessionIds: [id], reason: 'daemon-restarted', connectionKey: 'me@buildhost2:22'
      });
    }
    expect(interruptions.reasonFor('p-3')).toBe('daemon-restarted');
    expect(record).toHaveBeenCalledTimes(1);
    expect(toast).not.toHaveBeenCalled();
  });

  it('does not quiet the casualties of a different host', () => {
    const record = vi.mocked(notificationStore.record);
    record.mockClear();
    emit('connection:daemonRestarted', { connectionKey: 'me@buildhost2:22', daemonInstanceId: 'd-2' });
    interruptions.report({
      sessionManagerId: 'sm-9', sessionIds: ['q-1'], reason: 'daemon-restarted', connectionKey: 'me@buildhost3:22'
    });
    expect(record.mock.calls.length).toBeGreaterThan(1);
  });
});

describe('a host whose daemon was upgraded live', () => {
  // The successor daemon posts the note to its host's queue (HostNotices.Upgraded): the window says nothing itself.
  it('says nothing itself — the daemon posts it — and never the "Session daemon restarted" warning', () => {
    const toast = vi.mocked(notificationStore.showToast);
    toast.mockClear();
    vi.mocked(notificationStore.record).mockClear();
    emit('connection:daemonUpgraded', { connectionKey: 'me@upgradehost:22', daemonInstanceId: 'u-2' });
    expect(toast).not.toHaveBeenCalled();
    expect(notificationStore.record).not.toHaveBeenCalled();
  });

  it('marks no pane: an upgrade reports no casualty of its own', () => {
    const before = interruptions.interruptions.length;
    emit('connection:daemonUpgraded', { connectionKey: 'me@upgradehost:22', daemonInstanceId: 'u-3' });
    expect(interruptions.interruptions.length).toBe(before);
  });
});

describe('a replace the user asked for', () => {
  const settle = () => new Promise((resolve) => setTimeout(resolve, 5));

  it('says nothing about the restart, and brings back in place what the daemon says comes back', async () => {
    const toast = vi.mocked(notificationStore.showToast);
    toast.mockClear();
    const settled: string[] = [];
    interruptions.setLostSessionSettler((id) => { settled.push(id); interruptions.dismissSession(id); });
    interruptions.expectReplacement(['me@buildhost2:22']);

    emit('connection:daemonRestarted', { connectionKey: 'me@buildhost2:22', daemonInstanceId: 'd-3' });
    const restart = vi.fn(() => ({ ok: true as const }));
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1', 'p-2'], reason: 'daemon-restarted',
      connectionKey: 'me@buildhost2:22', restart, autoRestart: () => 'restart'
    });
    await settle();

    expect(toast).not.toHaveBeenCalled();
    expect(restart.mock.calls.map((c) => (c as unknown[])[0])).toEqual(['p-1', 'p-2']);
    expect(settled).toEqual(['p-1', 'p-2']);
    expect(interruptions.reasonFor('p-1')).toBeUndefined();
  });

  it('continues a conversation through the one resume path, and restarts the rest', async () => {
    interruptions.setLostSessionSettler((id) => interruptions.dismissSession(id));
    interruptions.expectReplacement(['me@buildhost2:22']);
    const restart = vi.fn(() => ({ ok: true as const }));
    const spawned: Array<{ label: string; info: unknown }> = [];
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1', 'p-2'], reason: 'daemon-restarted', connectionKey: 'me@buildhost2:22',
      restart, autoRestart: (id: string) => (id === 'p-1' ? 'conversation' : 'restart'),
      resumeCommand: (id: string) => (id === 'p-1' ? { argv: ['claude', '--resume', 'abc'], cwd: '/w' } : undefined),
      resumeTarget: () => ({ surface: 'terminal' as const, spawn: (label: string, info: unknown) => { spawned.push({ label, info }); return 'exec-new'; } })
    });
    await settle();

    expect(spawned).toEqual([{ label: expect.any(String), info: { command: 'claude', args: ['--resume', 'abc'], cwd: '/w' } }]);
    expect(restart.mock.calls.map((c) => (c as unknown[])[0])).toEqual(['p-2']);
    expect(interruptions.reasonFor('p-1')).toBeUndefined();
  });

  it('hands the block each restart made to the settler, with how it came back', async () => {
    const cameBack: unknown[][] = [];
    interruptions.setLostSessionSettler((id, as, by) => { cameBack.push([id, as, by]); interruptions.dismissSession(id); });
    interruptions.expectReplacement(['me@buildhost2:22']);
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1', 'p-2'], reason: 'daemon-restarted', connectionKey: 'me@buildhost2:22',
      restart: () => ({ ok: true as const, executionId: 'exec-new' }),
      autoRestart: (id: string) => (id === 'p-1' ? 'restart' : 'conversation'),
      resumeCommand: () => ({ argv: ['claude', '--resume', 'abc'], cwd: '/w' }),
      resumeTarget: () => ({ surface: 'terminal' as const, spawn: () => 'exec-agent' })
    });
    await settle();
    // Only a conversation goes on where it was; anything else is said to have started again.
    expect(cameBack).toEqual([['p-2', 'exec-agent', 'conversation'], ['p-1', 'exec-new', 'restart']]);
  });

  it('says a restart that was refused, once, and leaves its marker', async () => {
    const toast = vi.mocked(notificationStore.showToast);
    toast.mockClear();
    interruptions.setLostSessionSettler((id) => interruptions.dismissSession(id));
    interruptions.expectReplacement(['me@buildhost2:22']);

    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'daemon-restarted', connectionKey: 'me@buildhost2:22',
      restart: () => ({ ok: false, message: 'no directory recorded' }), autoRestart: () => 'restart'
    });
    await settle();

    expect(toast).toHaveBeenCalledTimes(1);
    expect(toast.mock.calls[0][1]).toContain('no directory recorded');
    expect(interruptions.reasonFor('p-1')).toBe('daemon-restarted');
  });

  it('is only that host: another host losing sessions is still news', async () => {
    const toast = vi.mocked(notificationStore.record);
    toast.mockClear();
    interruptions.expectReplacement(['me@buildhost2:22']);
    const restart = vi.fn(() => ({ ok: true as const }));
    interruptions.report({
      sessionManagerId: 'sm-9', sessionIds: ['q-1'], reason: 'daemon-restarted', connectionKey: 'me@buildhost3:22', restart
    });
    await settle();

    expect(toast).toHaveBeenCalledTimes(1);
    expect(restart).not.toHaveBeenCalled();
    expect(interruptions.isReplacing('me@buildhost3:22')).toBe(false);
    expect(interruptions.isReplacing('me@buildhost2:22')).toBe(true);
  });
});

describe('what the daemon says comes back by itself (its shutdown ledger)', () => {
  const settle = () => new Promise((resolve) => setTimeout(resolve, 5));

  it('restarts a casualty the daemon marked restart, with no replace expected in this window', async () => {
    interruptions.setLostSessionSettler((id) => interruptions.dismissSession(id));
    const restart = vi.fn(() => ({ ok: true as const }));
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1', 'p-2'], reason: 'daemon-restarted', connectionKey: 'me@buildhost4:22',
      restart,
      // p-1 comes back; p-2 is a command, which never runs twice by itself.
      autoRestart: (id: string) => (id === 'p-1' ? 'restart' : null)
    });
    await settle();

    expect(restart.mock.calls.map((c) => (c as unknown[])[0])).toEqual(['p-1']);
    expect(interruptions.reasonFor('p-1')).toBeUndefined();
    expect(interruptions.reasonFor('p-2')).toBe('daemon-restarted');
    // As recorded: nobody asked, so no resume rule is applied.
    expect(restart).toHaveBeenCalledWith('p-1', undefined, true);
  });

  it('restarts nothing the daemon did not say comes back, even for a replace this window asked for', async () => {
    interruptions.setLostSessionSettler((id) => interruptions.dismissSession(id));
    interruptions.expectReplacement(['me@buildhost5:22']);
    const restart = vi.fn(() => ({ ok: true as const }));
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'daemon-restarted', connectionKey: 'me@buildhost5:22',
      restart, autoRestart: () => null
    });
    // And one its reporter knows no verdict for (an older daemon, a crash with nothing recorded).
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-2'], reason: 'daemon-restarted', connectionKey: 'me@buildhost5:22', restart
    });
    await settle();
    expect(restart).not.toHaveBeenCalled();
    expect(interruptions.reasonFor('p-1')).toBe('daemon-restarted');
    expect(interruptions.reasonFor('p-2')).toBe('daemon-restarted');
  });

  it('keeps the tombstone when the automatic restart is refused, and says one was tried', async () => {
    interruptions.setLostSessionSettler((id) => interruptions.dismissSession(id));
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'daemon-restarted', connectionKey: 'me@buildhost6:22',
      restart: () => ({ ok: false, message: 'no directory recorded' }),
      autoRestart: () => 'restart'
    });
    await settle();
    expect(interruptions.reasonFor('p-1')).toBe('daemon-restarted');
    expect(interruptions.entryFor('p-1')?.detail).toContain('an automatic restart was tried: no directory recorded');
  });

  it('a conversation with no resume record runs nothing, and leaves it to its marker without an alarm', async () => {
    const toast = vi.mocked(notificationStore.showToast);
    toast.mockClear();
    const restart = vi.fn(() => ({ ok: true as const }));
    const spawn = vi.fn(() => 'exec-new');
    for (const expected of [false, true]) {
      interruptions.reset();
      if (expected) interruptions.expectReplacement(['me@buildhost7:22']);
      interruptions.report({
        sessionManagerId: 'sm-1', sessionIds: ['p-1'], reason: 'daemon-restarted', connectionKey: 'me@buildhost7:22',
        restart, autoRestart: () => 'conversation',
        resumeCommand: () => undefined, resumeTarget: () => ({ surface: 'terminal' as const, spawn })
      });
      await settle();
      expect(interruptions.reasonFor('p-1')).toBe('daemon-restarted');
      expect(interruptions.entryFor('p-1')?.restart).toBe(restart);
      expect(interruptions.entryFor('p-1')?.detail).toBeUndefined();
    }
    expect(restart).not.toHaveBeenCalled();
    expect(spawn).not.toHaveBeenCalled();
    expect(toast).not.toHaveBeenCalled();
  });

  it("a program's own resume record starts nothing by itself unless its conversation comes back", async () => {
    interruptions.setLostSessionSettler((id) => interruptions.dismissSession(id));
    interruptions.expectReplacement(['me@buildhost8:22']);
    const restart = vi.fn(() => ({ ok: true as const }));
    const spawn = vi.fn(() => 'exec-new');
    const record = {
      restart, resumeCommand: () => ({ argv: ['deploy', '--resume', 'abc'] }), resumeTarget: () => ({ surface: 'terminal' as const, spawn })
    };
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-none'], reason: 'daemon-restarted', connectionKey: 'me@buildhost8:22',
      ...record, autoRestart: () => null
    });
    await settle();
    expect(restart).not.toHaveBeenCalled();
    expect(spawn).not.toHaveBeenCalled();
    expect(interruptions.reasonFor('p-none')).toBe('daemon-restarted');

    // Asked for: its recorded command runs again, not what the program left.
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['p-asked'], reason: 'daemon-restarted', connectionKey: 'me@buildhost8:22',
      ...record, autoRestart: () => 'restart'
    });
    await settle();
    expect(restart).toHaveBeenCalledTimes(1);
    expect(restart).toHaveBeenCalledWith('p-asked', undefined, true);
    expect(spawn).not.toHaveBeenCalled();
  });
});

describe('what the pane says about a command that was cut off', () => {
  it('says plainly that it was cut off and not run again', () => {
    expect(describeLostSession('daemon-restarted', undefined, undefined, true))
      .toBe('This command was cut off when the session server restarted. It was not run again.');
    expect(describeLostSession('daemon-restarted', undefined, 'terminal-host', true))
      .toBe('This command was cut off when the background process that runs terminals stopped. It was not run again.');
    // A shell or a conversation keeps its words, and so does a session that is not lost.
    expect(describeLostSession('daemon-restarted')).toMatch(/^session lost: /);
    expect(describeLostSession('held-elsewhere', undefined, undefined, true)).toMatch(/^session held elsewhere: /);
    expect(lostSessionLine('npm run build', true)).toBe('Cut off, not run again: npm run build');
    expect(lostSessionLine('', false)).toMatch(/^session lost: .* — session$/);
  });
});

describe('after a restart of the computer', () => {
  const settle = () => new Promise((resolve) => setTimeout(resolve, 5));

  it('reopens the shell with what ran in it, never its resume command, and leaves a command to the user', async () => {
    const settled = vi.fn((id: string) => interruptions.dismissSession(id));
    interruptions.setLostSessionSettler(settled);
    const restart = vi.fn(() => ({ ok: true as const, executionId: 'e-new' }));
    const spawn = vi.fn();
    interruptions.report({
      sessionManagerId: 'sm-1', sessionIds: ['shell', 'command'], reason: 'daemon-restarted', connectionKey: 'local',
      restart, resumeCommand: () => ({ argv: ['claude', '--resume', 'x'] }),
      resumeTarget: () => ({ surface: 'terminal', spawn }),
      autoRestart: (id) => (id === 'shell' ? 'restart' : null),
      gone: (id) => ({ cause: 'machine', shell: id === 'shell', program: { name: 'npm', line: 'npm run dev' } })
    });
    await settle();

    expect(restart.mock.calls.map((c) => (c as unknown[])[0])).toEqual(['shell']);
    expect(spawn).not.toHaveBeenCalled();
    expect(settled).toHaveBeenCalledWith('shell', 'e-new', 'restart',
      { message: 'Reopened after your computer restarted. npm was running.', line: 'npm run dev' });
    expect(interruptions.reasonFor('command')).toBe('daemon-restarted');
  });

  it('claims a restart for several terminals only when it is proven', () => {
    const several = (cause: 'machine' | 'unknown') => describeInterruption({
      id: 'i', sessionManagerId: 's', sessionIds: ['a', 'b'], reason: 'daemon-restarted', what: 'terminal', at: new Date(), gone: () => ({ cause, shell: true })
    });
    expect(several('machine')).toContain('restarted. Each');
    expect(several('unknown')).toContain('restarted or you signed out');
  });
});

describe('a terminal that is still running and not reconnected yet', () => {
  it('is said to run, never to be lost or unverified', () => {
    const detail = "Still running. BeagleTerm hasn't reconnected to it yet, and keeps trying.";
    expect(describeLostSession('unverified', detail)).toBe(detail);
    const said = describeInterruption({ id: 'i', sessionManagerId: 's', sessionIds: ['p'], reason: 'unverified', what: 'terminal', detail, at: new Date() });
    expect(said).toContain('1 terminal is still running');
    expect(said).not.toMatch(/lost|could not/);
  });
});
