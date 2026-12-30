import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const sent: Array<{ type: string; payload: unknown }> = [];
const handlers = new Map<string, (p: unknown) => void>();

vi.mock('$lib/stores/messages', () => ({
  send: (type: string, payload: unknown) => { sent.push({ type, payload }); },
  on: (type: string, fn: (p: unknown) => void) => { handlers.set(type, fn); return () => handlers.delete(type); }
}));

const { notificationStore } = await import('./notifications.svelte');

type Demand = 'Ambient' | 'Outcome' | 'Decide' | 'Blocked';

let seq = 0;
function arrive(over: { demand?: Demand; groupKey?: string; severity?: string; title?: string } = {}) {
  handlers.get('notification:new')?.({
    id: `n${seq++}`,
    sourceId: 'src',
    source: 'BackgroundProcess',
    severity: over.severity ?? 'info',
    title: over.title ?? 'thing happened',
    message: 'body',
    timestamp: new Date().toISOString(),
    demand: over.demand ?? 'Outcome',
    groupKey: over.groupKey
  });
}

describe('notification toasts', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    notificationStore.initialize();
    notificationStore.dismissAll();
    sent.length = 0;
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it('collapses a burst sharing a group key into one toast with a count', () => {
    // The reported case: fifteen port forwards arriving at once.
    for (let i = 0; i < 15; i++) arrive({ groupKey: 'port-forward:basebox' });

    expect(notificationStore.toasts).toHaveLength(1);
    expect(notificationStore.toasts[0].notification.groupCount).toBe(15);
  });

  it('keeps separate groups separate', () => {
    arrive({ groupKey: 'port-forward:host-a' });
    arrive({ groupKey: 'port-forward:host-b' });

    expect(notificationStore.toasts).toHaveLength(2);
  });

  it('starts a new group once the window has passed', () => {
    // Two things the user did minutes apart are two events, not one with a count of 2.
    arrive({ groupKey: 'reconnect:startup' });
    vi.advanceTimersByTime(60_000);
    arrive({ groupKey: 'reconnect:startup' });

    expect(notificationStore.toasts.some((t) => (t.notification.groupCount ?? 1) > 1)).toBe(false);
  });

  it('never toasts ambient state', () => {
    // Listeners appearing are state; they belong in the drawer that already shows them.
    for (let i = 0; i < 5; i++) arrive({ demand: 'Ambient' });

    expect(notificationStore.toasts).toHaveLength(0);
    // Still recorded — the list stays complete, only the interruption is rationed.
    expect(notificationStore.notifications.length).toBeGreaterThanOrEqual(5);
  });

  it('never lights a tab from a Blocked notification: it stays a toast that does not fade', () => {
    // Whether a terminal waits on the user is the daemon's verdict (process.activity), which also
    // says when it is over. A notification says it once — lighting a tab from it is how output
    // that merely contained "y/n" turned a working desktop orange. Silence would be worse than a
    // toast, so it toasts, and stays.
    sent.length = 0;
    arrive({ demand: 'Blocked', severity: 'inputRequired' });
    expect(notificationStore.toasts).toHaveLength(1);

    vi.advanceTimersByTime(10 * 60_000);

    expect(notificationStore.toasts).toHaveLength(1);
    expect(sent.filter((m) => m.type === 'attention:request')).toHaveLength(0);
  });

  it('counts overflow instead of silently evicting unshown toasts', () => {
    // Prepend-and-slice dropped toasts 4..n before their timer ever ran, so a burst showed a
    // flicker and left the last three. Ungrouped arrivals must be accounted for, not lost.
    for (let i = 0; i < 7; i++) arrive({ title: `distinct ${i}` });

    expect(notificationStore.toasts).toHaveLength(3);
    expect(notificationStore.overflowCount).toBe(4);
  });

  it('does not auto-dismiss a decision', () => {
    // A decision that vanishes on a timer is one the user never made.
    arrive({ demand: 'Decide', severity: 'error', title: 'Connection failed' });
    expect(notificationStore.toasts).toHaveLength(1);

    vi.advanceTimersByTime(10 * 60_000);

    expect(notificationStore.toasts).toHaveLength(1);
    expect(notificationStore.toasts[0].notification.title).toBe('Connection failed');
  });

  it('closes a grouped decision by either id', () => {
    // A restore that lost sessions on several hosts: one "Sessions interrupted" toast with a
    // count. Decide never fades, so the close button is the only way out.
    arrive({ demand: 'Decide', groupKey: 'sessions:interrupted' });
    arrive({ demand: 'Decide', groupKey: 'sessions:interrupted' });
    arrive({ demand: 'Decide', groupKey: 'sessions:interrupted' });
    expect(notificationStore.toasts).toHaveLength(1);
    const [toast] = notificationStore.toasts;
    expect(toast.notification.id).not.toBe(toast.id);

    notificationStore.dismissToast(toast.notification.id);
    expect(notificationStore.toasts).toHaveLength(0);

    arrive({ demand: 'Decide', groupKey: 'sessions:interrupted' });
    arrive({ demand: 'Decide', groupKey: 'sessions:interrupted' });
    notificationStore.dismissToast(notificationStore.toasts[0].id);
    expect(notificationStore.toasts).toHaveLength(0);
  });

  it('still auto-dismisses an outcome', () => {
    arrive({ demand: 'Outcome', title: 'Reconnected' });
    expect(notificationStore.toasts).toHaveLength(1);

    vi.advanceTimersByTime(30_000);

    expect(notificationStore.toasts).toHaveLength(0);
  });
});

