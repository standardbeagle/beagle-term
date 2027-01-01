import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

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
    flushSync: (fn?: () => void) => { flushProbe.fn?.(); return fn?.(); },
    // createOverlayManager publishes itself through context; the tests drive it directly.
    setContext: vi.fn()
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

import { tick } from 'svelte';
import { editedFile } from '$lib/utils/editor-file';
import { editRounds } from './edit-rounds.svelte';
import { overlaysToClose, overlaysToRelease, createOverlayManager, applyAgentRestore, chatsToRecheck, recheckAcp, recheckOwned, recheckTakenOver, sessionToRestartOn } from './overlay-manager.svelte';
import { createDesktopOverlayState, agentChatLabel } from './desktop-overlay.svelte';
import { chatActivityState, chatNeedsClock } from './ai-chat.svelte';
import { STALL_AFTER_MS } from '$lib/utils/activity-state';
import { heardDisconnect, resetHeardDisconnects } from './user-open';
import { desktopStore } from './desktop.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { agentProcesses } from './agent-processes.svelte';
import { interruptions } from './interruptions.svelte';

// Ends the requests a test leaves open, which would otherwise run out during a later test or file.
afterEach(() => desktopStore.cleanup());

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

describe('overlaysToRelease', () => {
  it('releases only overlays of desktops that are detached and not tabs', () => {
    expect(overlaysToRelease(['d1', 'd2', 'd3'], [{ id: 'd1' }], [{ id: 'd2' }])).toEqual(['d2']);
  });

  it('never releases a desktop that is a tab, even while it is still on the detached list', () => {
    // The reattach render has both lists claim it for one flush.
    expect(overlaysToRelease(['d1'], [{ id: 'd1' }], [{ id: 'd1' }])).toEqual([]);
  });
});

