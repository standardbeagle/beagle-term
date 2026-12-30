import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

// Stores that change $state from a WebSocket handler must flush it (flush-sync rule): the handler
// runs outside every Svelte event, and the notification toast and the transfer bar waited for the
// next unrelated event to paint. Each check records what the store held AT the flush, so a flush
// that ran before the change (or no flush at all) fails.
const { listeners, flushes } = vi.hoisted(() => ({
  listeners: new Map<string, Set<(payload: unknown) => void>>(),
  flushes: [] as (() => void)[]
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => { fn?.(); flushes.forEach((f) => f()); } };
});

vi.mock('$lib/stores/messages', () => ({
  send: () => {},
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!listeners.has(type)) listeners.set(type, new Set());
    listeners.get(type)!.add(handler);
    return () => { listeners.get(type)?.delete(handler); };
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

const { notificationStore } = await import('./notifications.svelte');
const { transferStore } = await import('./transfer.svelte');

function emit(type: string, payload: unknown) {
  for (const handler of [...(listeners.get(type) ?? [])]) handler(payload);
}

describe('WebSocket handlers paint what they change', () => {
  beforeEach(() => {
    flushes.length = 0;
  });
  // A toast's auto-dismiss timer must not fire in the next file the reused worker runs.
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { notificationStore.dismissAll(); vi.useRealTimers(); });

  it('a new notification is flushed with its toast in place', () => {
    notificationStore.initialize();
    const seen: number[] = [];
    flushes.push(() => seen.push(notificationStore.toasts.length));
    const before = notificationStore.toasts.length;

    emit('notification:new', {
      id: 'ws-paint-1', sourceId: 's', source: 'BackgroundProcess', severity: 'info', title: 't',
      message: 'm', timestamp: new Date().toISOString(), demand: 'Outcome'
    });

    expect(seen.length).toBeGreaterThan(0);
    expect(seen[seen.length - 1]).toBe(before + 1);
  });

  it('every transfer event is flushed with the entry it changed', () => {
    transferStore.destroy();
    transferStore.transfers = new Map();
    transferStore.initialize();
    const seen: (string | undefined)[] = [];
    flushes.push(() => seen.push(transferStore.transfers.get('t1')?.status));

    emit('transfer:started', { transferId: 't1', fileName: 'a', operation: 'upload', totalBytes: 10 });
    emit('transfer:progress', { transferId: 't1', bytesTransferred: 5, totalBytes: 10 });
    emit('transfer:complete', { transferId: 't1', bytesTransferred: 10 });
    emit('transfer:error', { transferId: 't2', error: 'refused' });

    expect(seen).toEqual(['active', 'active', 'complete', 'complete']);
    expect(transferStore.transfers.get('t2')?.status).toBe('error');
  });
});
