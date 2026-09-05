import { describe, it, expect, vi, beforeEach } from 'vitest';

/**
 * Detaching a desktop must not end its agent chats.
 *
 * The overlay effect used to treat any id missing from `desktops` as a deleted desktop and
 * `close()` every chat on it. A detached desktop leaves `desktops` too — that is what detaching
 * is — so closing a tab silently killed the /acp, /claude and /copilot sessions running on it,
 * while the PTY sessions beside them survived by design. Only a desktop absent from BOTH the
 * attached tabs and the reconnect list has actually been forgotten.
 */

const handlers = new Map<string, Set<(payload: unknown) => void>>();
const mockSend = vi.fn();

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

/**
 * Stands in for the one thing the real `flushSync` does that a bare call does not: it flushes
 * the effects already queued BEFORE running its callback (see svelte's
 * `internal/client/reactivity/batch.js` — `if (current_batch !== null) flush_effects()`).
 *
 * So every `flushSync` boundary is a point at which the OverlayManager's `$effect` can observe
 * the store mid-update. `flushProbe.fn` is that observer: a test sets it to record what the
 * effect would have seen, which is how the reattach gap below is caught at all — after the
 * dust settles both lists are correct, and only the intermediate state is wrong.
 */
const flushProbe: { fn: (() => void) | null } = { fn: null };

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return {
    ...actual,
    flushSync: (fn?: () => void) => { flushProbe.fn?.(); return fn?.(); }
  };
});

vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    // Scoped connect-progress text (see session-manager.svelte.ts): the desktop facade reads it
    // per session rather than as one global string, so the mock must answer per session too.
    connectingMessageFor: () => null,
    get sessionManagers() { return new Map(); },
    getSessionManager: vi.fn(),
    createSessionManager: vi.fn(() => Promise.resolve({ sessionManagerId: 'sm-local' })),
    adoptSessionManager: vi.fn(),
    reconnect: vi.fn(),
  }
}));

vi.mock('$lib/stores/process.svelte', () => ({
  processStore: {
    adoptProcess: vi.fn(),
    foregroundProcess: vi.fn(),
    onOutput: vi.fn(() => () => {}),
  }
}));

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

import { overlaysToClose } from './overlay-manager.svelte';
import { desktopStore } from './desktop.svelte';

function restoreTwoDesktops() {
  emit('desktop:restored', {
    desktops: [
      { id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, processes: [], attachments: [] },
      { id: 'd2', name: 'Desktop 2', sortOrder: 1, isActive: false, processes: [], attachments: [] }
    ]
  });
}

describe('overlaysToClose', () => {
  it('closes only overlays whose desktop is in neither the attached nor the detached list', () => {
    const gone = overlaysToClose(
      ['d1', 'd2', 'd3'],
      [{ id: 'd1' }],
      [{ id: 'd2' }]
    );
    expect(gone).toEqual(['d3']);
  });

  it('closes nothing while every overlay still has a desktop somewhere', () => {
    expect(overlaysToClose(['d1'], [], [{ id: 'd1' }])).toEqual([]);
    expect(overlaysToClose(['d1'], [{ id: 'd1' }], [])).toEqual([]);
  });
});

describe('overlay lifetime across detach and shutdown', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    desktopStore.cleanup();
    desktopStore.initialize();
    restoreTwoDesktops();
  });

  it('keeps a detached desktop\'s overlays — its agents are still running', () => {
    desktopStore.closeDesktop('d2');

    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d1']);
    expect(desktopStore.detachedDesktops.map((d) => d.id)).toEqual(['d2']);
    expect(overlaysToClose(['d1', 'd2'], desktopStore.desktops, desktopStore.detachedDesktops))
      .toEqual([]);
  });

  it('closes a shut-down desktop\'s overlays — nothing can reach them again', () => {
    desktopStore.shutdownDesktop('d2');

    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d1']);
    expect(desktopStore.detachedDesktops).toHaveLength(0);
    expect(overlaysToClose(['d1', 'd2'], desktopStore.desktops, desktopStore.detachedDesktops))
      .toEqual(['d2']);
  });

  /**
   * The reattach RENDER has the same gap the reattach REQUEST used to have.
   *
   * `core.reattachDesktop` was careful to keep the Detached entry (marked pending) until the
   * reply, precisely because a desktop in neither list reads as "shut down" to the overlay
   * effect. But `renderRestoredLayout` then removed the entry OUTSIDE the flushSync that adds
   * the tab back, and `flushSync` flushes the queued effects before it runs its callback — so
   * the effect ran once with the desktop in neither list and closed the /claude chat and its
   * overlay. The tab came back; the chat did not.
   *
   * Both list writes therefore have to land in the same flush.
   */
  it('never leaves a reattaching desktop in neither list, not even for one flush', async () => {
    // `desktop:restored` is a one-shot subscription, and beforeEach already spent it.
    desktopStore.cleanup();
    desktopStore.initialize();
    emit('desktop:restored', {
      desktops: [
        { id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, processes: [], attachments: [] },
        {
          id: 'd2', name: 'Desktop 2', sortOrder: 1, isActive: false,
          detachedAt: new Date().toISOString(), processes: [], attachments: []
        }
      ]
    });
    expect(desktopStore.detachedDesktops.map((d) => d.id)).toEqual(['d2']);

    const gaps: string[][] = [];
    flushProbe.fn = () => {
      gaps.push(overlaysToClose(['d1', 'd2'], desktopStore.desktops, desktopStore.detachedDesktops));
    };
    try {
      desktopStore.reattachDesktop('d2');
      const req = mockSend.mock.calls.filter(([t]) => t === 'desktop:reattach').at(-1)![1];
      emit('desktop:reattached', {
        id: 'd2',
        correlationId: req.correlationId,
        desktops: [{
          id: 'd2', name: 'Desktop 2', sortOrder: 1, isActive: true, processes: [], attachments: []
        }]
      });
      // The reply settles the request's promise; the render happens in its continuation.
      await Promise.resolve();
      await Promise.resolve();
    } finally {
      flushProbe.fn = null;
    }

    expect(desktopStore.desktops.map((d) => d.id)).toContain('d2');
    expect(gaps.flat()).toEqual([]);
  });

  it('closes the overlays of a detached desktop only once it is shut down from the list', () => {
    desktopStore.closeDesktop('d2');
    expect(overlaysToClose(['d2'], desktopStore.desktops, desktopStore.detachedDesktops))
      .toEqual([]);

    desktopStore.shutdownDesktop('d2');
    expect(overlaysToClose(['d2'], desktopStore.desktops, desktopStore.detachedDesktops))
      .toEqual(['d2']);
  });
});