describe('releaseChats', () => {
  it('drops the slots without closing the sessions, so a detach never kills an agent', () => {
    const overlay = createDesktopOverlayState();
    const slot = overlay.openChat('acp', { command: 'agent' });
    const closeSpy = vi.spyOn(slot.session, 'close');

    overlay.releaseChats();

    expect(closeSpy).not.toHaveBeenCalled();
    expect(overlay.chatsOf('acp')).toHaveLength(0);
    expect(overlay.findChat('acp', 'anything')).toBeUndefined();
    // Reopening the same session (restore's reattach) is a fresh slot, not deduped against a ghost.
    const restored = applyAgentRestore(overlay, {
      sessionId: 's1', kind: 'acp', sessionManagerId: 'sm-1', ownerProcessId: null
    } as any);
    expect(restored).not.toBeNull();
    expect(overlay.chatsOf('acp')).toHaveLength(1);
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

  it('closes a shut-down desktop\'s overlays — nothing can reach them again', async () => {
    const shutdown = desktopStore.shutdownDesktop('d2');
    const payload = mockSend.mock.calls.find(([type]) => type === 'desktop:shutdown')![1];
    emit('desktop:shutdown:result', payload);
    await shutdown;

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

  /**
   * `updateEditorBuffer` debounces the draft persist (DRAFT_PERSIST_DEBOUNCE_MS = 1000ms). A
   * desktop that is shut down while that timer is still pending must not fire it later — it would
   * send `desktop:recordAttachment` for an attachment id whose desktop the layout no longer has.
   */
  it('clears a pending draft debounce for a desktop swept as gone', async () => {
    vi.useFakeTimers();
    try {
      const manager = createOverlayManager(() => {});
      const overlay = manager.getOrCreateOverlay('d2');
      manager.openEditor(overlay, '/work/file.txt');
      manager.updateEditorBuffer(overlay, 'unsaved edits', true);

      const shutdown = desktopStore.shutdownDesktop('d2');
      const payload = mockSend.mock.calls.find(([type]) => type === 'desktop:shutdown')![1];
      emit('desktop:shutdown:result', payload);
      await shutdown;
      await tick();

      mockSend.mockClear();
      await vi.advanceTimersByTimeAsync(1000);

      expect(mockSend.mock.calls.filter(([t]) => t === 'desktop:recordAttachment')).toHaveLength(0);
    } finally {
      vi.useRealTimers();
    }
  });

  it('closes the overlays of a detached desktop only once it is shut down from the list', async () => {
    desktopStore.closeDesktop('d2');
    expect(overlaysToClose(['d2'], desktopStore.desktops, desktopStore.detachedDesktops))
      .toEqual([]);

    const shutdown = desktopStore.shutdownDesktop('d2');
    expect(overlaysToClose(['d2'], desktopStore.desktops, desktopStore.detachedDesktops)).toEqual([]);
    const payload = mockSend.mock.calls.find(([type]) => type === 'desktop:shutdown')![1];
    emit('desktop:shutdown:result', payload);
    await shutdown;
    expect(overlaysToClose(['d2'], desktopStore.desktops, desktopStore.detachedDesktops))
      .toEqual(['d2']);
  });

  /**
   * The buffer belongs to the file, not the owner. openEditor falls back to the foreground
   * process when no owner is given, so opening the same path from the file tree with another
   * tab in front used to reset editorContent/editorDirty — silently dropping the dirty buffer.
   */
  it('opens a thread behind the chat it came from, under its own title; a typed /claude comes to the front', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    const desktop = () => desktopStore.desktops.find((d) => d.id === 'd1')!;
    manager.handlePtyRequest(overlay, { type: 'claude', args: [] });
    const front = desktop().foregroundProcessId;
    expect(front).toBe(overlay.chatsOf('claude')[0].processId);

    manager.handlePtyRequest(overlay, {
      type: 'claude', args: [], ownerProcessId: front,
      thread: { threadOf: 'chat-1', threadItem: 'item-1', title: 'rename the flag' }
    });

    const thread = overlay.chatsOf('claude')[1];
    expect(thread.processId).toBeTruthy();
    expect(desktop().foregroundProcessId).toBe(front);
    expect(desktop().processes.find((p) => p.id === thread.processId)?.name).toBe('rename the flag');
  });

  it('keeps the dirty buffer when the same file is reopened under another owner', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openEditor(overlay, '/work/file.txt', { ownerProcessId: 'proc-1' });
    manager.updateEditorBuffer(overlay, 'unsaved edits', true);

    manager.openEditor(overlay, '/work/file.txt', { ownerProcessId: 'proc-2' });

    expect(overlay.editorContent).toBe('unsaved edits');
    expect(overlay.editorDirty).toBe(true);
    expect(overlay.editorOwnerProcessId).toBe('proc-2');
    // The recorded attachment carries the kept draft, or the next reload loses it.
    const record = mockSend.mock.calls.filter(([t]) => t === 'desktop:recordAttachment').at(-1)![1];
    expect(record.payload).toEqual({ path: '/work/file.txt', draft: 'unsaved edits' });
  });

  it('still resets the buffer when a different file is opened', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openEditor(overlay, '/work/file.txt', { ownerProcessId: 'proc-1' });
    manager.updateEditorBuffer(overlay, 'unsaved edits', true);

    manager.openEditor(overlay, '/work/other.txt', { ownerProcessId: 'proc-2' });

    expect(overlay.editorContent).toBeNull();
    expect(overlay.editorDirty).toBe(false);
  });

  // --- The viewer is pinned to the file the host opened ---------------------------------------

  it('pins a viewer to the host-resolved path, keeping its cache and re-recording it', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openViewer(overlay, 'README.md', { ownerProcessId: 'proc-1' });
    const cache = {
      resolvedViewer: 'markdown', iframeUrl: '', content: '', searchTerm: '', scrollTop: 0,
      expandedPaths: new Set<string>(),
    };
    overlay.viewerCache = cache;
    mockSend.mockClear();

    manager.pinViewerPath(overlay, '/home/u/docs/README.md');

    expect(overlay.viewerFilePath).toBe('/home/u/docs/README.md');
    expect(overlay.viewerOwnerProcessId).toBe('proc-1');
    expect(overlay.viewerCache).toBe(cache);
    const record = mockSend.mock.calls.filter(([t]) => t === 'desktop:recordAttachment').at(-1)![1];
    expect(record).toMatchObject({ id: 'viewer:d1', kind: 'viewer', ownerProcessId: 'proc-1' });
    expect(record.payload).toEqual({ path: '/home/u/docs/README.md' });
  });

  it('restores a pinned viewer on the absolute file, wherever its session has moved since', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openViewer(overlay, 'README.md', { ownerProcessId: 'proc-1' });
    manager.pinViewerPath(overlay, '/home/u/docs/README.md');
    const recorded = mockSend.mock.calls.filter(([t]) => t === 'desktop:recordAttachment').at(-1)![1];

    // What the restore loop does with the recorded row after a reload.
    const reloaded = createOverlayManager(() => {});
    const fresh = reloaded.getOrCreateOverlay('d2');
    reloaded.openViewer(fresh, recorded.payload.path, { ownerProcessId: recorded.ownerProcessId });
    expect(fresh.viewerFilePath).toBe('/home/u/docs/README.md');
    expect(fresh.viewerOwnerProcessId).toBe('proc-1');
    expect(fresh.viewerCache).toBeNull();
  });

  it('ignores a pin with no open viewer, or one that changes nothing', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    mockSend.mockClear();
    manager.pinViewerPath(overlay, '/x.md');
    expect(overlay.viewerFilePath).toBeNull();
    manager.openViewer(overlay, '/x.md', { ownerProcessId: null });
    mockSend.mockClear();
    manager.pinViewerPath(overlay, '/x.md');
    expect(mockSend).not.toHaveBeenCalled();
  });

  it('starts a new viewer binding for another file or a close, never for a pin of the same file', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openViewer(overlay, 'README.md', { ownerProcessId: 'proc-1' });
    const opened = overlay.viewerBinding;

    manager.pinViewerPath(overlay, '/home/u/docs/README.md');
    expect(overlay.viewerBinding).toBe(opened);
    manager.openViewer(overlay, '/home/u/docs/README.md', { ownerProcessId: 'proc-1' });
    expect(overlay.viewerBinding).toBe(opened);

    manager.openViewer(overlay, '/home/u/docs/guide/other.md', { ownerProcessId: 'proc-1' });
    const next = overlay.viewerBinding;
    expect(next).toBeGreaterThan(opened);
    manager.closeViewer(overlay);
    expect(overlay.viewerBinding).toBeGreaterThan(next);
  });

  // --- A file opened from the viewer's folder view goes back to the folder ------------------

  // panel-close.ts: Close closes the viewer in one press, wherever the file was opened from. Going back to the
  // folder is its own control (Back), never what Close does.
  it('Close closes a file opened from the viewer\'s folder view outright; Back shows the folder again', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openViewer(overlay, '/home/u/docs', { ownerProcessId: 'proc-1' });
    manager.openViewer(overlay, '/home/u/docs/a.md', { ownerProcessId: 'proc-1', fromViewer: true });
    expect(overlay.viewerFilePath).toBe('/home/u/docs/a.md');
    expect(manager.viewerBackTo(overlay)).toBe('/home/u/docs');

    manager.closeViewer(overlay, { back: true });
    expect(overlay.viewerFilePath).toBe('/home/u/docs');
    expect(overlay.viewerOwnerProcessId).toBe('proc-1');
    expect(manager.viewerBackTo(overlay)).toBeNull();

    manager.openViewer(overlay, '/home/u/docs/a.md', { ownerProcessId: 'proc-1', fromViewer: true });
    manager.closeViewer(overlay);
    expect(overlay.viewerFilePath).toBeNull();
  });

  it('a file opened from a remote folder keeps the folder\'s host, and going back restores it', () => {
    // An agent on another host opened the folder (the host its call came from is named); the owner
    // is not a terminal this page can resolve. A file opened from the folder must read on THAT host.
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    const hub = { kind: 'workspace' as const, uri: 'workspace://me@hub' };
    manager.openViewer(overlay, '/home/me/mockups', { ownerProcessId: 'agent-term', host: hub, focus: false });
    expect(overlay.viewerHost).toEqual(hub);

    manager.openViewer(overlay, '/home/me/mockups/after-states.png',
      { ownerProcessId: overlay.viewerOwnerProcessId, host: overlay.viewerHost, fromViewer: true });
    expect(overlay.viewerFilePath).toBe('/home/me/mockups/after-states.png');
    expect(overlay.viewerOwnerProcessId).toBe('agent-term');
    expect(overlay.viewerHost).toEqual(hub);

    manager.closeViewer(overlay, { back: true });
    expect(overlay.viewerFilePath).toBe('/home/me/mockups');
    expect(overlay.viewerHost).toEqual(hub);
    manager.closeViewer(overlay);
    expect(overlay.viewerHost).toBeNull();
  });

  it('a viewer opened with no host and an owner this page does not know records none (this machine)', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openViewer(overlay, '/work/x.md', { ownerProcessId: 'nobody' });
    expect(overlay.viewerHost).toBeNull();
    // A local "host" is no host.
    manager.openViewer(overlay, '/work/y.md', { ownerProcessId: 'nobody', host: { kind: 'local', uri: '' } });
    expect(overlay.viewerHost).toBeNull();
  });

  it('goes back one folder at a time, and a /view from outside starts a fresh viewer', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openViewer(overlay, '/r', { ownerProcessId: 'p' });
    manager.openViewer(overlay, '/r/sub', { ownerProcessId: 'p', fromViewer: true });
    manager.openViewer(overlay, '/r/sub/f.txt', { ownerProcessId: 'p', fromViewer: true });
    manager.closeViewer(overlay, { back: true });
    expect(overlay.viewerFilePath).toBe('/r/sub');
    manager.closeViewer(overlay, { back: true });
    expect(overlay.viewerFilePath).toBe('/r');

    manager.openViewer(overlay, '/r/sub', { ownerProcessId: 'p', fromViewer: true });
    manager.openViewer(overlay, '/elsewhere.md', { ownerProcessId: 'p' });
    manager.closeViewer(overlay);
    expect(overlay.viewerFilePath).toBeNull();
  });

  it('a window command\'s close closes the viewer outright', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openViewer(overlay, '/r', { ownerProcessId: 'p' });
    manager.openViewer(overlay, '/r/f.txt', { ownerProcessId: 'p', fromViewer: true });
    manager.closeViewer(overlay, { all: true });
    expect(overlay.viewerFilePath).toBeNull();
    manager.openViewer(overlay, '/s', { ownerProcessId: 'p' });
    manager.closeViewer(overlay);
    expect(overlay.viewerFilePath).toBeNull();
  });

  it('Close closes an editor opened from the viewer\'s folder view outright; Back shows the folder again', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openViewer(overlay, '/home/u/docs', { ownerProcessId: 'proc-1' });
    manager.openEditor(overlay, '/home/u/docs/a.md', { ownerProcessId: 'proc-1', fromViewer: true });
    expect(overlay.editingFilePath).toBe('/home/u/docs/a.md');
    expect(overlay.viewerFilePath).toBeNull();
    expect(manager.editorBackTo(overlay)).toBe('/home/u/docs');

    manager.closeEditor(overlay);
    expect(overlay.editingFilePath).toBeNull();
    expect(overlay.viewerFilePath).toBeNull();

    manager.openViewer(overlay, '/home/u/docs', { ownerProcessId: 'proc-1' });
    manager.openEditor(overlay, '/home/u/docs/a.md', { ownerProcessId: 'proc-1', fromViewer: true });
    manager.closeEditor(overlay, { back: true });
    expect(overlay.editingFilePath).toBeNull();
    expect(overlay.viewerFilePath).toBe('/home/u/docs');
  });

  it('the viewer\'s Edit on a file opened from a folder offers Back to the folder; Close closes', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openViewer(overlay, '/r', { ownerProcessId: 'p' });
    manager.openViewer(overlay, '/r/f.txt', { ownerProcessId: 'p', fromViewer: true });
    manager.switchViewerToEditor(overlay, '/r/f.txt');
    expect(overlay.viewerFilePath).toBeNull();
    manager.closeEditor(overlay, { back: true });
    expect(overlay.viewerFilePath).toBe('/r');
  });

  // --- Closing the editor keeps its unsaved draft for the next open (panel-close.ts) ------------

  it('closing a dirty editor keeps its draft: recorded on the desktop, and handed back when the file is reopened', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openEditor(overlay, '/notes.md', { ownerProcessId: 'p' });
    manager.updateEditorBuffer(overlay, 'half-written', true);
    mockSend.mockClear();

    manager.closeEditor(overlay);
    expect(overlay.editingFilePath).toBeNull();
    const kept = mockSend.mock.calls.find(([t, p]) => t === 'desktop:recordAttachment'
      && (p as { payload: { kept?: boolean } }).payload.kept);
    expect(kept, 'the draft was dropped on close').toBeDefined();
    expect((kept![1] as { kind: string; payload: { path: string; draft: string } })).toMatchObject({
      desktopId: 'd1', kind: 'editor', payload: { path: '/notes.md', draft: 'half-written', kept: true }
    });
    const keptId = (kept![1] as { id: string }).id;
    expect(keptId).not.toBe('editor:d1');

    // Another file opens clean; the kept draft waits for its own.
    manager.openEditor(overlay, '/other.md', { ownerProcessId: 'p' });
    expect(overlay.editorDirty).toBe(false);
    manager.closeEditor(overlay);

    mockSend.mockClear();
    manager.openEditor(overlay, '/notes.md', { ownerProcessId: 'p' });
    expect(overlay.editorContent).toBe('half-written');
    expect(overlay.editorDirty).toBe(true);
    expect(mockSend).toHaveBeenCalledWith('desktop:forgetAttachment', { id: keptId });
  });

  it('opening another file over unsaved edits keeps them for the next open, as closing does', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openEditor(overlay, '/notes.md', { ownerProcessId: 'p' });
    manager.updateEditorBuffer(overlay, 'half-written', true);

    manager.openEditor(overlay, '/other.md', { ownerProcessId: 'p' });
    expect(overlay.editorContent).toBeNull();
    expect(overlay.editorDirty).toBe(false);
    expect(mockSend).toHaveBeenCalledWith('desktop:recordAttachment', expect.objectContaining({
      desktopId: 'd1', payload: expect.objectContaining({ path: '/notes.md', draft: 'half-written', kept: true })
    }));

    manager.openEditor(overlay, '/notes.md', { ownerProcessId: 'p' });
    expect(overlay.editorContent).toBe('half-written');
    expect(overlay.editorDirty).toBe(true);
  });

  /** An editor opened on /a.txt, saved as /b.txt, then edited further. */
  function savedAsAnother() {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openEditor(overlay, '/a.txt', { ownerProcessId: 'p' });
    manager.updateEditorIdentity(overlay, { resolvedPath: '/b.txt', baseVersion: 'sha256:b', textEncoding: null, newline: null, savedAs: true });
    manager.updateEditorBuffer(overlay, 'more for b', true);
    return { manager, overlay };
  }

  it('text written after Save As belongs to the new file: closing keeps it there, not under the first one', () => {
    const { manager, overlay } = savedAsAnother();
    expect(editedFile(overlay)).toBe('/b.txt');
    manager.closeEditor(overlay);

    manager.openEditor(overlay, '/a.txt', { ownerProcessId: 'p' });
    expect(overlay.editorIdentity).toBeNull();
    expect(overlay.editorContent).toBeNull();

    manager.openEditor(overlay, '/b.txt', { ownerProcessId: 'p' });
    expect(overlay.editorContent).toBe('more for b');
    expect(overlay.editorIdentity).toMatchObject({ resolvedPath: '/b.txt', baseVersion: 'sha256:b' });
  });

  it('opening the first file again after Save As opens that file, in an editor that starts afresh', () => {
    const { manager, overlay } = savedAsAnother();
    const generation = overlay.editorGeneration;
    manager.openEditor(overlay, '/a.txt', { ownerProcessId: 'p' });
    expect(editedFile(overlay)).toBe('/a.txt');
    expect(overlay.editorIdentity).toBeNull();
    expect(overlay.editorContent).toBeNull();
    expect(overlay.editorGeneration).toBe(generation + 1);
  });

  it('a program waiting for the first file goes on waiting when the editor returns to it, and hears when it does not', () => {
    const closed = vi.spyOn(editRounds, 'closed');
    const back = savedAsAnother();
    back.manager.openEditor(back.overlay, '/a.txt', { ownerProcessId: 'p' });
    expect(closed).not.toHaveBeenCalled();

    const away = savedAsAnother();
    closed.mockClear();
    away.manager.openEditor(away.overlay, '/b.txt', { ownerProcessId: 'p' });
    expect(closed).toHaveBeenCalledExactlyOnceWith('d1', '/a.txt');
    expect(away.overlay.editorContent).toBe('more for b');
    closed.mockRestore();
  });

  it('a clean editor keeps nothing when it closes', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openEditor(overlay, '/clean.md', { ownerProcessId: 'p' });
    mockSend.mockClear();
    manager.closeEditor(overlay);
    expect(mockSend.mock.calls.some(([t, p]) => t === 'desktop:recordAttachment'
      && (p as { payload: { kept?: boolean } }).payload.kept)).toBe(false);
  });

  it('a kept draft restored after a reload is not opened, and comes back when its file is', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.restoreKeptDraft('d1', { kind: 'editor', path: '/notes.md', draft: 'from before the reload', ownerProcessId: 'p', kept: true, attachmentId: 'editor-kept:d1:as-recorded' });
    expect(overlay.editingFilePath).toBeNull();
    manager.openEditor(overlay, '/notes.md', { ownerProcessId: 'p' });
    expect(mockSend).toHaveBeenCalledWith('desktop:forgetAttachment', { id: 'editor-kept:d1:as-recorded' });
    expect(overlay.editorContent).toBe('from before the reload');
    expect(overlay.editorDirty).toBe(true);
  });

  it('an editor not opened from the viewer closes as before', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openViewer(overlay, '/r/f.txt', { ownerProcessId: 'p' });
    manager.switchViewerToEditor(overlay, '/r/f.txt');
    manager.closeEditor(overlay);
    expect(overlay.viewerFilePath).toBeNull();
    manager.openEditor(overlay, '/x.txt', { ownerProcessId: 'p' });
    manager.closeEditor(overlay);
    expect(overlay.viewerFilePath).toBeNull();
  });

  // --- B03: the editor is bound to a resolved file, not to a path string ----------------------

  const pinned = {
    resolvedPath: '/home/u/a/same.txt', baseVersion: 'sha256:aa', textEncoding: 'utf-16le', newline: 'crlf'
  };

  function lastEditorRecord() {
    return mockSend.mock.calls.filter(([t]) => t === 'desktop:recordAttachment').at(-1)![1];
  }

  it('persists the pinned identity with the draft as soon as it is pinned', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openEditor(overlay, 'same.txt', { ownerProcessId: 'proc-1' });
    manager.updateEditorBuffer(overlay, 'unsaved edits', true);
    mockSend.mockClear();

    manager.updateEditorIdentity(overlay, pinned);

    expect(overlay.editorIdentity?.resolvedPath).toBe('/home/u/a/same.txt');
    expect(lastEditorRecord().payload).toEqual({
      path: 'same.txt', ...pinned, draft: 'unsaved edits'
    });
  });

  it('records the identity on a clean save too, so a reload saves to the same absolute file', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openEditor(overlay, 'same.txt', { ownerProcessId: 'proc-1' });
    manager.updateEditorIdentity(overlay, pinned);
    manager.updateEditorBuffer(overlay, 'saved', false);

    expect(lastEditorRecord().payload).toEqual({ path: 'same.txt', ...pinned });
  });

  it('keeps the pin when the same relative path is reopened over a dirty buffer — a cd does not retarget it', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openEditor(overlay, 'same.txt', { ownerProcessId: 'proc-1' });
    manager.updateEditorIdentity(overlay, pinned);
    manager.updateEditorBuffer(overlay, 'unsaved edits', true);
    const generation = overlay.editorGeneration;

    manager.openEditor(overlay, 'same.txt', { ownerProcessId: 'proc-1' });

    expect(overlay.editorIdentity?.resolvedPath).toBe('/home/u/a/same.txt');
    expect(overlay.editorContent).toBe('unsaved edits');
    expect(overlay.editorGeneration).toBe(generation);
  });

  it('resolves a relative path afresh when it is reopened with nothing unsaved', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openEditor(overlay, 'same.txt', { ownerProcessId: 'proc-1' });
    manager.updateEditorIdentity(overlay, pinned);
    manager.updateEditorBuffer(overlay, 'clean', false);
    const generation = overlay.editorGeneration;

    manager.openEditor(overlay, 'same.txt', { ownerProcessId: 'proc-1' });

    expect(overlay.editorIdentity).toBeNull();
    expect(overlay.editorContent).toBeNull();
    // A new generation remounts the editor, which re-reads under the session's cwd of now.
    expect(overlay.editorGeneration).toBe(generation + 1);
  });

  it('keeps the pin of an absolute path reopened clean — it names the same file wherever the session is', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openEditor(overlay, '/home/u/a/same.txt', { ownerProcessId: 'proc-1' });
    manager.updateEditorIdentity(overlay, pinned);
    manager.updateEditorBuffer(overlay, 'clean', false);

    manager.openEditor(overlay, '/home/u/a/same.txt', { ownerProcessId: 'proc-1' });

    expect(overlay.editorIdentity?.baseVersion).toBe('sha256:aa');
  });

  it('drops the pin when another file is opened, and on close', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openEditor(overlay, 'same.txt', { ownerProcessId: 'proc-1' });
    manager.updateEditorIdentity(overlay, pinned);
    manager.openEditor(overlay, 'other.txt', { ownerProcessId: 'proc-1' });
    expect(overlay.editorIdentity).toBeNull();

    manager.updateEditorIdentity(overlay, { ...pinned, resolvedPath: '/home/u/a/other.txt' });
    manager.closeEditor(overlay);
    expect(overlay.editorIdentity).toBeNull();
  });

  it('restores a pinned draft with its identity, and a legacy draft without one', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.openEditor(overlay, 'same.txt', { ownerProcessId: null, draft: 'mine', identity: pinned });
    expect(overlay.editorIdentity?.resolvedPath).toBe('/home/u/a/same.txt');
    expect(overlay.editorContent).toBe('mine');
    expect(lastEditorRecord().payload).toEqual({ path: 'same.txt', ...pinned, draft: 'mine' });

    const legacy = manager.getOrCreateOverlay('d2');
    manager.openEditor(legacy, 'legacy.txt', { ownerProcessId: null, draft: 'old draft' });
    // No pin: the editor resolves it on read and will not save it without asking (unverified).
    expect(legacy.editorIdentity).toBeNull();
    expect(legacy.editorDirty).toBe(true);
  });

  it('does not carry a pin recorded on one host to a process on another', () => {
    desktopStore.cleanup();
    desktopStore.initialize();
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, foregroundProcessId: 'proc-local',
        processes: [{
          id: 'proc-local', name: 'PowerShell', type: 'powershell', state: 'running',
          isForeground: true, sourceKind: 'local'
        }],
        attachments: []
      }]
    });
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');

    manager.openEditor(overlay, 'same.txt', {
      ownerProcessId: 'proc-local', draft: 'mine', identity: { ...pinned, hostKey: 'wsl:wsl://Ubuntu' }
    });

    expect(overlay.editorIdentity).toBeNull();
    expect(overlay.editorContent).toBe('mine');

    manager.openEditor(overlay, 'same.txt', {
      ownerProcessId: 'proc-local', draft: 'mine', identity: { ...pinned, hostKey: 'local' }
    });
    expect(overlay.editorIdentity?.hostKey).toBe('local');
  });
});

