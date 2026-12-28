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

import { centerFocus } from './center-focus.svelte';
import { desktopStore } from './desktop.svelte';
import { isOwnEdit } from './layout-commands';
import { notificationStore } from './notifications.svelte';
import { dockStore } from './dock.svelte';
import { taskStore } from './tasks.svelte';
import { attentionStore } from './attention.svelte';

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

  /**
   * B6a: the close carries what was live and blocked in the desktop, so the Closed-here row can
   * say "1 agent was working" about a desktop whose children are no longer in memory.
   */
  it('sends the close summary with the close and keeps it on the detached entry', () => {
    restore([
      attachedDesktop(),
      attachedDesktop({ id: 'd-two', name: 'Two', isActive: false, foregroundProcessId: null })
    ]);
    const summary = { live: { agent: 1, terminal: 2 }, blocked: { agent: 1 } };

    desktopStore.closeDesktop('d-two', summary);

    expect(sent('desktop:close')).toEqual([expect.objectContaining({ id: 'd-two', closeSummary: summary })]);
    expect(desktopStore.detachedDesktops[0]).toMatchObject({ id: 'd-two', closeSummary: summary });
  });

  /** What the resume list goes to instead of opening a second view of the chat. */
  it('knows where a /claude chat is: on a tab, closed here, and detached before this page loaded', () => {
    const chat = (id: string, sessionKey: string) => ({
      id, name: 'Claude', type: 'agent', command: 'claude', sessionKey, state: 'running', isForeground: false, sourceKind: 'local'
    });
    restore([
      attachedDesktop(),
      attachedDesktop({ id: 'd-two', name: 'Two', isActive: false, foregroundProcessId: null, processes: [chat('row-2', 'chat-2')] }),
      attachedDesktop({ id: 'd-old', name: 'Old', isActive: false, foregroundProcessId: null, detachedAt: new Date().toISOString(), processes: [chat('row-3', 'chat-3')] })
    ]);

    expect(desktopStore.locateClaudeChat('chat-2')).toEqual({ desktopId: 'd-two', processId: 'row-2', detached: false });
    desktopStore.closeDesktop('d-two');
    expect(desktopStore.locateClaudeChat('chat-2')).toEqual({ desktopId: 'd-two', processId: 'row-2', detached: true });
    expect(desktopStore.locateClaudeChat('chat-3')).toEqual({ desktopId: 'd-old', processId: 'row-3', detached: true });
    expect(desktopStore.locateClaudeChat('proc-1')).toBeUndefined();
  });

  it('a close with no summary sends none', () => {
    restore([
      attachedDesktop(),
      attachedDesktop({ id: 'd-two', name: 'Two', isActive: false, foregroundProcessId: null })
    ]);

    desktopStore.closeDesktop('d-two');

    expect(sent('desktop:close')[0]).not.toHaveProperty('closeSummary');
    expect(desktopStore.detachedDesktops[0].closeSummary).toBeNull();
  });

  it('reads the stored close summary back from the layout', () => {
    const closeSummary = { live: { agent: 1 }, blocked: {} };
    restore([
      attachedDesktop(),
      attachedDesktop({
        id: 'd-old', name: 'Yesterday', isActive: false, foregroundProcessId: null,
        detachedAt: new Date(Date.now() - 3 * 3600_000).toISOString(), closeSummary
      }),
      attachedDesktop({
        id: 'd-older', name: 'Last week', isActive: false, foregroundProcessId: null,
        detachedAt: new Date(Date.now() - 7 * 86_400_000).toISOString()
      })
    ]);

    expect(desktopStore.detachedDesktops).toEqual([
      expect.objectContaining({ id: 'd-old', closeSummary }),
      // Detached before the summary existed: no summary, not an empty one.
      expect.objectContaining({ id: 'd-older', closeSummary: null })
    ]);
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

    it.each([['the user waited', false, ['second']], ['the user went to another desktop', true, []]])(
      'brings the terminal asked for last to the front: %s', async (_, leaves, shown) => {
        restore([
          attachedDesktop(),
          attachedDesktop({ id: 'd-other', name: 'Other', isActive: false, processes: [], foregroundProcessId: null }),
          attachedDesktop({ id: 'd-old', name: 'Old', isActive: false, detachedAt: new Date().toISOString() })
        ]);
        mockSend.mockClear();
        const ran: string[] = [];
        desktopStore.reattachDesktop('d-old', () => ran.push('first'));
        desktopStore.reattachDesktop('d-old', () => ran.push('second'));
        if (leaves) desktopStore.setActiveDesktop('d-other');
        const [req] = sent('desktop:reattach');
        emit('desktop:reattached', {
          id: 'd-old', correlationId: req.correlationId,
          desktops: [attachedDesktop({ id: 'd-old', name: 'Old', isActive: true, foregroundProcessId: null, processes: [] })]
        });
        await Promise.resolve();
        await Promise.resolve();

        expect(ran).toEqual(shown);
        expect(desktopStore.activeDesktopId).toBe(leaves ? 'd-other' : 'd-old');
      });

    it.each([['with the keyboard in it', undefined, true], ['and the keyboard stays where it is', { keepKeyboard: true }, false]])(
      'brings the desktop to the front %s', async (_, opts, takes) => {
        detachedOld();
        const request = vi.spyOn(centerFocus, 'request');
        desktopStore.reattachDesktop('d-old', undefined, opts);
        const [req] = sent('desktop:reattach');
        emit('desktop:reattached', {
          id: 'd-old', correlationId: req.correlationId,
          desktops: [attachedDesktop({ id: 'd-old', name: 'Old', isActive: true, foregroundProcessId: null, processes: [] })]
        });
        await Promise.resolve();
        await Promise.resolve();

        expect(desktopStore.activeDesktopId).toBe('d-old');
        expect(request.mock.calls.some(([id]) => id === 'd-old')).toBe(takes);
        request.mockRestore();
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
      const onShown = vi.fn();
      desktopStore.reattachDesktop('d-old', onShown);
      const [req] = sent('desktop:reattach');

      emit('desktop:reattached', {
        id: 'd-old', correlationId: req.correlationId,
        desktops: [attachedDesktop({ id: 'd-old', name: 'Old', isActive: false, detachedAt: new Date().toISOString() })]
      });
      await Promise.resolve();
      await Promise.resolve();
      expect(onShown).not.toHaveBeenCalled();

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
  // Two windows can share a backend: a change that does not say which of them asked is taken by both for their own,
  // and the other one keeps a tab whose desktop is gone.
  it('a shutdown and a reattach carry the id this window knows its own change by', () => {
    restore([attachedDesktop(), attachedDesktop({ id: 'd-old', isActive: false, processes: [], detachedAt: '2026-10-14T00:00:00Z' })]);
    void desktopStore.shutdownDesktop('d-live');
    desktopStore.reattachDesktop('d-old');
    const ids = [...sent('desktop:shutdown'), ...sent('desktop:reattach')].map((p) => p.originRequestId);
    expect(ids).toHaveLength(2);
    expect(ids.every(isOwnEdit)).toBe(true);
    expect(new Set(ids).size).toBe(2);
  });

  it('remembers what it holds for a desktop another window closed, as for its own', async () => {
    restore([attachedDesktop()]);
    const process = desktopStore.desktops[0].processes[0];
    process.type = 'pty';
    process.sessionId = 'raw-session';
    process.sessionManagerId = undefined;
    desktopStore.remote.dropTab('d-live', { name: 'Desktop 1', detachedAt: '2026-10-14T00:00:00Z', processCount: 1 });
    const shutdown = desktopStore.shutdownDesktop('d-live');
    expect(sent('desktop:shutdown')[0]).toMatchObject({ bindings: [{ id: 'proc-1', sessionId: 'raw-session' }] });
    emit('desktop:shutdown:result', sent('desktop:shutdown')[0]);
    await shutdown;
  });

  it('one another window ended leaves nothing here that still asks for the user', () => {
    restore([attachedDesktop(), attachedDesktop({ id: 'd-two', isActive: false, foregroundProcessId: null, processes: [] })]);
    attentionStore.request('d-two', 'claude', 'waiting for you');
    expect(attentionStore.urgencyFor('d-two')).not.toBeNull();
    desktopStore.remote.dropTab('d-two', null);
    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d-live']);
    expect(attentionStore.urgencyFor('d-two')).toBeNull();
  });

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

    const shutdown = desktopStore.shutdownDesktop('d-live', { force: true });

    expect(sent('desktop:shutdown')).toEqual([
      expect.objectContaining({ id: 'd-live', force: true })
    ]);
    emit('desktop:shutdown:result', sent('desktop:shutdown')[0]);
    await shutdown;
    expect(desktopStore.desktops.some(d => d.id === 'd-live')).toBe(false);
  });

  it('forgets the dock rail, split and tasks the page kept for a shut-down desktop, but not for a detached one', async () => {
    const stored = new Map<string, string>();
    vi.stubGlobal('localStorage', {
      getItem: (k: string) => stored.get(k) ?? null,
      setItem: (k: string, v: string) => { stored.set(k, v); },
      removeItem: (k: string) => { stored.delete(k); }
    });
    try {
      await shutDownWithDockAndSplit();
    } finally {
      vi.unstubAllGlobals();
    }
  });

  async function shutDownWithDockAndSplit() {
    restore([
      attachedDesktop(),
      attachedDesktop({
        id: 'd-two', name: 'Two', isActive: false, foregroundProcessId: 'proc-a',
        processes: [
          { id: 'proc-a', name: 'PowerShell', type: 'powershell', state: 'running', isForeground: true, sourceKind: 'local' },
          { id: 'proc-b', name: 'htop', type: 'pty', state: 'running', isForeground: false, sourceKind: 'local' }
        ]
      })
    ]);
    dockStore.dock('d-two', 'proc-b');
    taskStore.restore('d-two', [
      {
        id: 'task-1', kind: 'task', ownerProcessId: 'proc-a',
        payload: { repoPath: '/r', worktreePath: '/r-wt', branch: 'task/x', hostKey: 'local', hostLabel: 'local' }
      }
    ], [{ id: 'proc-a' }]);
    desktopStore.splitWith('d-two', 'proc-b');
    desktopStore.setSplitRatio('d-two', 0.3);
    // The layout is saved with the desktop, on its host (a `panes` attachment), not in this page.
    expect(sent('desktop:recordAttachment').at(-1)).toMatchObject({ desktopId: 'd-two', kind: 'panes', id: 'panes:d-two' });
    expect(localStorage.getItem('beagle.split.d-two')).toBeNull();

    // Detaching keeps them: they are how the desktop is shown, and a reattach brings them back (the
    // layout with the desktop's attachments).
    desktopStore.closeDesktop('d-two');
    expect(dockStore.dockedFor('d-two')).toEqual(['proc-b']);
    expect(sent('desktop:forgetAttachment').filter((p) => p.id === 'panes:d-two')).toEqual([]);
    expect(taskStore.tasksFor('d-two')).toHaveLength(1);

    const shutdown = desktopStore.shutdownDesktop('d-two');
    emit('desktop:shutdown:result', sent('desktop:shutdown')[0]);
    await shutdown;

    expect(dockStore.dockedFor('d-two')).toEqual([]);
    expect(localStorage.getItem('beagle.split.d-two')).toBeNull();
    expect(desktopStore.splitRatio('d-two')).toBe(0.5);
    expect(taskStore.tasksFor('d-two')).toEqual([]);
  }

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

/**
 * A notification's "Go to source" is resolved against the store's own desktops — tabs, detached
 * desktops this page remembers, and shut-down ones it does not — and focusing switches the tab
 * and brings the process forward.
 */
describe('notification sources', () => {
  const twoTabs = () => restore([
    attachedDesktop(),
    attachedDesktop({
      id: 'd-two', name: 'Two', isActive: false, foregroundProcessId: 'proc-a',
      processes: [
        { id: 'proc-a', name: 'PowerShell', type: 'powershell', state: 'running', isForeground: true, sourceKind: 'local' },
        { id: 'proc-b', name: 'htop', type: 'pty', state: 'running', isForeground: false, sourceKind: 'local' }
      ]
    })
  ]);

  it('resolves a process on another tab, and focusing switches to it and brings the process forward', () => {
    twoTabs();
    const target = desktopStore.resolveNotificationTarget({
      id: 'n', sourceId: 'frontend', source: 'frontend', severity: 'error', title: '', message: '', timestamp: '',
      origin: { processId: 'proc-b' }
    });
    expect(target).toEqual({ kind: 'focus', desktopId: 'd-two', desktopName: 'Two', processId: 'proc-b' });

    desktopStore.focusNotificationTarget(target as Extract<typeof target, { kind: 'focus' }>);

    expect(desktopStore.activeDesktopId).toBe('d-two');
    expect(desktopStore.desktops.find((d) => d.id === 'd-two')!.foregroundProcessId).toBe('proc-b');
    expect(sent('desktop:setActive')).toEqual([expect.objectContaining({ id: 'd-two' })]);
  });

  it('resolves a backend PTY session id to the tile that holds it', () => {
    twoTabs();
    desktopStore.desktops.find((d) => d.id === 'd-two')!.processes[1].sessionId = 'pty-session-9';
    expect(desktopStore.resolveNotificationTarget({
      id: 'n', sourceId: 'pty-session-9', source: 'ptySession', severity: 'warning', title: '', message: '', timestamp: ''
    })).toMatchObject({ kind: 'focus', desktopId: 'd-two', processId: 'proc-b' });
  });

  it('reports a process on a desktop closed in this page as detached, and a shut-down one as gone', async () => {
    twoTabs();
    const about = { id: 'n', sourceId: 'frontend', source: 'frontend' as const, severity: 'error' as const,
      title: '', message: '', timestamp: '', origin: { processId: 'proc-b', desktopId: 'd-two' } };

    desktopStore.closeDesktop('d-two');
    expect(desktopStore.resolveNotificationTarget(about)).toEqual({ kind: 'detached', desktopId: 'd-two', desktopName: 'Two' });

    const shutdown = desktopStore.shutdownDesktop('d-two');
    emit('desktop:shutdown:result', sent('desktop:shutdown')[0]);
    await shutdown;
    expect(desktopStore.resolveNotificationTarget(about)).toEqual({ kind: 'gone' });
  });

  it('offers nothing for a source no desktop holds', () => {
    twoTabs();
    expect(desktopStore.resolveNotificationTarget({
      id: 'n', sourceId: 'job-17', source: 'powerShellJob', severity: 'error', title: '', message: '', timestamp: ''
    })).toEqual({ kind: 'none' });
  });

  it('answers a failed shutdown with what could not be ended, and raises nothing itself', async () => {
    twoTabs();
    notificationStore.dismissAll();
    const shutdown = desktopStore.shutdownDesktop('d-two');
    const failures = [{ id: 'p', kind: 'terminal', host: { key: 'k', label: 'h' }, unreachable: true }];
    emit('desktop:shutdown:error', { ...sent('desktop:shutdown')[0], error: 'Kept', code: 'work-running', failures });
    expect(await shutdown).toEqual({ ok: false, code: 'work-running', message: 'Kept', failures });
    expect(notificationStore.toasts).toHaveLength(0);
  });
});
