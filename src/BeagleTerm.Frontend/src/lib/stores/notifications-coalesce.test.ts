import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

vi.mock('$lib/stores/messages', () => ({
  send: () => {},
  on: () => () => {}
}));

const { notificationStore } = await import('./notifications.svelte');

describe('coalescing a burst of same-kind messages', () => {
  const focused: unknown[] = [];

  beforeEach(() => {
    vi.useFakeTimers();
    notificationStore.initialize();
    notificationStore.dismissAll();
    focused.length = 0;
    notificationStore.setSourceFocus({
      resolve: (n) => n.origin?.processId ? { kind: 'focus', desktopId: 'd1', processId: n.origin.processId } : { kind: 'none' },
      focus: (t) => { focused.push(t); }
    });
  });

  afterEach(() => {
    notificationStore.setSourceFocus(null);
    vi.useRealTimers();
  });

  const summarize = (ms: readonly { label: string }[]) => ({
    title: ms.length === 1 ? 'Reconnected' : `Reconnected to ${ms.length} hosts`,
    message: ms.map((m) => m.label).join(', ')
  });
  const reconnected = (id: string, extra: Record<string, unknown> = {}) =>
    notificationStore.showToast('Reconnected', `Reconnected to ${id}`, 'success', {
      demand: 'Outcome', groupKey: 'reconnect:restored', summarize, member: { id, label: id, ...extra }
    });

  it('merges a burst into ONE toast and ONE drawer entry that names every host, updated in place', () => {
    reconnected('buildhost2');
    const id = notificationStore.notifications[0].id;
    vi.advanceTimersByTime(2000);
    reconnected('buildhost3');
    vi.advanceTimersByTime(2000);
    reconnected('WSL');

    expect(notificationStore.toasts).toHaveLength(1);
    expect(notificationStore.notifications).toHaveLength(1);
    const n = notificationStore.notifications[0];
    expect(n.id).toBe(id);
    expect(n.title).toBe('Reconnected to 3 hosts');
    expect(n.message).toBe('buildhost2, buildhost3, WSL');
    expect(notificationStore.toasts[0].notification).toEqual(n);
  });

  it('starts a new entry once the window has passed', () => {
    reconnected('buildhost2');
    vi.advanceTimersByTime(3000);
    reconnected('buildhost3');
    expect(notificationStore.notifications).toHaveLength(2);
  });

  it('does not merge distinct kinds', () => {
    reconnected('buildhost2');
    notificationStore.showToast('Session lost', 'x', 'warning', {
      demand: 'Decide', groupKey: 'reconnect:lost', member: { id: 'buildhost2', label: 'buildhost2', failed: true }
    });
    expect(notificationStore.notifications).toHaveLength(2);
    expect(notificationStore.toasts).toHaveLength(2);
  });

  it('keeps a failure: the merged entry takes the worst severity and demand, and lists it', () => {
    reconnected('buildhost2');
    notificationStore.showToast('Reconnected', 'failed', 'warning', {
      demand: 'Decide', groupKey: 'reconnect:restored', summarize,
      member: { id: 'buildhost3', label: 'buildhost3', failed: true, detail: 'no route', origin: { processId: 'p3' } }
    });
    reconnected('WSL');

    const n = notificationStore.notifications[0];
    expect(n.severity).toBe('warning');
    expect(n.demand).toBe('Decide');
    expect(n.members?.find((m) => m.id === 'buildhost3')).toMatchObject({ failed: true, detail: 'no route' });
    // Several places to go: the entry has none of its own, each member has its own.
    expect(n.origin).toBeUndefined();
    // A decision is never faded out from under the user.
    vi.advanceTimersByTime(10 * 60_000);
    expect(notificationStore.toasts).toHaveLength(1);
    // And the failed host is individually actionable.
    expect(notificationStore.focusMember(n.id, 'buildhost3')).toBe(true);
    expect(focused).toHaveLength(1);
    expect(notificationStore.focusMember(n.id, 'buildhost2')).toBe(false);
  });

  it('merges the same host in place, summing its count', () => {
    reconnected('buildhost2', { count: 2 });
    reconnected('buildhost2', { count: 3 });
    const n = notificationStore.notifications[0];
    expect(n.members).toHaveLength(1);
    expect(n.groupCount).toBe(5);
  });

  it('shows the merged entry again when a member arrives after its toast was closed', () => {
    reconnected('buildhost2');
    notificationStore.dismissToast(notificationStore.toasts[0].id);
    reconnected('buildhost3');
    expect(notificationStore.toasts).toHaveLength(1);
    expect(notificationStore.toasts[0].notification.members).toHaveLength(2);
    expect(notificationStore.notifications).toHaveLength(1);
  });

  it('starts over once the entry was dismissed from the drawer', () => {
    reconnected('buildhost2');
    notificationStore.dismiss(notificationStore.notifications[0].id);
    reconnected('buildhost3');
    expect(notificationStore.notifications).toHaveLength(1);
    expect(notificationStore.notifications[0].members).toHaveLength(1);
  });
});