/**
 * A desktop holds any number of agent chats of one kind, each in its own slot bound to its own
 * session. The overlay used to hold one per kind, so a second /acp reset the first (orphaning
 * its running agent) and restore dropped every survivor after the first.
 */
describe('multiple agent chats of one kind per desktop', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
  });

  it('opens a second chat beside the first rather than replacing it', () => {
    const overlay = createDesktopOverlayState();
    const a = overlay.openChat('acp', { command: 'opencode' });
    a.session.sessionId = 'acp-a';
    const b = overlay.openChat('acp', { command: 'gemini' });

    expect(overlay.chatsOf('acp').map((s) => s.id)).toEqual([a.id, b.id]);
    expect(a.session.active).toBe(true);
    expect(a.session.sessionId).toBe('acp-a');
    expect(a.id).not.toBe(b.id);
  });

  it('selecting a chat brings its process to the front of the desktop', () => {
    const overlay = createDesktopOverlayState();
    const select = vi.fn();
    overlay.processHooks = { select, closed: vi.fn() };
    const a = overlay.openChat('copilot', {}, { processId: 'agent-a' });
    const b = overlay.openChat('copilot', {}, { processId: 'agent-b' });

    overlay.selectChat('copilot', a.id);

    expect(select).toHaveBeenCalledExactlyOnceWith('agent-a');
    expect(b.session.active).toBe(true);
  });

  it('links a chat to its process after it opens', () => {
    const overlay = createDesktopOverlayState();
    const a = overlay.openChat('claude', {});
    expect(a.processId).toBeNull();

    overlay.setChatProcess(a.id, 'agent-1');

    expect(a.processId).toBe('agent-1');
    expect(overlay.chatForProcess('agent-1')).toBe(a);
    expect(overlay.chatForProcess('agent-2')).toBeUndefined();
  });

  it('closing one chat leaves its siblings open and shows the newest remaining', () => {
    const overlay = createDesktopOverlayState();
    const closed = vi.fn();
    overlay.processHooks = { select: vi.fn(), closed };
    const a = overlay.openChat('acp', {}, { processId: 'agent-a' });
    const b = overlay.openChat('acp', {}, { processId: 'agent-b' });
    const c = overlay.openChat('acp', {}, { processId: 'agent-c' });

    overlay.closeChat('acp', b.id);

    expect(b.session.active).toBe(false);
    // `closing` is what a chat's teardown reads to send acp:close — only the closed one has it.
    expect(b.session.closing).toBe(true);
    expect(a.session.closing).toBe(false);
    expect(c.session.closing).toBe(false);
    expect(overlay.chatsOf('acp').map((s) => s.id)).toEqual([a.id, c.id]);
    // The chat was what its process showed: that process, and only it, goes too.
    expect(closed).toHaveBeenCalledExactlyOnceWith('agent-b');
    expect(overlay.chatForProcess('agent-b')).toBeUndefined();
  });

  it('drops a chat whose session was closed directly from the list', () => {
    const overlay = createDesktopOverlayState();
    const a = overlay.openChat('claude', {});
    const b = overlay.openChat('claude', {});

    b.session.close();

    expect(overlay.chatsOf('claude').map((s) => s.id)).toEqual([a.id]);
  });

  it('keeps kinds independent', () => {
    const overlay = createDesktopOverlayState();
    const acp = overlay.openChat('acp', {});
    overlay.openChat('copilot', {});

    expect(overlay.chatsOf('acp')).toHaveLength(1);
    expect(overlay.chatsOf('copilot')).toHaveLength(1);
    expect(overlay.chatsOf('claude')).toHaveLength(0);
    expect(overlay.chatsOf('acp')[0]).toBe(acp);
  });

  it('restarts a chat in the same slot and leaves its sibling alone', async () => {
    const overlay = createDesktopOverlayState();
    const a = overlay.openChat('acp', { command: 'opencode', recovered: true });
    const b = overlay.openChat('acp', {});

    const restarting = overlay.restartChat('acp', a.id, { command: 'opencode', resumeAgentSessionId: 'agent-1' });
    // Between close and reopen the slot is still listed — it is not a chat that went away.
    expect(a.session.active).toBe(false);
    expect(overlay.chatsOf('acp').map((s) => s.id)).toEqual([a.id, b.id]);
    await restarting;

    expect(a.session.active).toBe(true);
    expect(a.session.init).toEqual({ command: 'opencode', resumeAgentSessionId: 'agent-1' });
    expect(a.restarting).toBe(false);
    expect(b.session.active).toBe(true);
    expect(overlay.chatsOf('acp').map((s) => s.id)).toEqual([a.id, b.id]);
  });

  /**
   * close() clears the session id, so the reopened chat could not otherwise know what it
   * replaced. /claude needs it: the recovered transcript is forgotten by the NEW chat once its
   * CLI is up, not by the old one's teardown before the resume is known to have worked.
   */
  it('tells the restarted chat which bound session it replaces', async () => {
    const overlay = createDesktopOverlayState();
    const a = overlay.openChat('claude', { attachProcessId: 'proc-old', recovered: true });
    a.session.sessionId = 'proc-old';

    await overlay.restartChat('claude', a.id, { args: [], resumeSessionId: 'cli-1' });

    expect(a.session.sessionId).toBeNull();
    expect(a.session.init).toEqual({ args: [], resumeSessionId: 'cli-1', restartOf: 'proc-old' });
  });

  it('a quiet restart keeps what was typed and leaves the keyboard alone', async () => {
    const overlay = createDesktopOverlayState();
    const a = overlay.openChat('claude', {});
    a.session.takeFocusRequest();
    a.session.inputValue = 'half a question';
    a.session.attachments.items = [{ id: 'f', name: 'a.png', size: 1, state: 'complete', sent: 1, error: null, file: null }];

    await overlay.restartChat('claude', a.id, { attachProcessId: 'proc-1' }, { quiet: true });
    expect(a.session.inputValue).toBe('half a question');
    expect(a.session.attachments.items).toHaveLength(1);
    expect(a.session.takeFocusRequest()).toBeNull();

    await overlay.restartChat('claude', a.id, { attachProcessId: 'proc-1' });
    expect(a.session.inputValue).toBe('half a question');
    expect(a.session.attachments.items, 'an agent that an upgrade cut off restarts this way too').toHaveLength(1);
    expect(a.session.takeFocusRequest()).not.toBeNull();

    a.session.close();
    expect(a.session.attachments.items).toHaveLength(0);
  });

  it('a restart leaves the keyboard where the user has gone since they asked for it', async () => {
    const at = (inChat: boolean) => ({ isConnected: true, closest: () => ({ contains: () => inChat }) }) as unknown as Element;
    const page = { body: {}, documentElement: {}, activeElement: null as Element | null };
    vi.stubGlobal('document', page);
    try {
      const overlay = createDesktopOverlayState();
      const a = overlay.openChat('claude', {});
      const button = at(false);
      a.session.takeFocusRequest();
      page.activeElement = at(false);
      await overlay.restartChat('claude', a.id, {}, { from: button });
      expect(a.session.takeFocusRequest(), 'gone to a terminal').toBeNull();
      page.activeElement = button;
      await overlay.restartChat('claude', a.id, {}, { from: button });
      expect(a.session.takeFocusRequest(), 'still there').not.toBeNull();
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('a quiet restart keeps what the chat is and which folds are open, not how it was once started', async () => {
    const overlay = createDesktopOverlayState();
    const a = overlay.openChat('claude', { command: 'claude', initialPrompt: 'fix it', resumeSessionId: 'cli-1', recovered: true });
    a.session.toggleFold('turn-1');

    await overlay.restartChat('claude', a.id, { attachProcessId: 'proc-1' }, { quiet: true });
    expect(a.session.init).toEqual({ command: 'claude', attachProcessId: 'proc-1' });
    expect(a.session.openFolds['turn-1']).toBe(true);
  });

  it('closeAllChats ends every chat of every kind', () => {
    const overlay = createDesktopOverlayState();
    const slots = [
      overlay.openChat('acp', {}), overlay.openChat('acp', {}),
      overlay.openChat('copilot', {}), overlay.openChat('claude', {})
    ];

    overlay.closeAllChats();

    for (const s of slots) expect(s.session.closing).toBe(true);
    expect(overlay.chatsOf('acp')).toHaveLength(0);
    expect(overlay.chatsOf('copilot')).toHaveLength(0);
    expect(overlay.chatsOf('claude')).toHaveLength(0);
  });

  describe('applyAgentRestore', () => {
    it('gives every restored chat of a kind its own slot', () => {
      const overlay = createDesktopOverlayState();
      // Published newest-live first, then recovered — see desktop-restore publishAgentRestores.
      const s1 = applyAgentRestore(overlay, {
        sessionId: 'acp-new', kind: 'acp', command: 'opencode', sessionManagerId: 'sm-1', ownerProcessId: 'p1'
      })!;
      const s2 = applyAgentRestore(overlay, {
        sessionId: 'acp-old', kind: 'acp', command: 'gemini', sessionManagerId: 'sm-2', ownerProcessId: 'p2'
      })!;
      const s3 = applyAgentRestore(overlay, {
        sessionId: 'acp-dead', kind: 'acp', sessionManagerId: 'sm-1', ownerProcessId: 'p1', recovered: true
      })!;

      expect(overlay.chatsOf('acp').map((s) => s.id)).toEqual([s1.id, s2.id, s3.id]);
      expect(s1.session.init).toMatchObject({ command: 'opencode', attachSessionId: 'acp-new', sessionManagerId: 'sm-1' });
      expect(s2.session.init).toMatchObject({ command: 'gemini', attachSessionId: 'acp-old', sessionManagerId: 'sm-2' });
      expect(s3.session.init).toMatchObject({ attachSessionId: 'acp-dead', recovered: true });
      expect([s1.ownerProcessId, s2.ownerProcessId, s3.ownerProcessId]).toEqual(['p1', 'p2', 'p1']);
    });

    it('restores a legacy copilot chat read-only, and claude chats with their own attach fields', () => {
      const overlay = createDesktopOverlayState();
      const cp = applyAgentRestore(overlay, {
        sessionId: 'cp-1', kind: 'copilot', command: 'gpt-5', sessionManagerId: 'sm-1'
      })!;
      const c1 = applyAgentRestore(overlay, { sessionId: 'proc-1', kind: 'claude', sessionManagerId: 'sm-1' })!;
      const c2 = applyAgentRestore(overlay, { sessionId: 'proc-2', kind: 'claude', sessionManagerId: 'sm-1' })!;

      expect(cp.session.init).toMatchObject({ attachSessionId: 'cp-1', sessionManagerId: 'sm-1', recovered: true });
      expect(c1.session.init).toMatchObject({ attachProcessId: 'proc-1' });
      expect(c2.session.init).toMatchObject({ attachProcessId: 'proc-2' });
      expect(overlay.chatsOf('claude')).toHaveLength(2);
      expect(cp.ownerProcessId).toBeNull();
    });

    it('does not open a session that already has a slot', () => {
      const overlay = createDesktopOverlayState();
      applyAgentRestore(overlay, { sessionId: 'acp-1', kind: 'acp', sessionManagerId: 'sm-1' });
      applyAgentRestore(overlay, { sessionId: 'proc-1', kind: 'claude', sessionManagerId: 'sm-1' });

      // Matched by the attach id before binding...
      expect(applyAgentRestore(overlay, { sessionId: 'acp-1', kind: 'acp', sessionManagerId: 'sm-1' })).toBeNull();
      expect(applyAgentRestore(overlay, { sessionId: 'proc-1', kind: 'claude', sessionManagerId: 'sm-1' })).toBeNull();
      // ...and by the live session id after it.
      const opened = overlay.openChat('acp', {});
      opened.session.sessionId = 'acp-2';
      expect(applyAgentRestore(overlay, { sessionId: 'acp-2', kind: 'acp', sessionManagerId: 'sm-1' })).toBeNull();

      expect(overlay.chatsOf('acp')).toHaveLength(2);
      expect(overlay.chatsOf('claude')).toHaveLength(1);
    });

    it('asks an open ACP chat to recheck when a re-verify finds its agent only as a recovered transcript', () => {
      // The hub, 2026-12-13: a live upgrade replaced the daemon under an open, working /acp chat. The reconnect's
      // re-verify found the chat recovered, saw it already open, and did nothing — so the chat kept a dead agent's
      // permission prompt up, and eight clicks answered nothing.
      const overlay = createDesktopOverlayState();
      const open = overlay.openChat('acp', {});
      open.session.sessionId = 'acp-live';
      const before = open.session.recheckRequest;

      expect(applyAgentRestore(overlay, { sessionId: 'acp-live', kind: 'acp', sessionManagerId: 'sm-1', recovered: true })).toBeNull();

      expect(open.session.recheckRequest).toBe(before + 1);
      expect(open.session.takeRecheck()).toBe(true);
      // Consumed once: a remount does not re-run it.
      expect(open.session.takeRecheck()).toBe(false);
      expect(overlay.chatsOf('acp')).toHaveLength(1);
    });

    it('attaches a /claude chat again that the new server reached late, unless its reporter verifies it', () => {
      const overlay = createDesktopOverlayState();
      const [late, reported, other] = ['p-late', 'p-reported', 'p-other'].map((id) => {
        const slot = overlay.openChat('claude', {});
        slot.session.sessionId = id;
        return slot.session;
      });
      interruptions.report({ sessionManagerId: 'sm-1', sessionIds: ['p-reported'], reason: 'unverified', what: '/claude chat', retry: () => {} });

      recheckTakenOver([overlay], ['p-late', 'p-reported', 'p-unknown']);

      expect([late, reported, other].map((s) => s.recheckPending)).toEqual([true, false, false]);
      interruptions.clearSession('p-reported');
    });

    it('asks an open ACP chat to attach again when its agent runs on, and when it has ended with nothing kept', () => {
      // Nothing the agent does after the link came back reaches this window before it attaches: an answer stayed away, and
      // a chat whose agent ended in that time went on taking messages.
      const overlay = createDesktopOverlayState();
      const open = overlay.openChat('acp', {});
      open.session.sessionId = 'acp-live';

      applyAgentRestore(overlay, { sessionId: 'acp-live', kind: 'acp', sessionManagerId: 'sm-1' });
      expect(open.session.takeRecheck()).toBe(true);

      recheckAcp([overlay], 'acp-live');
      expect(open.session.takeRecheck()).toBe(true);
    });

    it('asks an open /claude chat to attach again when its CLI runs on, under the manager it has now', () => {
      const overlay = createDesktopOverlayState();
      const open = overlay.openChat('claude', {});
      open.session.sessionId = 'proc-1';

      expect(applyAgentRestore(overlay, { sessionId: 'proc-1', kind: 'claude', sessionManagerId: 'sm-2' })).toBeNull();
      expect(open.session.recheckManager).toBe('sm-2');
      expect(open.session.takeRecheck()).toBe(true);

      // One whose CLI is gone is told by the reconcile (`process:interrupted`), with its resume record.
      applyAgentRestore(overlay, { sessionId: 'proc-1', kind: 'claude', sessionManagerId: 'sm-2', recovered: true });
      expect(open.session.takeRecheck()).toBe(false);
    });

    it('adds behind a chat the user opened during restore instead of clobbering it', () => {
      const overlay = createDesktopOverlayState();
      const mine = overlay.openChat('acp', { command: 'opencode', initialPrompt: 'hi' });

      const restored = applyAgentRestore(overlay, { sessionId: 'acp-1', kind: 'acp', sessionManagerId: 'sm-1' })!;

      expect(mine.session.init).toMatchObject({ initialPrompt: 'hi' });
      expect(overlay.chatsOf('acp').map((s) => s.id)).toEqual([mine.id, restored.id]);
    });

    it('ignores an unknown kind', () => {
      const overlay = createDesktopOverlayState();
      expect(applyAgentRestore(overlay, { sessionId: 'x', kind: 'ai', sessionManagerId: 'sm-1' })).toBeNull();
    });
  });

  it('a second /acp from the terminal opens a second chat', () => {
    desktopStore.cleanup();
    desktopStore.initialize();
    restoreTwoDesktops();
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');

    manager.handlePtyRequest(overlay, { type: 'acp', command: 'opencode', args: [] });
    manager.handlePtyRequest(overlay, { type: 'acp', command: 'gemini', args: [] });
    manager.handlePtyRequest(overlay, { type: 'claude', args: [] });

    const acps = overlay.chatsOf('acp');
    expect(acps).toHaveLength(2);
    expect(acps.map((s) => s.session.init?.command)).toEqual(['opencode', 'gemini']);
    expect(acps.every((s) => s.session.active)).toBe(true);
    expect(overlay.chatsOf('claude')).toHaveLength(1);

    // Each chat is an `agent` process of its own, in the order opened; the newest is in front.
    const d1 = desktopStore.desktops.find((d) => d.id === 'd1')!;
    const agents = d1.processes.filter((p) => p.type === 'agent');
    expect(agents.map((p) => p.agentKind)).toEqual(['acp', 'acp', 'claude']);
    expect(overlay.allChats().map((s) => s.processId).sort()).toEqual(agents.map((p) => p.id).sort());
    expect(d1.foregroundProcessId).toBe(overlay.chatsOf('claude')[0].processId);
    expect(mockSend).toHaveBeenCalledWith('desktop:addProcess', expect.objectContaining({
      desktopId: 'd1', process: expect.objectContaining({ type: 'agent', command: 'acp' })
    }));
  });

  // The chat sends it with its create, so a host the user disconnected is connected again (user-open.ts).
  it('a chat the user opens names the disconnects heard of; one an agent opens does not', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    heardDisconnect('u@h:22', 'press-1');
    for (const type of ['acp', 'claude'] as const) {
      manager.handlePtyRequest(overlay, { type, args: [] });
      manager.handlePtyRequest(overlay, { type, args: [] }, { focus: false });
      expect(overlay.chatsOf(type).map((c) => c.session.init?.userOpened)).toEqual([{ seenDisconnects: ['press-1'] }, undefined]);
    }
    resetHeardDisconnects();
  });

  // What `chat open {kind: acp, agent}` hands on: the named agent is the chat's command, which
  // AcpChat sends as `acp:create {command}`. An absent one would start the default agent.
  it.each(['copilot', 'agy', 'opencode', 'codex', 'cursor', 'agy acp'])('an acp request for %s opens a chat that runs it', (agent) => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.handlePtyRequest(overlay, { type: 'acp', command: agent, args: [] }, { focus: false });
    expect(overlay.chatsOf('acp').map((s) => s.session.init?.command)).toEqual([agent]);
  });

  it('an earlier conversation opened beside a chat keeps that it was chosen from a list', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.handlePtyRequest(overlay, { type: 'acp', command: 'agy', args: [], cwd: '/w', resumeAgentSessionId: 'conv-1', fromList: true }, { focus: false });
    expect(overlay.chatsOf('acp')[0].session.init).toMatchObject({ command: 'agy', cwd: '/w', resumeAgentSessionId: 'conv-1', fromList: true });
  });

  // A recovered chat that ran Claude through an ACP adapter continues in a /claude chat beside it, under the same
  // owner, resuming the conversation with the command line the daemon built. The read-only ACP chat stays.
  it('Continue in /claude opens a /claude chat that resumes the recorded conversation', () => {
    const manager = createOverlayManager(() => {});
    const overlay = manager.getOrCreateOverlay('d1');
    manager.handlePtyRequest(overlay, { type: 'acp', command: 'claude-agent-acp', args: [] }, { focus: false });
    const argv = ['claude', '--input-format', 'stream-json', '--resume', '3de68b43-1c2d-4e5f-8a9b-0c1d2e3f4a5b'];
    manager.handlePtyRequest(overlay, {
      type: 'claude', args: [], cwd: '/w', resumeArgv: argv, sessionManagerId: 'sm-1', ownerProcessId: 'p-owner'
    }, { focus: false });
    const [claude] = overlay.chatsOf('claude');
    expect(claude.session.init).toMatchObject({ resumeArgv: argv, cwd: '/w', sessionManagerId: 'sm-1' });
    expect(claude.ownerProcessId).toBe('p-owner');
    expect(overlay.chatsOf('acp')).toHaveLength(1);
  });
});

