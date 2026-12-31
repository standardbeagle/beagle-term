import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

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
const mockCreateSessionManager = vi.fn((..._args: unknown[]) => Promise.resolve({ sessionManagerId: 'sm-local' }));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    // Scoped connect-progress text (see session-manager.svelte.ts): the desktop facade reads it
    // per session rather than as one global string, so the mock must answer per session too.
    connectingMessageFor: () => null,
    get sessionManagers() { return new Map(); },
    getSessionManager: (...args: unknown[]) => mockGetSessionManager(...args),
    createSessionManager: (...args: unknown[]) => mockCreateSessionManager(...args),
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
import { onConnectionChange } from '$lib/stores/messages';
import { interruptions } from './interruptions.svelte';
import { restoreStatus } from './restore-status.svelte';

// Ends the requests a test leaves open, which would otherwise run out during a later test or file.
afterEach(() => desktopStore.cleanup());

/**
 * Answers the `copilot:transcript` request restore sent for `sessionId` (a legacy Copilot SDK chat):
 * a transcript reply (`found`), or an error.
 */
function answerTranscript(sessionId: string, answer: { found: boolean } | { error: string }) {
  const req = sent('copilot:transcript').find((p) => p.sessionId === sessionId);
  expect(req, `a copilot:transcript request for ${sessionId}`).toBeDefined();
  if ('error' in answer) {
    emit('copilot:transcript:error', { correlationId: req.correlationId, error: answer.error });
    return;
  }
  emit('copilot:transcript:result', {
    sessionManagerId: req.sessionManagerId,
    correlationId: req.correlationId,
    result: {
      sessionId,
      found: answer.found,
      messages: answer.found ? [{ role: 'assistant', content: 'Use Get-ChildItem -Recurse.' }] : []
    }
  });
}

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
    mockCreateSessionManager.mockReset().mockResolvedValue({ sessionManagerId: 'sm-local' });
    interruptions.reset();
    desktopStore.cleanup();
    desktopStore.initialize();
  });

  it("asks the restored desktop's host which recorded agent sessions survived", async () => {
    restoreDesktopWithAgents([{ sessionId: 'a-1', kind: 'acp', command: 'opencode' }]);
    await settle();

    expect(sent('acp:list').map((p) => p.sessionManagerId)).toContain('sm-local');
  });

  it('verifies an owner-bound chat on its original process even when another host is foreground', async () => {
    mockCreateSessionManager.mockResolvedValueOnce({ sessionManagerId: 'sm-owner' })
      .mockResolvedValueOnce({ sessionManagerId: 'sm-focused' });
    emit('desktop:restored', { desktops: [{
      id: 'd1', name: 'Two hosts', isActive: true,
      processes: [
        { id: 'owner', name: 'Remote', type: 'powershell', sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu', isForeground: false },
        { id: 'focused', name: 'Local', type: 'powershell', sourceKind: 'local', isForeground: true }
      ],
      attachments: [{ id: 'chat', kind: 'acp', ownerProcessId: 'owner', command: 'opencode' }]
    }] });
    await settle();
    expect(sent('acp:list').map(p => p.sessionManagerId)).toEqual(['sm-owner']);
    emit('acp:sessions', { sessionManagerId: 'sm-owner', sessions: [{ sessionId: 'chat', exited: false }] });
    expect(desktopStore.takePendingAgentRestores('d1')[0]).toMatchObject({ sessionId: 'chat', sessionManagerId: 'sm-owner' });
  });

  it("hands the chat's recorded launch directory and host key back on restore (B2)", async () => {
    mockCreateSessionManager.mockResolvedValueOnce({ sessionManagerId: 'sm-owner' });
    emit('desktop:restored', { desktops: [{
      id: 'd1', name: 'Launch', isActive: true,
      processes: [{ id: 'owner', name: 'Remote', type: 'powershell', sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu', isForeground: true }],
      attachments: [{ id: 'chat-launch', kind: 'acp', ownerProcessId: 'owner', command: 'opencode',
        payload: { launchCwd: '/home/u/app', hostKey: 'wsl:Ubuntu' } }]
    }] });
    await settle();
    emit('acp:sessions', { sessionManagerId: 'sm-owner', sessions: [{ sessionId: 'chat-launch', exited: false }] });
    expect(desktopStore.takePendingAgentRestores('d1')[0]).toMatchObject({
      sessionId: 'chat-launch', launchCwd: '/home/u/app', launchHostKey: 'wsl:Ubuntu'
    });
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
      sessionManagerId: 'sm-local',
      ownerProcessId: 'proc-ps'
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
      sessions: [{ sessionId: 'a-dead', exited: true }],
      verdicts: { 'a-dead': { verdict: 'exited' } }
    });

    expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'a-dead' });
    expect(desktopStore.takePendingAgentRestores('d1')).toHaveLength(0);
  });

  it('forgets an agent the host no longer knows about at all', async () => {
    restoreDesktopWithAgents([{ sessionId: 'a-gone', kind: 'acp', daemonInstanceId: 'daemon-A' }]);
    await settle();

    // Recorded under the daemon that answers, and not listed: the backend calls that an exit.
    emit('acp:sessions', {
      sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-A', sessions: [],
      verdicts: { 'a-gone': { verdict: 'exited' } }
    });

    expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'a-gone' });
  });

  it('sends each record it verifies, with the daemon it was recorded under, on the list request', async () => {
    restoreDesktopWithAgents([
      { sessionId: 'a-1', kind: 'acp', daemonInstanceId: 'daemon-A' },
      { sessionId: 'a-2', kind: 'acp' }
    ]);
    await settle();

    // The backend owns the exited / restarted / unverified rule, so it must be told what to rule
    // on. A record with no recorded daemon goes without one — never with a guessed id.
    const [request] = sent('acp:list');
    expect(request.verify).toEqual(expect.arrayContaining([
      { id: 'a-1', daemonInstanceId: 'daemon-A' },
      { id: 'a-2' }
    ]));
    expect(request.verify).toHaveLength(2);
  });

  it('keeps a not-listed record the reply gives no verdict for — a missing answer is never an exit', async () => {
    restoreDesktopWithAgents([{ sessionId: 'a-quiet', kind: 'acp', daemonInstanceId: 'daemon-A' }]);
    await settle();

    // A host or backend that predates `verdicts`: the list alone proves nothing.
    emit('acp:sessions', { sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-A', sessions: [] });

    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
    expect(desktopStore.takePendingAgentRestores('d1')).toHaveLength(0);
    expect(interruptions.reasonFor('a-quiet')).toBe('unverified');
    expect(interruptions.interruptions[0]).toMatchObject({ sessionIds: ['a-quiet'], reason: 'unverified' });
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
    expect(sent('copilot:transcript')).toHaveLength(0);
  });

  it('asks for a legacy Copilot chat\'s transcript — there is no Copilot surface to list or attach', async () => {
    restoreDesktopWithAgents([{ sessionId: 'c-1', kind: 'copilot', command: 'gpt-4.1' }]);
    await settle();

    expect(sent('copilot:transcript')).toEqual([
      expect.objectContaining({ sessionManagerId: 'sm-local', sessionId: 'c-1', correlationId: expect.any(String) })
    ]);
    expect(sent('copilot:list')).toHaveLength(0);
    expect(sent('copilot:attach')).toHaveLength(0);
    expect(sent('acp:list')).toHaveLength(0);
  });

  it('reopens a legacy Copilot chat whose transcript was found, read-only (recovered)', async () => {
    restoreDesktopWithAgents([{ sessionId: 'c-1', kind: 'copilot', command: 'gpt-4.1' }]);
    await settle();

    answerTranscript('c-1', { found: true });
    await settle();

    expect(desktopStore.takePendingAgentRestores('d1')).toEqual([{
      sessionId: 'c-1',
      kind: 'copilot',
      command: 'gpt-4.1',
      sessionManagerId: 'sm-local',
      ownerProcessId: 'proc-ps',
      recovered: true
    }]);
    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
    expect(interruptions.interruptions).toHaveLength(0);
  });

  it('reports a legacy Copilot chat with no transcript as lost — never dropped silently', async () => {
    restoreDesktopWithAgents([{ sessionId: 'c-gone', kind: 'copilot' }]);
    await settle();

    answerTranscript('c-gone', { found: false });
    await settle();

    expect(desktopStore.takePendingAgentRestores('d1')).toHaveLength(0);
    expect(interruptions.reasonFor('c-gone')).toBe('daemon-restarted');
    expect(interruptions.interruptions[0]).toMatchObject({
      sessionIds: ['c-gone'], reason: 'daemon-restarted', what: '/copilot agent chat'
    });
    // The record is kept until the user dismisses the loss, which retires it.
    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
    interruptions.interruptions[0].retire?.('c-gone');
    expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'c-gone' });
  });

  it('keeps a legacy Copilot record whose transcript could not be read, and offers a retry', async () => {
    restoreStatus.reset();
    restoreDesktopWithAgents([{ sessionId: 'c-1', kind: 'copilot' }]);
    await settle();

    answerTranscript('c-1', { error: 'host unreachable' });
    await settle();

    expect(desktopStore.takePendingAgentRestores('d1')).toHaveLength(0);
    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
    expect(interruptions.interruptions).toHaveLength(0);
    const failure = restoreStatus.verifyFailures.find((f) => f.what === '/copilot agent chats');
    expect(failure).toMatchObject({ desktopId: 'd1', sessionManagerId: 'sm-local' });

    // Retry asks again, for the same record, and a found answer reopens it.
    mockSend.mockClear();
    restoreStatus.retryVerify(failure!.id);
    expect(sent('copilot:transcript').map((p) => p.sessionId)).toEqual(['c-1']);
    answerTranscript('c-1', { found: true });
    await settle();
    expect(desktopStore.takePendingAgentRestores('d1')).toMatchObject([{ sessionId: 'c-1', kind: 'copilot', recovered: true }]);
    expect(restoreStatus.verifyFailures.some((f) => f.what === '/copilot agent chats')).toBe(false);
  });

  it('restores an ACP chat and a Copilot chat side by side — the surfaces are independent', async () => {
    restoreDesktopWithAgents([
      { sessionId: 'a-1', kind: 'acp', command: 'opencode' },
      { sessionId: 'c-1', kind: 'copilot' }
    ]);
    await settle();

    emit('acp:sessions', { sessionManagerId: 'sm-local', sessions: [{ sessionId: 'a-1' }] });
    answerTranscript('c-1', { found: true });
    await settle();

    const restores = desktopStore.takePendingAgentRestores('d1');
    expect(restores.map((r) => r.kind).sort()).toEqual(['acp', 'copilot']);
  });

  it('verifies a recorded Claude chat against the process list — it is a process, not a journaled agent', async () => {
    restoreDesktopWithAgents([{ sessionId: 'p-1', kind: 'claude', command: 'claude' }]);
    await settle();

    expect(sent('sm:list-processes').map((p) => p.sessionManagerId)).toContain('sm-local');
    expect(sent('acp:list')).toHaveLength(0);
    expect(sent('copilot:transcript')).toHaveLength(0);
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
      sessionManagerId: 'sm-local',
      ownerProcessId: 'proc-ps'
    }]);
  });

  it('forgets a Claude chat whose process exited while the GUI was away', async () => {
    restoreDesktopWithAgents([{ sessionId: 'p-dead', kind: 'claude' }]);
    await settle();

    emit('sm:processes', {
      sessionManagerId: 'sm-local',
      processes: [{ id: 'p-dead', kind: 'pty', state: 'exited', name: 'claude' }],
      verdicts: { 'p-dead': { verdict: 'exited' } }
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
          { id: 'editor:d1', kind: 'editor', ownerProcessId: 'proc-ps', payload: { path: '/src/a.ts', draft: 'unsaved!' } },
          { id: 'viewer:d1', kind: 'viewer', payload: { path: '/docs/readme.md' } },
          { id: 'editor:broken', kind: 'editor', payload: {} }
        ]
      }]
    });

    expect(desktopStore.takePendingOverlayRestores('d1')).toEqual([
      { kind: 'editor', path: '/src/a.ts', draft: 'unsaved!', ownerProcessId: 'proc-ps' },
      { kind: 'viewer', path: '/docs/readme.md', draft: undefined }
    ]);
    // Taken once: the consuming effect reruns on every desktop change.
    expect(desktopStore.takePendingOverlayRestores('d1')).toHaveLength(0);
  });

  /**
   * B03: a draft is restored against the file it was made on — the absolute path the daemon
   * resolved, on the host it was resolved on, at the version it was based on — never against
   * what its relative `path` names under the restored session's cwd.
   */
  it('restores an editor draft with its pinned identity, and a legacy record without one', async () => {
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
        foregroundProcessId: 'proc-ps',
        processes: [{
          id: 'proc-ps', name: 'PowerShell', type: 'powershell', state: 'running',
          isForeground: true, sourceKind: 'local'
        }],
        attachments: [
          {
            id: 'editor:d1', kind: 'editor', ownerProcessId: 'proc-ps',
            payload: {
              path: 'same.txt', resolvedPath: '/home/u/a/same.txt', hostKey: 'local',
              baseVersion: 'sha256:aa', textEncoding: 'utf-16le', newline: 'crlf', draft: 'mine'
            }
          }
        ]
      }, {
        id: 'd2', name: 'Desktop 2', sortOrder: 1, isActive: false, processes: [],
        attachments: [
          { id: 'editor:d2', kind: 'editor', payload: { path: 'legacy.txt', draft: 'old draft' } }
        ]
      }]
    });

    expect(desktopStore.takePendingOverlayRestores('d1')).toEqual([{
      kind: 'editor', path: 'same.txt', draft: 'mine', ownerProcessId: 'proc-ps',
      identity: {
        resolvedPath: '/home/u/a/same.txt', hostKey: 'local', baseVersion: 'sha256:aa',
        textEncoding: 'utf-16le', newline: 'crlf', mixedNewlines: false
      }
    }]);
    const legacy = desktopStore.takePendingOverlayRestores('d2');
    expect(legacy).toHaveLength(1);
    expect(legacy[0].draft).toBe('old draft');
    expect(legacy[0].identity).toBeUndefined();
  });

  /**
   * A record missing from the live list means one of three things, and the backend's verdict
   * (SessionReconciler — the one owner of the rule) says which: on the SAME daemon the agent
   * exited; on a DIFFERENT daemon the daemon restarted and took it; with either side unknown
   * nothing is proven. A casualty is kept and reported, exactly as the inline-PTY path does —
   * not a record to forget. Forgetting it silently erased every agent chat from a desktop on each
   * daemon restart. An unverified one is kept and reported too.
   */
  describe('daemon restart', () => {
    it('keeps and reports an ACP chat lost to a daemon restart instead of forgetting it', async () => {
      mockGetSessionManager.mockReturnValue({ id: 'sm-local', daemonInstanceId: 'daemon-B' });
      restoreDesktopWithAgents([
        { sessionId: 'a-lost', kind: 'acp', command: 'opencode', daemonInstanceId: 'daemon-A' }
      ]);
      await settle();

      emit('acp:sessions', {
        sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-B', sessions: [],
        verdicts: { 'a-lost': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
      });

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

      emit('acp:sessions', {
        sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-A', sessions: [],
        verdicts: { 'a-exited': { verdict: 'exited' } }
      });

      expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'a-exited' });
      expect(interruptions.interruptions).toHaveLength(0);
    });

    it('keeps and reports as unverified a record with no daemon id — neither an exit nor a restart is proven', async () => {
      mockGetSessionManager.mockReturnValue({ id: 'sm-local', daemonInstanceId: 'daemon-B' });
      restoreDesktopWithAgents([{ sessionId: 'a-old', kind: 'acp' }]);
      await settle();

      emit('acp:sessions', {
        sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-B', sessions: [],
        verdicts: { 'a-old': { verdict: 'unverified', reason: 'the record names no daemon' } }
      });

      expect(sent('desktop:forgetAttachment')).toHaveLength(0);
      expect(desktopStore.takePendingAgentRestores('d1')).toHaveLength(0);
      expect(interruptions.reasonFor('a-old')).toBe('unverified');
      expect(interruptions.interruptions).toHaveLength(1);
      expect(interruptions.interruptions[0]).toMatchObject({
        sessionIds: ['a-old'], reason: 'unverified', what: '/acp agent chat'
      });
      // Retiring it is the user's decision, and the only path that forgets the record.
      interruptions.interruptions[0].retire?.('a-old');
      expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'a-old' });
    });

    it('applies the same split to Claude chats', async () => {
      mockGetSessionManager.mockReturnValue({ id: 'sm-local', daemonInstanceId: 'daemon-B' });
      restoreDesktopWithAgents([
        { sessionId: 'p-lost', kind: 'claude', command: 'claude', daemonInstanceId: 'daemon-A' },
        { sessionId: 'p-exited', kind: 'claude', daemonInstanceId: 'daemon-B' }
      ]);
      await settle();

      emit('sm:processes', {
        sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-B', processes: [],
        verdicts: {
          'p-lost': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' },
          'p-exited': { verdict: 'exited' }
        }
      });

      expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'p-exited' }]);
      expect(interruptions.reasonFor('p-exited')).toBeUndefined();
      // A /claude casualty is not reported as lost: the daemon keeps a pipes process's stream
      // on disk, so the chat is reopened read-only over it (process:transcript) instead. The
      // record stays until the user closes that chat.
      expect(interruptions.reasonFor('p-lost')).toBeUndefined();
      expect(desktopStore.takePendingAgentRestores('d1')).toEqual([
        { sessionId: 'p-lost', kind: 'claude', command: 'claude', sessionManagerId: 'sm-local', ownerProcessId: 'proc-ps', recovered: true }
      ]);
    });

    it('reopens ACP and Claude chats read-only when the daemon says an EXIT kept the transcript', async () => {
      // Same daemon, no restart: the agents exited. The daemon's verdict decides — the journals'
      // `transcriptKept`, the process list's `keptTranscripts` — and only one with nothing kept is
      // forgotten. No chat decides on its own exit any more.
      mockGetSessionManager.mockReturnValue({ id: 'sm-local', daemonInstanceId: 'daemon-B' });
      restoreDesktopWithAgents([
        { sessionId: 'a-done', kind: 'acp', command: 'opencode', daemonInstanceId: 'daemon-B' },
        { sessionId: 'p-done', kind: 'claude', command: 'claude', daemonInstanceId: 'daemon-B' },
        { sessionId: 'p-nothing', kind: 'claude', daemonInstanceId: 'daemon-B' }
      ]);
      await settle();

      emit('acp:sessions', {
        sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-B',
        sessions: [{ sessionId: 'a-done', exited: true, transcriptKept: true }],
        verdicts: { 'a-done': { verdict: 'exited' } }
      });
      emit('sm:processes', {
        sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-B', processes: [],
        keptTranscripts: ['p-done'],
        verdicts: { 'p-done': { verdict: 'exited' }, 'p-nothing': { verdict: 'exited' } }
      });

      expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'p-nothing' }]);
      expect(interruptions.interruptions).toHaveLength(0);
      expect(desktopStore.takePendingAgentRestores('d1')).toEqual(expect.arrayContaining([
        { sessionId: 'a-done', kind: 'acp', command: 'opencode', sessionManagerId: 'sm-local', ownerProcessId: 'proc-ps', recovered: true },
        { sessionId: 'p-done', kind: 'claude', command: 'claude', sessionManagerId: 'sm-local', ownerProcessId: 'proc-ps', recovered: true }
      ]));
    });

    it('says of an ACP chat with nothing kept that its agent ended, for a window that has it open', async () => {
      mockGetSessionManager.mockReturnValue({ id: 'sm-local', daemonInstanceId: 'daemon-B' });
      restoreDesktopWithAgents([{ sessionId: 'a-empty', kind: 'acp', daemonInstanceId: 'daemon-B' }]);
      await settle();
      emit('acp:sessions', {
        sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-B',
        sessions: [{ sessionId: 'a-empty', exited: true }], verdicts: { 'a-empty': { verdict: 'exited' } }
      });
      expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'a-empty' }]);
      expect(desktopStore.takePendingAgentRestores('d1')).toEqual([]);
      expect(desktopStore.takeEndedAgents()).toEqual(['a-empty']);
      expect(desktopStore.takeEndedAgents()).toEqual([]);
    });

    it('says which processes have a session again after the page lost its link, for the chats they own', async () => {
      restoreDesktopWithAgents([]);
      await settle();
      desktopStore.takeOwnersBack();
      mockCreateSessionManager.mockResolvedValueOnce({ sessionManagerId: 'sm-new' });

      for (const [listener] of vi.mocked(onConnectionChange).mock.calls) listener({ status: 'connected', reconnected: true });
      await settle();

      expect(desktopStore.takeOwnersBack()).toEqual([{ processId: 'proc-ps', sessionManagerId: 'sm-new' }]);
      expect(desktopStore.takeOwnersBack()).toEqual([]);
    });

    it('never opens a /claude chat read-only that may still run, and opens it live once it is found', async () => {
      // A server that crashed left it running, and the new one has not reached it: Resume would start a second CLI.
      mockGetSessionManager.mockReturnValue({ id: 'sm-local', daemonInstanceId: 'daemon-B' });
      restoreDesktopWithAgents([{ sessionId: 'p-left', kind: 'claude', command: 'claude', daemonInstanceId: 'daemon-A' }]);
      await settle();
      emit('sm:processes', {
        sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-B', processes: [],
        keptTranscripts: ['p-left'], verdicts: { 'p-left': { verdict: 'unverified' } }
      });
      expect(desktopStore.takePendingAgentRestores('d1')).toEqual([]);
      expect(interruptions.reasonFor('p-left')).toBe('unverified');
      expect(sent('desktop:forgetAttachment')).toEqual([]);

      interruptions.entryFor('p-left')!.retry!();
      await settle();
      emit('sm:processes', {
        sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-B', processes: [{ id: 'p-left', state: 'running' }],
        keptTranscripts: ['p-left'], verdicts: { 'p-left': { verdict: 'alive' } }
      });
      expect(desktopStore.takePendingAgentRestores('d1')).toEqual([expect.not.objectContaining({ recovered: true })]);
      expect(interruptions.reasonFor('p-left')).toBeUndefined();
    });

    it('reopens an ACP chat the host recovered from a previous daemon, read-only', async () => {
      // The list marks a session `recovered`: exited (its agent died with the old daemon) but
      // attachable, because the journal read its transcript back from the store. That is a
      // restore, not a loss — no banner, no forget, a pending restore flagged recovered.
      mockGetSessionManager.mockReturnValue({ id: 'sm-local', daemonInstanceId: 'daemon-B' });
      restoreDesktopWithAgents([
        { sessionId: 'a-rec', kind: 'acp', command: 'opencode', daemonInstanceId: 'daemon-A' }
      ]);
      await settle();

      emit('acp:sessions', {
        sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-B',
        sessions: [{ sessionId: 'a-rec', exited: true, recovered: true }]
      });

      expect(sent('desktop:forgetAttachment')).toHaveLength(0);
      expect(interruptions.interruptions).toHaveLength(0);
      expect(desktopStore.takePendingAgentRestores('d1')).toEqual([
        { sessionId: 'a-rec', kind: 'acp', command: 'opencode', sessionManagerId: 'sm-local', ownerProcessId: 'proc-ps', recovered: true }
      ]);
    });

    it.each(['acp'])('keeps a verified recovered %s chat across two reloads on daemon B', async (kind) => {
      mockGetSessionManager.mockReturnValue({ id: 'sm-local', daemonInstanceId: 'daemon-B' });
      for (const recordedDaemon of ['daemon-A', 'daemon-B']) {
        restoreDesktopWithAgents([
          { sessionId: 'recovered-chat', kind, daemonInstanceId: recordedDaemon }
        ]);
        await settle();
        emit(`${kind}:sessions`, {
          sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-B',
          sessions: [{ sessionId: 'recovered-chat', exited: true, recovered: true }]
        });
        expect(desktopStore.takePendingAgentRestores('d1')).toEqual([{
          sessionId: 'recovered-chat', kind, command: undefined,
          sessionManagerId: 'sm-local', ownerProcessId: 'proc-ps', recovered: true
        }]);
        expect(sent('desktop:forgetAttachment')).toHaveLength(0);
        expect(interruptions.interruptions).toHaveLength(0);
        // The first attach re-records the chat under B; the next page boots from that record.
        desktopStore.cleanup();
        desktopStore.initialize();
      }
    });

    it.each(['acp'])('keeps verified recovered %s records with no recorded daemon identity', async (kind) => {
      restoreDesktopWithAgents([{ sessionId: 'recovered-chat', kind }]);
      await settle();
      emit(`${kind}:sessions`, {
        sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-B',
        sessions: [{ sessionId: 'recovered-chat', exited: true, recovered: true }]
      });
      expect(desktopStore.takePendingAgentRestores('d1')[0]).toMatchObject({
        sessionId: 'recovered-chat', kind, recovered: true
      });
      expect(sent('desktop:forgetAttachment')).toHaveLength(0);
      expect(interruptions.interruptions).toHaveLength(0);
    });

    it('a live chat is published ahead of a recovered one — the single overlay slot opens it', async () => {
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

      // Both come back — restore no longer decides for the user which chat is reachable — but
      // live first, so an overlay that holds one chat per kind opens the live one.
      const restores = desktopStore.takePendingAgentRestores('d1');
      expect(restores.map((r) => [r.sessionId, r.recovered ?? false])).toEqual([
        ['a-live', false],
        ['a-rec', true]
      ]);
      // The recovered record is neither forgotten nor reported: it is still there next reload.
      expect(sent('desktop:forgetAttachment')).toHaveLength(0);
      expect(interruptions.interruptions).toHaveLength(0);
    });
  });

  /**
   * A record's owner is not guaranteed to be on the desktop. `LayoutService.RemoveProcess` keeps
   * the attachment rows, so closing the tab a chat came from strands a running agent: no process
   * matches `ownerProcessId`, the record is never queued, and it is unreachable on every reload.
   * The record still names a live session, so restore must still bring it back.
   */
  describe('an owner that is not on the desktop', () => {
    it('restores a chat whose owning process was removed, under the foreground process', async () => {
      emit('desktop:restored', { desktops: [{
        id: 'd1', name: 'Orphaned owner', isActive: true,
        foregroundProcessId: 'proc-ps',
        processes: [{
          id: 'proc-ps', name: 'PowerShell', type: 'powershell', state: 'running',
          isForeground: true, sourceKind: 'local'
        }],
        attachments: [{ id: 'chat', kind: 'acp', ownerProcessId: 'gone-proc', command: 'opencode' }]
      }] });
      await settle();

      expect(sent('acp:list').map((p) => p.sessionManagerId)).toContain('sm-local');
      emit('acp:sessions', { sessionManagerId: 'sm-local', sessions: [{ sessionId: 'chat', exited: false }] });
      expect(desktopStore.takePendingAgentRestores('d1')).toEqual([{
        sessionId: 'chat', kind: 'acp', command: 'opencode',
        sessionManagerId: 'sm-local', ownerProcessId: 'proc-ps'
      }]);
    });

    it('restores a chat owned by a PTY tile through the tile\'s own session', async () => {
      mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-tile' });
      emit('desktop:restored', { desktops: [{
        id: 'd1', name: 'PTY owner', isActive: true,
        foregroundProcessId: 'pty-1',
        processes: [{
          id: 'pty-1', name: 'Terminal', type: 'pty', state: 'running',
          isForeground: true, daemonProcessId: 'daemon-pty', args: []
        }],
        attachments: [{ id: 'chat', kind: 'acp', ownerProcessId: 'pty-1', command: 'opencode' }]
      }] });
      await settle();

      expect(sent('acp:list').map((p) => p.sessionManagerId)).toContain('sm-tile');
      emit('acp:sessions', { sessionManagerId: 'sm-tile', sessions: [{ sessionId: 'chat', exited: false }] });
      expect(desktopStore.takePendingAgentRestores('d1')).toEqual([{
        sessionId: 'chat', kind: 'acp', command: 'opencode',
        sessionManagerId: 'sm-tile', ownerProcessId: 'pty-1'
      }]);
    });
  });

  /**
   * When no process can connect, nothing can verify or reattach a recorded chat. `RemoveProcess`
   * keeps the attachment rows, so a desktop can be left with none at all, and a legacy PTY tile
   * (no daemon process to verify, no args to spawn) is an inert anchor rather than an owner. The
   * record still names a session that may well be running on the daemon; dropping it silently is
   * the one outcome restore must never produce, so it is reported to interruptions instead.
   */
  describe('a desktop with no process that can restore agents', () => {
    it('reports a chat stranded on a desktop with no processes', async () => {
      emit('desktop:restored', { desktops: [{
        id: 'd1', name: 'Empty', isActive: true, foregroundProcessId: null,
        processes: [],
        attachments: [{ id: 'chat', kind: 'acp', ownerProcessId: 'gone-proc', command: 'opencode' }]
      }] });
      await settle();

      expect(sent('acp:list')).toHaveLength(0);
      expect(interruptions.interruptions).toHaveLength(1);
      expect(interruptions.interruptions[0].sessionIds).toEqual(['chat']);
    });

    it('reports a chat whose legacy PTY-tile anchor cannot restore agents', async () => {
      emit('desktop:restored', { desktops: [{
        id: 'd1', name: 'Legacy tile', isActive: true, foregroundProcessId: 'tile',
        processes: [{
          id: 'tile', name: 'Terminal', type: 'pty', state: 'detached',
          isForeground: true, command: 'bash', args: null
        }],
        attachments: [{ id: 'chat', kind: 'acp', ownerProcessId: 'tile', command: 'opencode' }]
      }] });
      await settle();

      expect(interruptions.interruptions).toHaveLength(1);
      expect(interruptions.interruptions[0].sessionIds).toEqual(['chat']);
    });
  });

  it('a lost legacy Copilot chat does not touch the live ACP one beside it', async () => {
    restoreDesktopWithAgents([
      { sessionId: 'a-1', kind: 'acp' },
      { sessionId: 'c-dead', kind: 'copilot', daemonInstanceId: 'daemon-A' }
    ]);
    await settle();

    emit('acp:sessions', { sessionManagerId: 'sm-local', sessions: [{ sessionId: 'a-1' }] });
    answerTranscript('c-dead', { found: false });
    await settle();

    expect(interruptions.reasonFor('c-dead')).toBe('daemon-restarted');
    expect(interruptions.reasonFor('a-1')).toBeUndefined();
    const restores = desktopStore.takePendingAgentRestores('d1');
    expect(restores.map((r) => r.kind)).toEqual(['acp']);
  });

  /**
   * Every surviving chat comes back, not just the newest of its kind. The others used to stay
   * recorded and running with no way back to them — the restore side decided, by omission, that
   * the user could not reach them.
   */
  describe('several chats of one kind on one desktop', () => {
    it('publishes both ACP chats, newest first, each naming its owning process', async () => {
      restoreDesktopWithAgents([
        { sessionId: 'a-old', kind: 'acp', command: 'opencode' },
        { sessionId: 'a-new', kind: 'acp', command: 'gemini' }
      ]);
      await settle();

      // One list for the kind, not one per chat.
      expect(sent('acp:list')).toHaveLength(1);
      emit('acp:sessions', {
        sessionManagerId: 'sm-local',
        sessions: [{ sessionId: 'a-old' }, { sessionId: 'a-new' }]
      });

      expect(desktopStore.takePendingAgentRestores('d1')).toEqual([
        { sessionId: 'a-new', kind: 'acp', command: 'gemini', sessionManagerId: 'sm-local', ownerProcessId: 'proc-ps' },
        { sessionId: 'a-old', kind: 'acp', command: 'opencode', sessionManagerId: 'sm-local', ownerProcessId: 'proc-ps' }
      ]);
      expect(sent('desktop:forgetAttachment')).toHaveLength(0);
    });

    it('brings both chats of a console with two machines back in it, each on the machine it runs on', async () => {
      mockCreateSessionManager.mockReset().mockImplementation(async (...args: any[]) =>
        ({ sessionManagerId: args[3] === 'right' ? 'sm-right' : 'sm-left' }));
      emit('desktop:restored', { desktops: [{
        id: 'd1', name: 'Two machines', isActive: true,
        processes: [
          { id: 'left', name: 'Remote', type: 'powershell', role: 'cli', sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu', isForeground: true,
            console: { hosts: [{ hostKey: 'Ubuntu', number: 1 }, { hostKey: 'local', number: 2, processId: 'right' }], target: 'Ubuntu', shell: 'pwsh' } },
          { id: 'right', name: 'Local', type: 'powershell', role: 'machine-shell', sourceKind: 'local', isForeground: false }
        ],
        attachments: [
          { id: 'chat-left', kind: 'acp', ownerProcessId: 'left', command: 'opencode' },
          { id: 'chat-right', kind: 'acp', ownerProcessId: 'right', command: 'gemini' }
        ]
      }] });
      await settle();

      expect(sent('acp:list').map((p) => p.sessionManagerId).sort()).toEqual(['sm-left', 'sm-right']);
      emit('acp:sessions', { sessionManagerId: 'sm-left', sessions: [{ sessionId: 'chat-left' }] });
      emit('acp:sessions', { sessionManagerId: 'sm-right', sessions: [{ sessionId: 'chat-right' }] });

      const restores = desktopStore.takePendingAgentRestores('d1') as Array<{
        sessionId: string; sessionManagerId: string; ownerProcessId?: string;
      }>;
      expect(restores.map((r) => [r.sessionId, r.ownerProcessId, r.sessionManagerId]).sort()).toEqual([
        ['chat-left', 'left', 'sm-left'],
        ['chat-right', 'left', 'sm-right']
      ]);
    });

    it('still forgets the dead one of two and publishes the survivor', async () => {
      restoreDesktopWithAgents([
        { sessionId: 'a-dead', kind: 'acp', daemonInstanceId: 'daemon-A' },
        { sessionId: 'a-live', kind: 'acp', daemonInstanceId: 'daemon-A' }
      ]);
      await settle();

      emit('acp:sessions', {
        sessionManagerId: 'sm-local', daemonInstanceId: 'daemon-A', sessions: [{ sessionId: 'a-live' }],
        verdicts: { 'a-dead': { verdict: 'exited' }, 'a-live': { verdict: 'alive' } }
      });

      expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'a-dead' }]);
      expect(desktopStore.takePendingAgentRestores('d1').map((r) => r.sessionId)).toEqual(['a-live']);
    });
  });
});
