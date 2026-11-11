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
    source: 'WatchRule',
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
    notificationStore.setBlockedRouter(null);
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

  it('routes blocked work to the attention path instead of toasting', () => {
    const routed: string[] = [];
    notificationStore.setBlockedRouter((n) => { routed.push(n.title); return true; });

    arrive({ demand: 'Blocked', severity: 'inputRequired', title: 'Input Required' });

    expect(notificationStore.toasts).toHaveLength(0);
    expect(routed).toEqual(['Input Required']);
  });

  it('falls back to a persistent toast when blocked work has nowhere to go', () => {
    // The router cannot resolve a desktop for the source (or none is registered). Silence
    // would be worse than the fading toast this feature replaced, so it toasts — and stays.
    notificationStore.setBlockedRouter(() => false);

    arrive({ demand: 'Blocked', severity: 'inputRequired' });
    expect(notificationStore.toasts).toHaveLength(1);

    vi.advanceTimersByTime(10 * 60_000);

    expect(notificationStore.toasts).toHaveLength(1);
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