/**
 * The gaps multi-chat left behind: every chat the overlay cannot reach needs a card (of every
 * kind, not just the active /claude and /copilot), the tab rings must agree with the chat's own
 * ring about a prompt, and switching tabs hands the chat the keyboard.
 */
describe('reaching and reading every chat of a desktop', () => {
  it('a chat is shown exactly while a pane hosts its process', () => {
    const overlay = createDesktopOverlayState();
    const a = overlay.openChat('acp', {}, { processId: 'agent-a' });
    const b = overlay.openChat('acp', {}, { processId: 'agent-b' });
    expect(overlay.anyChatShown).toBe(false);

    const release = agentProcesses.registerHost('agent-b', {} as HTMLElement);
    expect(overlay.isChatShown(b.id)).toBe(true);
    expect(overlay.isChatShown(a.id)).toBe(false);
    expect(overlay.anyChatShown).toBe(true);

    release();
    expect(overlay.isChatShown(b.id)).toBe(false);
    expect(overlay.anyChatShown).toBe(false);
  });

  it('a stale host release leaves the newer host alone', () => {
    const first = {} as HTMLElement;
    const second = {} as HTMLElement;
    const releaseFirst = agentProcesses.registerHost('agent-x', first);
    const releaseSecond = agentProcesses.registerHost('agent-x', second);

    releaseFirst();
    expect(agentProcesses.hostOf('agent-x')).toBe(second);
    releaseSecond();
    expect(agentProcesses.hostOf('agent-x')).toBeUndefined();
  });

  it('selecting a chat asks it (and only it) to take keyboard focus', () => {
    const overlay = createDesktopOverlayState();
    const a = overlay.openChat('copilot', {});
    const b = overlay.openChat('copilot', {});
    const before = { a: a.session.focusRequest, b: b.session.focusRequest };

    overlay.selectChat('copilot', a.id);

    expect(a.session.focusRequest).toBe(before.a + 1);
    expect(b.session.focusRequest).toBe(before.b);
  });

  it('carries ACP\'s permission prompt on the shared session, where the tab reads it', () => {
    const overlay = createDesktopOverlayState();
    const a = overlay.openChat('acp', {});
    a.session.isConnected = true;
    a.session.isProcessing = true;
    const now = Date.now();

    expect(chatActivityState(a.session, now)).toBe('working');
    a.session.providerNeedsInput = true;
    expect(a.session.blockedOnUser).toBe(true);
    expect(chatActivityState(a.session, now)).toBe('needs-input');
    expect(chatNeedsClock(a.session)).toBe(false);

    // A fresh session starts unblocked; closing clears it too.
    a.session.close();
    expect(a.session.blockedOnUser).toBe(false);
  });

  it('counts every provider\'s prompt as blocked on the user', () => {
    const overlay = createDesktopOverlayState();
    const cl = overlay.openChat('claude', {});
    const cp = overlay.openChat('copilot', {});
    cl.session.pendingQuestion = { question: 'which?' } as never;
    cp.session.pendingInputRequest = { question: 'name?' };

    expect(cl.session.blockedOnUser).toBe(true);
    expect(cp.session.blockedOnUser).toBe(true);
  });

  it('turns a silent turn stalled by the clock alone', () => {
    const overlay = createDesktopOverlayState();
    const a = overlay.openChat('acp', {});
    a.session.isConnected = true;
    a.session.isProcessing = true;
    const t = a.session.lastActivityAt;

    expect(chatNeedsClock(a.session)).toBe(true);
    expect(chatActivityState(a.session, t + 1_000)).toBe('working');
    expect(chatActivityState(a.session, t + STALL_AFTER_MS + 1)).toBe('stalled');
  });

  it('labels a chat the same way for its tab and its card', () => {
    const overlay = createDesktopOverlayState();
    const a = overlay.openChat('acp', { command: 'opencode' });
    const b = overlay.openChat('acp', { initialPrompt: 'refactor the parser module please' });
    const c = overlay.openChat('claude', {});

    expect(agentChatLabel(a, 0)).toBe('1 · opencode');
    expect(agentChatLabel(b, 1)).toBe('2 · refactor the parser modu…');
    expect(agentChatLabel(c, 0)).toBe('1 · Claude');
  });
});

