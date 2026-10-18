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
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {}),
  getConnectionStatus: vi.fn(() => 'connected')
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

import { desktopStore } from './desktop.svelte';
import { notificationStore } from './notifications.svelte';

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
    expect(sent('desktop:close')).toEqual([expect.objectContaining({ id: 'd-two' })]);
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

  /**
   * The Detached entry must survive until the reply. Removing it optimistically put the desktop
   * in NEITHER list for the round trip, which the OverlayManager reads as "shut down" — it closed
   * the desktop's editor, viewer and backgrounded chats in the gap, so a reattached desktop came
   * back without its overlay state.
   */
  describe('reattaching', () => {
    function detachedOld() {
      restore([
        attachedDesktop(),
        attachedDesktop({ id: 'd-old', name: 'Old', isActive: false, detachedAt: new Date().toISOString() })
      ]);
      mockSend.mockClear();
    }

    it('keeps the entry, marked pending, until the reply renders the tab', async () => {
      detachedOld();

      desktopStore.reattachDesktop('d-old');

      const [req] = sent('desktop:reattach');
      expect(req).toMatchObject({ id: 'd-old' });
      expect(typeof req.correlationId).toBe('string');
      expect(desktopStore.detachedDesktops).toEqual([
        expect.objectContaining({ id: 'd-old', reattaching: true })
      ]);

      emit('desktop:reattached', {
        id: 'd-old', correlationId: req.correlationId,
        desktops: [attachedDesktop({ id: 'd-old', name: 'Old', isActive: true, foregroundProcessId: null, processes: [] })]
      });
      // The reply settles the request's promise, and the render happens in its continuation.
      await Promise.resolve();
      await Promise.resolve();

      expect(desktopStore.detachedDesktops).toHaveLength(0);
      expect(desktopStore.desktops.map((d) => d.id)).toContain('d-old');
    });

    it('does not send a second request while one is in flight', () => {
      detachedOld();
      desktopStore.reattachDesktop('d-old');
      desktopStore.reattachDesktop('d-old');
      expect(sent('desktop:reattach')).toHaveLength(1);
    });

    it('on a backend error, keeps the entry, clears pending and shows the failure', async () => {
      detachedOld();
      desktopStore.reattachDesktop('d-old');
      const [req] = sent('desktop:reattach');

      emit('desktop:reattach:error', { correlationId: req.correlationId, error: 'Desktop is not detached' });
      await Promise.resolve();
      await Promise.resolve();

      expect(desktopStore.detachedDesktops).toEqual([
        expect.objectContaining({ id: 'd-old', reattaching: false })
      ]);
      expect(desktopStore.desktops.map((d) => d.id)).not.toContain('d-old');
      const toast = notificationStore.notifications.find((n) => n.title === 'Could not reattach desktop');
      expect(toast).toBeDefined();
      expect(toast!.message).toContain('Desktop is not detached');
    });

    it('a reply the backend still reports detached leaves the entry, no longer pending', async () => {
      detachedOld();
      desktopStore.reattachDesktop('d-old');
      const [req] = sent('desktop:reattach');

      emit('desktop:reattached', {
        id: 'd-old', correlationId: req.correlationId,
        desktops: [attachedDesktop({ id: 'd-old', name: 'Old', isActive: false, detachedAt: new Date().toISOString() })]
      });
      await Promise.resolve();
      await Promise.resolve();

      expect(desktopStore.desktops.map((d) => d.id)).not.toContain('d-old');
      expect(desktopStore.detachedDesktops).toEqual([
        expect.objectContaining({ id: 'd-old', reattaching: false })
      ]);
    });

    it('an error carrying someone else\'s correlation id is not ours', async () => {
      detachedOld();
      desktopStore.reattachDesktop('d-old');

      emit('desktop:reattach:error', { correlationId: 'not-ours', error: 'Unknown desktop' });
      await Promise.resolve();

      expect(desktopStore.detachedDesktops).toEqual([
        expect.objectContaining({ id: 'd-old', reattaching: true })
      ]);
    });

    /**
     * A silence timeout is not a failure REPORT, so nothing is deleted — but the user is still
     * waiting on it. It used to put the flag down and say nothing at all: the entry reverted
     * after the deadline with no toast and no log line, and clicking again just repeated it.
     */
    it('says so when the reattach is never confirmed, and keeps the entry', async () => {
      vi.useFakeTimers();
      detachedOld();
      desktopStore.reattachDesktop('d-old');

      await vi.advanceTimersByTimeAsync(60_000);

      expect(desktopStore.detachedDesktops).toEqual([
        expect.objectContaining({ id: 'd-old', reattaching: false })
      ]);
      const toast = notificationStore.notifications.find(
        (n) => n.title === 'Could not confirm the reattach');
      expect(toast).toBeDefined();
      expect(toast!.message).toContain('may still be detached');
      vi.useRealTimers();
    });

    it('ignores a reattach for something that is not detached', () => {
      restore([attachedDesktop()]);
      desktopStore.reattachDesktop('d-live');
      expect(sent('desktop:reattach')).toHaveLength(0);
    });
  });
});

