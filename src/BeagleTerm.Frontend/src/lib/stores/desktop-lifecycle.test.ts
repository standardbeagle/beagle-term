import { describe, it, expect, vi, beforeEach } from 'vitest';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  onConnectionChange: vi.fn(() => () => {}),
  getConnectionStatus: vi.fn(() => 'connected')
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

import { desktopStore } from './desktop.svelte';

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

function sent(type: string): Record<string, unknown>[] {
  return mockSend.mock.calls.filter(([t]) => t === type).map(([, p]) => p as Record<string, unknown>);
}

/** A restore payload with one attached desktop and any number of detached ones. */
function restore(desktops: Array<Record<string, unknown>>) {
  emit('desktop:restored', { desktops });
}

function attachedDesktop(over: Record<string, unknown> = {}) {
  return {
    id: 'd-live',
    name: 'Live',
    sortOrder: 0,
    isActive: true,
    foregroundProcessId: 'proc-1',
    processes: [{
      id: 'proc-1', name: 'PowerShell', type: 'powershell',
      state: 'running', isForeground: true, sourceKind: 'local'
    }],
    attachments: [],
    ...over
  };
}

beforeEach(() => {
  handlers.clear();
  mockSend.mockClear();
  desktopStore.cleanup();
  desktopStore.initialize();
  mockSend.mockClear();
});

/**
 * Closing a tab used to DELETE the desktop, which left its sessions running in the daemon with
 * nothing pointing at them — work you could neither see nor stop. Closing now detaches.
 */
describe('closing a desktop detaches it', () => {
  it('moves it to the reconnect list instead of ending it', () => {
    restore([
      attachedDesktop(),
      attachedDesktop({ id: 'd-two', name: 'Two', isActive: false, foregroundProcessId: null })
    ]);

    desktopStore.closeDesktop('d-two');

    expect(desktopStore.desktops.map((d) => d.id)).not.toContain('d-two');
    const detached = desktopStore.detachedDesktops;
    expect(detached).toHaveLength(1);
    expect(detached[0]).toMatchObject({ id: 'd-two', name: 'Two' });

    // Detach, not shutdown: nothing was told to stop.
    expect(sent('desktop:close')).toEqual([{ id: 'd-two' }]);
    expect(sent('desktop:shutdown')).toHaveLength(0);
    expect(sent('sm:disconnect')).toHaveLength(0);
    expect(sent('closeSession')).toHaveLength(0);
  });

  it('renders detached desktops from the layout as the reconnect list, not as tabs', () => {
    restore([
      attachedDesktop(),
      attachedDesktop({
        id: 'd-old',
        name: 'Yesterday',
        isActive: false,
        detachedAt: new Date(Date.now() - 3 * 3600_000).toISOString(),
        foregroundProcessId: null
      })
    ]);

    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d-live']);
    expect(desktopStore.detachedDesktops).toEqual([
      expect.objectContaining({ id: 'd-old', name: 'Yesterday', processCount: 1 })
    ]);
  });

  it('reattaches one back out of the list', () => {
    restore([
      attachedDesktop(),
      attachedDesktop({ id: 'd-old', name: 'Old', isActive: false, detachedAt: new Date().toISOString() })
    ]);

    desktopStore.reattachDesktop('d-old');

    expect(sent('desktop:reattach')).toEqual([{ id: 'd-old' }]);
    // Removed optimistically; the layout broadcast supplies it back as a tab.
    expect(desktopStore.detachedDesktops).toHaveLength(0);
  });

  it('ignores a reattach for something that is not detached', () => {
    restore([attachedDesktop()]);
    desktopStore.reattachDesktop('d-live');
    expect(sent('desktop:reattach')).toHaveLength(0);
  });
});

/**
 * Shutdown is the deliberate, irreversible counterpart. It must actually END the work — a
 * "shutdown" that only forgets the desktop would strand exactly what detaching already strands.
 */
describe('shutting a desktop down ends its work', () => {
  it('stops every session on it, then forgets the desktop', () => {
    restore([attachedDesktop()]);
    // Give the restored process a live session, the way a connect would.
    emit('sm:connected', {
      correlationId: 'x', sessionManagerId: 'sm-1', cwd: '/', env: {}, shell: '/bin/sh'
    });
    mockSend.mockClear();

    desktopStore.shutdownDesktop('d-live');

    // The layout is told last: stop the work before forgetting what it was.
    expect(sent('desktop:shutdown')).toEqual([{ id: 'd-live' }]);
    const order = mockSend.mock.calls.map(([t]) => t as string);
    expect(order.indexOf('desktop:shutdown')).toBe(order.length - 1);
  });

  it('disconnects the session manager, because closing the session alone leaves it running', () => {
    restore([attachedDesktop()]);
    // Simulate the process having acquired a session + manager.
    const desktop = desktopStore.desktops.find((d) => d.id === 'd-live')!;
    desktop.processes[0].sessionId = 'sess-1';
    desktop.processes[0].sessionManagerId = 'sm-1';
    mockSend.mockClear();

    desktopStore.shutdownDesktop('d-live');

    expect(sent('closeSession')).toEqual([{ sessionId: 'sess-1' }]);
    expect(sent('sm:disconnect')).toEqual([{ sessionManagerId: 'sm-1' }]);
  });

  it('can shut down a desktop that is only in the reconnect list', () => {
    restore([
      attachedDesktop(),
      attachedDesktop({ id: 'd-old', name: 'Old', isActive: false, detachedAt: new Date().toISOString() })
    ]);
    mockSend.mockClear();

    desktopStore.shutdownDesktop('d-old');

    expect(sent('desktop:shutdown')).toEqual([{ id: 'd-old' }]);
    expect(desktopStore.detachedDesktops).toHaveLength(0);
    // Its processes are not loaded in this window, so there is nothing local to stop.
    expect(sent('sm:disconnect')).toHaveLength(0);
  });
});