describe('the session a chat is started again on', () => {
  const states: Record<string, { state: string; connectionKind: string; connectionKey: string }> = {};
  const on = (id: string, state: string, connectionKey = 'local') => {
    states[id] = { state, connectionKind: connectionKey === 'local' ? 'local' : 'ssh', connectionKey };
  };
  let now: string | undefined;
  const rebind = vi.fn(async (): Promise<string | null> => 'sm-after');

  beforeEach(() => {
    for (const id of Object.keys(states)) delete states[id];
    vi.mocked(sessionManagerStore.getSessionManager).mockImplementation((id) => states[id] as never);
    vi.spyOn(desktopStore, 'desktops', 'get').mockImplementation(() => [{ id: 'd1', processes: [{ id: 'shell', sessionManagerId: now }] }] as never);
    vi.spyOn(desktopStore, 'rebindProcess').mockImplementation(rebind);
    rebind.mockClear();
  });
  afterEach(() => {
    vi.restoreAllMocks();
    vi.mocked(sessionManagerStore.getSessionManager).mockReset();
  });
  const chat = { init: { sessionManagerId: 'sm-1' }, ownerProcessId: 'shell' };

  it('is the one it was started on while that is there', async () => {
    on('sm-1', 'connected');
    now = 'sm-2';
    expect(await sessionToRestartOn(chat)).toBe('sm-1');
  });

  it("is its process's new one after its session server was replaced or crashed", async () => {
    on('sm-1', 'retired');
    on('sm-2', 'connected');
    now = 'sm-2';
    expect(await sessionToRestartOn(chat)).toBe('sm-2');
    expect(rebind).not.toHaveBeenCalled();
  });

  it('waits for the new one while the process still has the old', async () => {
    on('sm-1', 'retired');
    now = 'sm-1';
    expect(await sessionToRestartOn(chat)).toBe('sm-after');
    expect(rebind).toHaveBeenCalledWith('shell');
  });

  it('is never one on another host', async () => {
    on('sm-1', 'retired');
    on('sm-2', 'connected', 'ssh://elsewhere');
    now = 'sm-2';
    expect(await sessionToRestartOn(chat)).toBe('sm-1');
    expect(rebind).not.toHaveBeenCalled();
  });
});