describe('going to a notification\'s source', () => {
  type Target = import('./notification-target').NotificationTarget;
  const focused: Target[] = [];
  /** origin.processId or sourceId → where it is. Anything else resolves to nothing. */
  const where = new Map<string, Target>();

  beforeEach(() => {
    vi.useFakeTimers();
    notificationStore.initialize();
    notificationStore.dismissAll();
    focused.length = 0;
    where.clear();
    notificationStore.setSourceFocus({
      resolve: (n) => where.get(n.origin?.processId ?? n.sourceId) ?? { kind: 'none' },
      focus: (t) => { focused.push(t); }
    });
  });

  afterEach(() => {
    notificationStore.setSourceFocus(null);
    vi.useRealTimers();
  });

  it('carries the origin a frontend raiser passes, into both the toast and the drawer', () => {
    notificationStore.showToast('Connection failed', 'host down', 'error', { origin: { desktopId: 'd1', processId: 'p1' } });
    expect(notificationStore.toasts[0].notification.origin).toEqual({ desktopId: 'd1', processId: 'p1' });
    expect(notificationStore.notifications[0].origin).toEqual({ desktopId: 'd1', processId: 'p1' });

    const r = notificationStore.record('Waiting', 'agent', { origin: { daemonProcessId: 'dp' } });
    expect(r.origin).toEqual({ daemonProcessId: 'dp' });
  });

  it('focuses, closes the toast and marks the entry read', () => {
    where.set('p1', { kind: 'focus', desktopId: 'd1', processId: 'p1' });
    notificationStore.showToast('Connection failed', 'host down', 'error', { demand: 'Decide', origin: { processId: 'p1' } });
    const n = notificationStore.notifications[0];
    expect(notificationStore.targetOf(n).kind).toBe('focus');

    expect(notificationStore.focusSource(n.id)).toBe(true);

    expect(focused).toEqual([{ kind: 'focus', desktopId: 'd1', processId: 'p1' }]);
    expect(notificationStore.toasts).toHaveLength(0);
    expect(notificationStore.notifications[0].read).toBe(true);
  });

  it('marks a drawer entry read when its toast has already gone', () => {
    where.set('p1', { kind: 'focus', desktopId: 'd1', processId: 'p1' });
    notificationStore.showToast('Reconnected', 'ok', 'success', { origin: { processId: 'p1' } });
    vi.advanceTimersByTime(30_000);
    expect(notificationStore.toasts).toHaveLength(0);

    expect(notificationStore.focusSource(notificationStore.notifications[0].id)).toBe(true);
    expect(notificationStore.notifications[0].read).toBe(true);
  });

  it('focuses a grouped toast by its toast id, going where the latest member points', () => {
    where.set('p1', { kind: 'focus', desktopId: 'd1', processId: 'p1' });
    where.set('p2', { kind: 'focus', desktopId: 'd2', processId: 'p2' });
    notificationStore.showToast('Sessions interrupted', 'a', 'warning', { demand: 'Decide', groupKey: 'g', origin: { processId: 'p1' } });
    notificationStore.showToast('Sessions interrupted', 'b', 'warning', { demand: 'Decide', groupKey: 'g', origin: { processId: 'p2' } });
    const [toast] = notificationStore.toasts;
    expect(toast.id).not.toBe(toast.notification.id);

    expect(notificationStore.focusSource(toast.id)).toBe(true);
    expect(focused[0]).toMatchObject({ desktopId: 'd2' });
    expect(notificationStore.toasts).toHaveLength(0);
  });

  it('does nothing — toast kept, entry unread — when the source cannot be reached', () => {
    where.set('p-away', { kind: 'detached', desktopId: 'away', desktopName: 'Away' });
    notificationStore.showToast('Interrupted', 'x', 'warning', { demand: 'Decide', origin: { processId: 'p-away' } });
    notificationStore.showToast('Settings saved', 'y', 'info');

    for (const n of notificationStore.notifications) {
      expect(notificationStore.focusSource(n.id)).toBe(false);
    }
    expect(focused).toHaveLength(0);
    expect(notificationStore.toasts).toHaveLength(2);
    expect(notificationStore.notifications.every((n) => !n.read)).toBe(true);
    expect(notificationStore.targetOf(notificationStore.notifications[0]).kind).toBe('none');
    expect(notificationStore.targetOf(notificationStore.notifications[1]).kind).toBe('detached');
  });

  it('resolves a backend notification by its sourceId', () => {
    where.set('pty-7', { kind: 'focus', desktopId: 'd1', processId: 'tile' });
    handlers.get('notification:new')?.({
      id: 'b1', sourceId: 'pty-7', source: 'ptySession', severity: 'warning',
      title: 'PTY Session Failed', message: 'exit 1', timestamp: '', demand: 'Outcome'
    });
    expect(notificationStore.focusSource('b1')).toBe(true);
    expect(focused[0]).toMatchObject({ processId: 'tile' });
  });

  it('offers nothing before a resolver is registered', () => {
    notificationStore.setSourceFocus(null);
    notificationStore.showToast('x', 'y', 'info', { origin: { processId: 'p1' } });
    expect(notificationStore.targetOf(notificationStore.notifications[0])).toEqual({ kind: 'none' });
    expect(notificationStore.focusSource(notificationStore.notifications[0].id)).toBe(false);
  });
});

