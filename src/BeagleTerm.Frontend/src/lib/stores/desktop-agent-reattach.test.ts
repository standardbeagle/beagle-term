import { describe, it, expect, vi, beforeEach } from 'vitest';

/**
 * Agent chat (/acp) reattach across a reload.
 *
 * An agent chat is an overlay, not a desktop process, so nothing recorded which desktop owned it
 * — and the session server used to kill it on disconnect anyway. Both halves are fixed: the
 * daemon detaches instead of closing (AgentSessionJournal), and the desktop → session linkage is
 * persisted the way inline PTYs already were. These tests pin the frontend half:
 *
 *   1. restore asks the host which recorded agent sessions are still alive
 *   2. a survivor is queued for its desktop's overlay to reattach, with the session manager it
 *      belongs to — an agent reattached against the wrong host is a chat that cannot answer
 *   3. an agent that died while the GUI was away is forgotten, not resurrected as a broken chat
 *   4. failing to VERIFY (a slow reconnect) keeps the record — the opposite of proving it dead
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

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

const mockGetSessionManager = vi.fn();
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    // Scoped connect-progress text (see session-manager.svelte.ts): the desktop facade reads it
    // per session rather than as one global string, so the mock must answer per session too.
    connectingMessageFor: () => null,
    get sessionManagers() { return new Map(); },
    getSessionManager: (...args: unknown[]) => mockGetSessionManager(...args),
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

function sent(type: string) {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1]);
}

import { desktopStore } from './desktop.svelte';
import { interruptions } from './interruptions.svelte';

/** Restores one local desktop that had agent-chat attachments recorded against it. */
function restoreDesktopWithAgents(
  agentSessions: Array<{
    sessionId: string; kind?: string; command?: string; daemonInstanceId?: string | null;
  }>
) {
  const attachments = agentSessions.map((a) => ({
    id: a.sessionId,
    kind: a.kind ?? 'acp',
    command: a.command,
    daemonInstanceId: a.daemonInstanceId,
  }));
  emit('desktop:restored', {
    desktops: [{
      id: 'd1',
      name: 'Desktop 1',
      sortOrder: 0,
      isActive: true,
      foregroundProcessId: 'proc-ps',
      processes: [{
        id: 'proc-ps',
        name: 'PowerShell',
        type: 'powershell',
        state: 'running',
        isForeground: true,
        sourceKind: 'local',
      }],
      attachments,
    }]
  });
}

/** Lets the restore's session-manager promise settle before assertions. */
async function settle() {
  await Promise.resolve();
  await Promise.resolve();
  await Promise.resolve();
}