describe('the chats of a process whose link came back', () => {
  let overlay: ReturnType<typeof createDesktopOverlayState>;
  beforeEach(() => { overlay = createDesktopOverlayState(); });
  const open = (kind: 'acp' | 'claude', ownerProcessId: string, isConnected = true) => {
    const { session } = overlay.openChat(kind, { command: 'agent', sessionManagerId: 'sm-1' }, { ownerProcessId });
    session.isConnected = isConnected;
    return session;
  };

  it('attach again, over the session the process has now', () => {
    const chat = open('acp', 'p1');
    const others = [open('acp', 'p2'), open('acp', 'p1', false), open('claude', 'p2'), open('claude', 'p1', false)];

    recheckOwned([overlay], 'p1', 'sm-2');

    expect(chat.init).toEqual({ command: 'agent', sessionManagerId: 'sm-2' });
    expect(chat.takeRecheck()).toBe(true);
    for (const other of others) {
      expect(other.init?.sessionManagerId).toBe('sm-1');
      expect(other.takeRecheck()).toBe(false);
    }
  });

  it('attaches a /claude chat again over its new session: a server that took its CLI over at start tells nobody', () => {
    const chat = open('claude', 'p1');

    recheckOwned([overlay], 'p1', 'sm-2');

    expect(chat.recheckManager).toBe('sm-2');
    expect(chat.takeRecheck()).toBe(true);
  });
});

describe('the chats a replaced daemon is asked about', () => {
  it('is every open ACP chat on that host that shows a live agent', () => {
    const overlay = createDesktopOverlayState();
    const here = overlay.openChat('acp', { sessionManagerId: 'sm-local' });
    const retired = overlay.openChat('acp', { sessionManagerId: 'sm-the-page-forgot' });
    const there = overlay.openChat('acp', { sessionManagerId: 'sm-remote' });
    const over = overlay.openChat('acp', { sessionManagerId: 'sm-local' });
    const claude = overlay.openChat('claude', { sessionManagerId: 'sm-local' });
    for (const slot of [here, retired, there, claude]) slot.session.isConnected = true;
    over.session.isConnected = false;

    const hostOf = (sm: string | undefined) => ({ 'sm-local': 'local', 'sm-remote': 'me@host:22' })[sm ?? ''];
    const open = [here, retired, there, over, claude];
    expect(chatsToRecheck(open, 'local', hostOf)).toEqual([here, retired]);
    expect(chatsToRecheck(open, 'me@host:22', hostOf)).toEqual([there]);
  });
});