describe('one fact, one entry (dedupeKey)', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    notificationStore.initialize();
    notificationStore.dismissAll();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it('replaces the entry raised under the same key, counting the repeat, however far apart', () => {
    // The reported case: five "Session server left running" rows for one condition.
    const first = notificationStore.record('Session server left running', 'host-a kept its server', {
      dedupeKey: 'server-replace-expired:host-a', scope: 'host'
    });
    notificationStore.markAllRead();
    for (let i = 0; i < 4; i++) {
      vi.advanceTimersByTime(60_000);
      notificationStore.record('Session server left running', `again ${i}`, { dedupeKey: 'server-replace-expired:host-a' });
    }

    const rows = notificationStore.notifications.filter((n) => n.dedupeKey === 'server-replace-expired:host-a');
    expect(rows).toHaveLength(1);
    expect(rows[0].id).toBe(first.id);
    expect(rows[0].repeatCount).toBe(5);
    expect(rows[0].message).toBe('again 3');
    expect(rows[0].read).toBe(false);
    expect(first.scope).toBe('host');
  });

  it('keeps different keys apart and moves the repeated one to the top', () => {
    notificationStore.record('A', 'a', { dedupeKey: 'k:a' });
    notificationStore.record('B', 'b', { dedupeKey: 'k:b' });
    notificationStore.record('A', 'a2', { dedupeKey: 'k:a' });

    expect(notificationStore.notifications.map((n) => n.title)).toEqual(['A', 'B']);
  });

  it('updates the toast already showing the fact instead of adding one, even past the group window', () => {
    notificationStore.showToast('Left running', 'one', 'warning', { demand: 'Decide', dedupeKey: 'k' });
    vi.advanceTimersByTime(60_000);
    notificationStore.showToast('Left running', 'two', 'warning', { demand: 'Decide', dedupeKey: 'k' });

    expect(notificationStore.toasts).toHaveLength(1);
    expect(notificationStore.toasts[0].notification.message).toBe('two');
  });

  it('starts a fresh entry once the earlier one was dismissed', () => {
    const first = notificationStore.record('A', 'a', { dedupeKey: 'k' });
    notificationStore.dismiss(first.id);
    const again = notificationStore.record('A', 'a', { dedupeKey: 'k' });

    expect(again.id).not.toBe(first.id);
    expect(again.repeatCount).toBeUndefined();
    expect(notificationStore.notifications).toHaveLength(1);
  });

  it('dedupes a backend notification that carries a key', () => {
    for (let i = 0; i < 3; i++) {
      handlers.get('notification:new')?.({
        id: `b${i}`, sourceId: 'src', source: 'BackgroundProcess', severity: 'info', title: 'Server ready',
        message: `:${3000 + i}`, timestamp: new Date().toISOString(), demand: 'Outcome', dedupeKey: 'ready:web'
      });
    }

    expect(notificationStore.notifications).toHaveLength(1);
    expect(notificationStore.notifications[0].id).toBe('b0');
    expect(notificationStore.notifications[0].repeatCount).toBe(3);
    expect(notificationStore.toasts).toHaveLength(1);
  });
});