/**
 * Shutdown is the deliberate, irreversible counterpart. It must actually END the work — a
 * "shutdown" that only forgets the desktop would strand exactly what detaching already strands.
 */
describe('shutting a desktop down ends its work', () => {
  it('forwards a raw PTY binding kept by a same-page detach', async () => {
    restore([attachedDesktop()]);
    const process = desktopStore.desktops[0].processes[0];
    process.type = 'pty';
    process.sessionId = 'raw-session';
    process.sessionManagerId = undefined;
    desktopStore.closeDesktop('d-live');
    const shutdown = desktopStore.shutdownDesktop('d-live');
    expect(sent('desktop:shutdown')[0]).toMatchObject({
      id: 'd-live', bindings: [{ id: 'proc-1', sessionId: 'raw-session' }]
    });
    emit('desktop:shutdown:result', sent('desktop:shutdown')[0]);
    await shutdown;
    expect(desktopStore.detachedDesktops).toHaveLength(0);
  });

  it('keeps the desktop until the backend confirms shutdown', async () => {
    restore([attachedDesktop()]);
    // Give the restored process a live session, the way a connect would.
    emit('sm:connected', {
      correlationId: 'x', sessionManagerId: 'sm-1', cwd: '/', env: {}, shell: '/bin/sh'
    });
    mockSend.mockClear();

    const shutdown = desktopStore.shutdownDesktop('d-live');

    // The layout is told last: stop the work before forgetting what it was.
    expect(sent('desktop:shutdown')).toEqual([expect.objectContaining({ id: 'd-live' })]);
    expect(desktopStore.desktops.some(d => d.id === 'd-live')).toBe(true);
    emit('desktop:shutdown:result', sent('desktop:shutdown')[0]);
    await shutdown;
    expect(desktopStore.desktops.some(d => d.id === 'd-live')).toBe(false);
  });

  it('retains the desktop on stop failure without issuing unacknowledged client stops', async () => {
    restore([attachedDesktop()]);
    // Simulate the process having acquired a session + manager.
    const desktop = desktopStore.desktops.find((d) => d.id === 'd-live')!;
    desktop.processes[0].sessionId = 'sess-1';
    desktop.processes[0].sessionManagerId = 'sm-1';
    mockSend.mockClear();

    const shutdown = desktopStore.shutdownDesktop('d-live');

    expect(sent('closeSession')).toHaveLength(0);
    expect(sent('sm:disconnect')).toHaveLength(0);
    emit('desktop:shutdown:error', { ...sent('desktop:shutdown')[0], error: 'Host unavailable' });
    await shutdown;
    expect(desktopStore.desktops.some(d => d.id === 'd-live')).toBe(true);
  });

  it('forwards a forced shutdown so an unverifiable desktop can still be forgotten', async () => {
    restore([attachedDesktop()]);
    mockSend.mockClear();

    const shutdown = desktopStore.shutdownDesktop('d-live', true);

    expect(sent('desktop:shutdown')).toEqual([
      expect.objectContaining({ id: 'd-live', force: true })
    ]);
    emit('desktop:shutdown:result', sent('desktop:shutdown')[0]);
    await shutdown;
    expect(desktopStore.desktops.some(d => d.id === 'd-live')).toBe(false);
  });

  it('can shut down a detached desktop after reload, but ignores another request reply', async () => {
    restore([
      attachedDesktop(),
      attachedDesktop({ id: 'd-old', name: 'Old', isActive: false, detachedAt: new Date().toISOString() })
    ]);
    mockSend.mockClear();

    const shutdown = desktopStore.shutdownDesktop('d-old');

    expect(sent('desktop:shutdown')).toEqual([expect.objectContaining({ id: 'd-old' })]);
    emit('desktop:shutdown:result', { id: 'd-old', correlationId: 'another-window' });
    await Promise.resolve();
    expect(desktopStore.detachedDesktops).toHaveLength(1);
    emit('desktop:shutdown:result', sent('desktop:shutdown')[0]);
    await shutdown;
    expect(desktopStore.detachedDesktops).toHaveLength(0);
    // Backend resolves the persisted owners; the frontend has no live ids after reload.
    expect(sent('sm:disconnect')).toHaveLength(0);
  });
});