describe('agent chat reattach on restore', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    interruptions.reset();
    desktopStore.cleanup();
    desktopStore.initialize();
  });

  it("asks the restored desktop's host which recorded agent sessions survived", async () => {
    restoreDesktopWithAgents([{ sessionId: 'a-1', kind: 'acp', command: 'opencode' }]);
    await settle();

    expect(sent('acp:list').map((p) => p.sessionManagerId)).toContain('sm-local');
  });

  it('queues a surviving agent for its desktop, bound to the session manager it runs on', async () => {
    restoreDesktopWithAgents([{ sessionId: 'a-1', kind: 'acp', command: 'opencode' }]);
    await settle();

    emit('acp:sessions', {
      sessionManagerId: 'sm-local',
      sessions: [{ sessionId: 'a-1', exited: false }]
    });

    expect(desktopStore.takePendingAgentRestores('d1')).toEqual([{
      sessionId: 'a-1',
      kind: 'acp',
      command: 'opencode',
      sessionManagerId: 'sm-local'
    }]);
  });

  it('takes a queued restore only once, so a rerendering overlay cannot reopen it twice', async () => {
    restoreDesktopWithAgents([{ sessionId: 'a-1', kind: 'acp' }]);
    await settle();
    emit('acp:sessions', { sessionManagerId: 'sm-local', sessions: [{ sessionId: 'a-1' }] });

    expect(desktopStore.takePendingAgentRestores('d1')).toHaveLength(1);
    expect(desktopStore.takePendingAgentRestores('d1')).toHaveLength(0);
  });

  it('forgets an agent that exited while the GUI was away, instead of reopening a dead chat', async () => {
    restoreDesktopWithAgents([{ sessionId: 'a-dead', kind: 'acp' }]);
    await settle();

    emit('acp:sessions', {
      sessionManagerId: 'sm-local',
      sessions: [{ sessionId: 'a-dead', exited: true }]
    });

    expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'a-dead' });
    expect(desktopStore.takePendingAgentRestores('d1')).toHaveLength(0);
  });

  it('forgets an agent the host no longer knows about at all', async () => {
    restoreDesktopWithAgents([{ sessionId: 'a-gone', kind: 'acp' }]);
    await settle();

    emit('acp:sessions', { sessionManagerId: 'sm-local', sessions: [] });

    expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'a-gone' });
  });

  it('ignores an answer from a different host', async () => {
    restoreDesktopWithAgents([{ sessionId: 'a-1', kind: 'acp' }]);
    await settle();

    emit('acp:sessions', {
      sessionManagerId: 'sm-somewhere-else',
      sessions: [{ sessionId: 'a-1' }]
    });

    // Neither restored nor forgotten: this reply is about someone else's sessions.
    expect(desktopStore.takePendingAgentRestores('d1')).toHaveLength(0);
    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
  });

  it('does not ask when the desktop had no agent chats', async () => {
    restoreDesktopWithAgents([]);
    await settle();

    expect(sent('acp:list')).toHaveLength(0);
    expect(sent('copilot:list')).toHaveLength(0);
  });

  it('verifies a recorded Copilot chat through the Copilot surface, not the ACP one', async () => {
    restoreDesktopWithAgents([{ sessionId: 'c-1', kind: 'copilot', command: 'gpt-4.1' }]);
    await settle();

    expect(sent('copilot:list').map((p) => p.sessionManagerId)).toContain('sm-local');
    expect(sent('acp:list')).toHaveLength(0);
  });

  it('queues a surviving Copilot chat with its kind, so restore reopens the right overlay', async () => {
    restoreDesktopWithAgents([{ sessionId: 'c-1', kind: 'copilot', command: 'gpt-4.1' }]);
    await settle();

    emit('copilot:sessions', {
      sessionManagerId: 'sm-local',
      sessions: [{ sessionId: 'c-1', exited: false }]
    });

    expect(desktopStore.takePendingAgentRestores('d1')).toEqual([{
      sessionId: 'c-1',
      kind: 'copilot',
      command: 'gpt-4.1',
      sessionManagerId: 'sm-local'
    }]);
  });

  it('restores an ACP chat and a Copilot chat side by side — the surfaces are independent', async () => {
    restoreDesktopWithAgents([
      { sessionId: 'a-1', kind: 'acp', command: 'opencode' },
      { sessionId: 'c-1', kind: 'copilot' }
    ]);
    await settle();

    emit('acp:sessions', { sessionManagerId: 'sm-local', sessions: [{ sessionId: 'a-1' }] });
    emit('copilot:sessions', { sessionManagerId: 'sm-local', sessions: [{ sessionId: 'c-1' }] });

    const restores = desktopStore.takePendingAgentRestores('d1');
    expect(restores.map((r) => r.kind).sort()).toEqual(['acp', 'copilot']);
  });

  it('verifies a recorded Claude chat against the process list — it is a process, not a journaled agent', async () => {
    restoreDesktopWithAgents([{ sessionId: 'p-1', kind: 'claude', command: 'claude' }]);
    await settle();

    expect(sent('sm:list-processes').map((p) => p.sessionManagerId)).toContain('sm-local');
    expect(sent('acp:list')).toHaveLength(0);
    expect(sent('copilot:list')).toHaveLength(0);
  });

  it('queues a surviving Claude chat with its kind and process id', async () => {
    restoreDesktopWithAgents([{ sessionId: 'p-1', kind: 'claude', command: 'claude' }]);
    await settle();

    emit('sm:processes', {
      sessionManagerId: 'sm-local',
      processes: [{ id: 'p-1', kind: 'pty', state: 'running', name: 'claude' }]
    });

    expect(desktopStore.takePendingAgentRestores('d1')).toEqual([{
      sessionId: 'p-1',
      kind: 'claude',
      command: 'claude',
      sessionManagerId: 'sm-local'
    }]);
  });

  it('forgets a Claude chat whose process exited while the GUI was away', async () => {
    restoreDesktopWithAgents([{ sessionId: 'p-dead', kind: 'claude' }]);
    await settle();

    emit('sm:processes', {
      sessionManagerId: 'sm-local',
      processes: [{ id: 'p-dead', kind: 'pty', state: 'exited', name: 'claude' }]
    });

    expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'p-dead' });
    expect(desktopStore.takePendingAgentRestores('d1')).toHaveLength(0);
  });

  it('queues recorded editor and viewer overlays immediately — bindings need no liveness check', async () => {
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
        foregroundProcessId: 'proc-ps',
        processes: [{
          id: 'proc-ps', name: 'PowerShell', type: 'powershell', state: 'running',
          isForeground: true, sourceKind: 'local'
        }],
        attachments: [
          { id: 'editor:d1', kind: 'editor', payload: { path: '/src/a.ts', draft: 'unsaved!' } },
          { id: 'viewer:d1', kind: 'viewer', payload: { path: '/docs/readme.md' } },
          { id: 'editor:broken', kind: 'editor', payload: {} }
        ]
      }]
    });

    expect(desktopStore.takePendingOverlayRestores('d1')).toEqual([
      { kind: 'editor', path: '/src/a.ts', draft: 'unsaved!' },
      { kind: 'viewer', path: '/docs/readme.md', draft: undefined }
    ]);
    // Taken once: the consuming effect reruns on every desktop change.
    expect(desktopStore.takePendingOverlayRestores('d1')).toHaveLength(0);
  });

  /**
   * A record missing from the live list means one of two opposite things, and only the daemon
   * instance id separates them: on the SAME daemon the agent exited; on a DIFFERENT daemon the
   * daemon restarted and took it. The second is a casualty — kept and reported, exactly as the
   * inline-PTY path does — not a record to forget. Forgetting it silently erased every agent chat
   * from a desktop on each daemon restart.
   */
  describe('daemon restart', () => {
    it('keeps and reports an ACP chat lost to a daemon restart instead of forgetting it', async () => {
      mockGetSessionManager.mockReturnValue({ id: 'sm-local', daemonInstanceId: 'daemon-B' });
      restoreDesktopWithAgents([
        { sessionId: 'a-lost', kind: 'acp', command: 'opencode', daemonInstanceId: 'daemon-A' }
      ]);
      await settle();

      emit('acp:sessions', { sessionManagerId: 'sm-local', sessions: [] });

      expect(sent('desktop:forgetAttachment')).toHaveLength(0);
      expect(desktopStore.takePendingAgentRestores('d1')).toHaveLength(0);
      expect(interruptions.reasonFor('a-lost')).toBe('daemon-restarted');
      expect(interruptions.interruptions).toHaveLength(1);
      expect(interruptions.interruptions[0].sessionIds).toEqual(['a-lost']);
      // Named in the user's words: "2 sessions" alone sends them hunting for which.
      expect(interruptions.interruptions[0].what).toBe('/acp agent chat');

      // The banner is the WHOLE report. An agent chat is a per-desktop overlay with no owning
      // process, so a tombstone in a transcript would sit in a pane the record never named — the
      // old version appended one to the foreground process and explained in prose that it did
      // not belong there.
      expect(desktopStore.executionsForDesktop('d1').filter((e) => e.id.startsWith('lost-')))
        .toHaveLength(0);
    });

    it('still forgets an agent that exited on the same daemon', async () => {
      mockGetSessionManager.mockReturnValue({ id: 'sm-local', daemonInstanceId: 'daemon-A' });
      restoreDesktopWithAgents([
        { sessionId: 'a-exited', kind: 'acp', daemonInstanceId: 'daemon-A' }
      ]);
      await settle();

      emit('acp:sessions', { sessionManagerId: 'sm-local', sessions: [] });

      expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'a-exited' });
      expect(interruptions.interruptions).toHaveLength(0);
    });

    it('forgets when the record carries no daemon id — a restart cannot be proven', async () => {
      mockGetSessionManager.mockReturnValue({ id: 'sm-local', daemonInstanceId: 'daemon-B' });
      restoreDesktopWithAgents([{ sessionId: 'a-old', kind: 'acp' }]);
      await settle();

      emit('acp:sessions', { sessionManagerId: 'sm-local', sessions: [] });

      expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'a-old' });
      expect(interruptions.interruptions).toHaveLength(0);
    });

    it('applies the same split to Copilot and Claude chats', async () => {
      mockGetSessionManager.mockReturnValue({ id: 'sm-local', daemonInstanceId: 'daemon-B' });
      restoreDesktopWithAgents([
        { sessionId: 'c-lost', kind: 'copilot', command: 'gpt-4.1', daemonInstanceId: 'daemon-A' },
        { sessionId: 'p-lost', kind: 'claude', command: 'claude', daemonInstanceId: 'daemon-A' },
        { sessionId: 'p-exited', kind: 'claude', daemonInstanceId: 'daemon-B' }
      ]);
      await settle();

      emit('copilot:sessions', { sessionManagerId: 'sm-local', sessions: [] });
      emit('sm:processes', { sessionManagerId: 'sm-local', processes: [] });

      expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'p-exited' }]);
      expect(interruptions.reasonFor('c-lost')).toBe('daemon-restarted');
      expect(interruptions.reasonFor('p-exited')).toBeUndefined();
      // A /claude casualty is not reported as lost: the daemon keeps a pipes process's stream
      // on disk, so the chat is reopened read-only over it (process:transcript) instead. The
      // record stays until the user closes that chat.
      expect(interruptions.reasonFor('p-lost')).toBeUndefined();
      expect(desktopStore.takePendingAgentRestores('d1')).toEqual([
        { sessionId: 'p-lost', kind: 'claude', command: 'claude', sessionManagerId: 'sm-local', recovered: true }
      ]);
    });

    it('reopens an ACP or Copilot chat the host recovered from a previous daemon, read-only', async () => {
      // The list marks a session `recovered`: exited (its agent died with the old daemon) but
      // attachable, because the journal read its transcript back from the store. That is a
      // restore, not a loss — no banner, no forget, a pending restore flagged recovered.
      mockGetSessionManager.mockReturnValue({ id: 'sm-local', daemonInstanceId: 'daemon-B' });
      restoreDesktopWithAgents([
        { sessionId: 'a-rec', kind: 'acp', command: 'opencode', daemonInstanceId: 'daemon-A' },
        { sessionId: 'c-rec', kind: 'copilot', command: 'gpt-4.1', daemonInstanceId: 'daemon-A' }
      ]);
      await settle();

      emit('acp:sessions', {
        sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-B',
        sessions: [{ sessionId: 'a-rec', exited: true, recovered: true }]
      });
      emit('copilot:sessions', {
        sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-B',
        sessions: [{ sessionId: 'c-rec', exited: true, recovered: true }]
      });

      expect(sent('desktop:forgetAttachment')).toHaveLength(0);
      expect(interruptions.interruptions).toHaveLength(0);
      expect(desktopStore.takePendingAgentRestores('d1')).toEqual([
        { sessionId: 'a-rec', kind: 'acp', command: 'opencode', sessionManagerId: 'sm-local', recovered: true },
        { sessionId: 'c-rec', kind: 'copilot', command: 'gpt-4.1', sessionManagerId: 'sm-local', recovered: true }
      ]);
    });

    it('a live chat outranks a recovered one for the single overlay slot', async () => {
      mockGetSessionManager.mockReturnValue({ id: 'sm-local', daemonInstanceId: 'daemon-B' });
      restoreDesktopWithAgents([
        { sessionId: 'a-rec', kind: 'acp', daemonInstanceId: 'daemon-A' },
        { sessionId: 'a-live', kind: 'acp', daemonInstanceId: 'daemon-B' }
      ]);
      await settle();

      emit('acp:sessions', {
        sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-B',
        sessions: [{ sessionId: 'a-rec', exited: true, recovered: true }, { sessionId: 'a-live' }]
      });

      const restores = desktopStore.takePendingAgentRestores('d1');
      expect(restores.map((r) => r.sessionId)).toEqual(['a-live']);
      // The recovered record is neither forgotten nor reported: it is still there next reload.
      expect(sent('desktop:forgetAttachment')).toHaveLength(0);
      expect(interruptions.interruptions).toHaveLength(0);
    });
  });

  it('forgets a dead Copilot chat without touching the live ACP one beside it', async () => {
    restoreDesktopWithAgents([
      { sessionId: 'a-1', kind: 'acp' },
      { sessionId: 'c-dead', kind: 'copilot' }
    ]);
    await settle();

    emit('acp:sessions', { sessionManagerId: 'sm-local', sessions: [{ sessionId: 'a-1' }] });
    emit('copilot:sessions', { sessionManagerId: 'sm-local', sessions: [] });

    expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'c-dead' });
    const restores = desktopStore.takePendingAgentRestores('d1');
    expect(restores.map((r) => r.kind)).toEqual(['acp']);
  });
});
