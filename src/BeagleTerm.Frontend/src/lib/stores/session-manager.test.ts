import { describe, it, expect, vi, beforeEach } from 'vitest';

const { handlers, mockSend, connectionListeners, brokenFlush } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  connectionListeners: new Set<(change: unknown) => void>(),
  /** While set, every flush throws — what a page effect that throws outside any boundary does. */
  brokenFlush: { on: false }
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn((handler: (change: unknown) => void) => {
    connectionListeners.add(handler);
    return () => connectionListeners.delete(handler);
  })
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return {
    ...actual,
    flushSync: (fn?: () => void) => {
      const r = fn?.();
      if (brokenFlush.on) throw new Error('effect_failed: an effect threw during the flush');
      return r;
    }
  };
});

function emit(type: string, payload: unknown) {
  const set = handlers.get(type);
  if (set) set.forEach((h) => h(payload));
}

import { heardDisconnect, resetHeardDisconnects } from './user-open';
import { notificationStore } from './notifications.svelte';
import { sessionManagerStore, EPHEMERAL_SESSION } from './session-manager.svelte';
import { connectionKeyFromUri, resetLearnedConnectionKeys } from '$lib/utils/connection';
import { parseCommandFailure } from '$lib/types/session-models';

describe('sessionManagerStore', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    sessionManagerStore.cleanup();
    sessionManagerStore.initialize();
  });

  describe("the backend's connection key for a URI", () => {
    beforeEach(() => resetLearnedConnectionKeys());

    it('is learned from connect progress, so a tile still connecting is keyed as its state is', () => {
      emit('sm:connecting', { correlationId: 'c1', stage: 'bridge:connect', message: '…',
        connectionKey: 'u@h:22', connectionUri: 'workspace://u@h' });
      expect(connectionKeyFromUri('workspace://u@h')).toBe('u@h:22');
    });

    it('is learned from a failed connect, so the failed tile can be found', () => {
      emit('sm:error', { correlationId: 'c2', error: 'refused',
        connectionKey: 'me@box:22', connectionUri: 'workspace://box' });
      expect(connectionKeyFromUri('workspace://box')).toBe('me@box:22');
    });

    it('is learned from the connect reply', async () => {
      const promise = sessionManagerStore.createSessionManager('ssh', 'workspace://z@q', undefined, EPHEMERAL_SESSION);
      const [, payload] = mockSend.mock.calls[0];
      emit('sm:connected', { correlationId: payload.correlationId, sessionManagerId: 'sm-k',
        connectionKey: 'z@q:22', cwd: '/', env: {}, shell: 'pwsh' });
      await promise;
      expect(connectionKeyFromUri('workspace://z@q')).toBe('z@q:22');
    });
  });

  describe('createSessionManager', () => {
    // A connected manager is connected whatever the page then fails to draw: rejecting here made
    // the caller treat it as a failed connect and never open the session it had just been given.
    it('resolves with the manager when drawing the connect throws', async () => {
      const promise = sessionManagerStore.createSessionManager('ssh', 'workspace://d@e', undefined, EPHEMERAL_SESSION);
      const [, payload] = mockSend.mock.calls[0];
      brokenFlush.on = true;
      try {
        emit('sm:connected', { correlationId: payload.correlationId, sessionManagerId: 'sm-draw',
          cwd: '/', env: {}, shell: 'pwsh' });
        await expect(promise).resolves.toMatchObject({ sessionManagerId: 'sm-draw' });
      } finally {
        brokenFlush.on = false;
      }
      expect(sessionManagerStore.getSessionManager('sm-draw')).toBeTruthy();
    });

    // These two never answer the connect. Its 45s silence deadline is a real timer, so the
    // rejection used to land unhandled in whichever file the reused vitest worker ran 45s later
    // (two "Unhandled Rejection: sm:connect: no reply" errors, every test green, exit 1).
    it('sends sm:connect with kind, uri, and correlationId', () => {
      sessionManagerStore.createSessionManager('ssh', 'ssh://user@host:22', undefined, EPHEMERAL_SESSION)
        .catch(() => {});

      expect(mockSend).toHaveBeenCalledOnce();
      const [type, payload] = mockSend.mock.calls[0];
      expect(type).toBe('sm:connect');
      expect(payload.connectionKind).toBe('ssh');
      expect(payload.connectionUri).toBe('ssh://user@host:22');
      expect(payload.correlationId).toEqual(expect.any(String));
    });

    it('sends sm:connect with optional requestedCwd', () => {
      sessionManagerStore.createSessionManager('wsl', 'wsl://Ubuntu', '/home/user', EPHEMERAL_SESSION)
        .catch(() => {});

      const [, payload] = mockSend.mock.calls[0];
      expect(payload.requestedCwd).toBe('/home/user');
    });

    it('sends no profileId for a connect that names none', () => {
      sessionManagerStore.createSessionManager('ssh', 'workspace://u@h', undefined, EPHEMERAL_SESSION)
        .catch(() => {});
      expect(mockSend.mock.calls[0][1]).not.toHaveProperty('profileId');
    });

    it('names the disconnects the window heard of only when the user asked for the connect', () => {
      heardDisconnect('u@h:22', 'press-1');
      sessionManagerStore.createSessionManager('ssh', 'workspace://u@h', undefined, EPHEMERAL_SESSION).catch(() => {});
      sessionManagerStore.createSessionManager('ssh', 'workspace://u@h', undefined, EPHEMERAL_SESSION, { byUser: true }).catch(() => {});
      resetHeardDisconnects();
      expect(mockSend.mock.calls[0][1]).not.toHaveProperty('userOpened');
      expect(mockSend.mock.calls[1][1].userOpened).toEqual({ seenDisconnects: ['press-1'] });
    });

    it('carries a saved profile id to the backend and onto the manager it connects', async () => {
      // The backend serves the connect from the PROFILE (auth method, key files, alias); the URI
      // alone is a summary that carries none of it.
      const promise = sessionManagerStore.createSessionManager(
        'ssh', 'workspace://deploy@build:22', undefined, EPHEMERAL_SESSION, { profileId: 'prof-1' });

      const [type, payload] = mockSend.mock.calls[0];
      expect(type).toBe('sm:connect');
      expect(payload.profileId).toBe('prof-1');

      emit('sm:connected', {
        correlationId: payload.correlationId,
        sessionManagerId: 'sm-prof',
        cwd: '/home/deploy',
        env: {},
        shell: 'pwsh'
      });
      await promise;
      expect(sessionManagerStore.getSessionManager('sm-prof')?.profileId).toBe('prof-1');
    });

    it('returns a promise that resolves on sm:connected', async () => {
      const promise = sessionManagerStore.createSessionManager('local', null, undefined, EPHEMERAL_SESSION);

      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('sm:connected', {
        correlationId,
        sessionManagerId: 'sm-1',
        cwd: '/home/user',
        env: { HOME: '/home/user' },
        shell: '/bin/bash'
      });

      const result = await promise;
      expect(result.sessionManagerId).toBe('sm-1');
      expect(result.warning).toBeUndefined();
    });

    it('stores the session manager proxy in the store on sm:connected', async () => {
      const promise = sessionManagerStore.createSessionManager('ssh', 'ssh://user@host:22', undefined, EPHEMERAL_SESSION);

      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('sm:connected', {
        correlationId,
        sessionManagerId: 'sm-1',
        cwd: '/home/user',
        env: { HOME: '/home/user' },
        shell: '/bin/bash'
      });

      await promise;

      const sm = sessionManagerStore.getSessionManager('sm-1');
      expect(sm).toBeDefined();
      expect(sm!.connectionKind).toBe('ssh');
      expect(sm!.connectionUri).toBe('ssh://user@host:22');
      expect(sm!.cwd).toBe('/home/user');
      expect(sm!.env).toEqual({ HOME: '/home/user' });
      expect(sm!.shellPath).toBe('/bin/bash');
      expect(sm!.state).toBe('connected');
    });
  });

  /**
   * A connect used to be the one request that could never fail: its Promise had no rejection path
   * at all, so a lost `sm:connected` left the caller awaiting a session forever and the UI stuck
   * on "connecting". These cover the three ways it can now end.
   */
  describe('a PowerShell remoting session', () => {
    const LOSS = 'the PowerShell session on srv01 was lost and a NEW one was opened';
    const limit = { grantedSeconds: 3600, askedSeconds: 86400, capped: true, sentence: 'srv01 keeps this session for 1 hour after a lost connection.' };

    function connect(smId: string, psRemote: unknown) {
      const promise = sessionManagerStore.createSessionManager('psremote', 'psremote://srv01', undefined, EPHEMERAL_SESSION);
      const [, payload] = mockSend.mock.calls.at(-1)!;
      emit('sm:connected', { correlationId: payload.correlationId, sessionManagerId: smId, cwd: '~', env: {}, shell: '5.1',
        connectionKey: 'psremote:wsman:me@srv01:5985', psRemote });
      return promise;
    }

    it('says a session that could not be picked up again, every time', async () => {
      const toast = vi.spyOn(notificationStore, 'showToast');
      await connect('ps-1', { lost: LOSS, idleLimit: null });
      emit('connection:stateChanged', { connectionKey: 'psremote:wsman:me@srv01:5985', sessionId: 'ps-1', state: 'connected', loss: LOSS });
      const said = toast.mock.calls.filter((c) => c[0] === 'Remote session was replaced');
      expect(said).toHaveLength(2);
      expect(said[0][1]).toContain('a NEW one was opened');
      expect(said[1][3]).toMatchObject({ origin: { sessionManagerId: 'ps-1' } });
      toast.mockRestore();
    });

    it('says a host that keeps sessions for less than asked once, and keeps the limit on the manager', async () => {
      const toast = vi.spyOn(notificationStore, 'showToast');
      await connect('ps-2', { lost: null, idleLimit: limit });
      await connect('ps-3', { lost: null, idleLimit: limit });
      expect(toast.mock.calls.filter((c) => c[0] === 'Remote session limit')).toHaveLength(1);
      expect(sessionManagerStore.getSessionManager('ps-3')?.remoteIdleLimit).toEqual(limit);
      toast.mockRestore();
    });

    it('says nothing about a session that came back whole', async () => {
      const toast = vi.spyOn(notificationStore, 'showToast');
      await connect('ps-4', { lost: null, idleLimit: { ...limit, capped: false } });
      emit('connection:stateChanged', { connectionKey: 'psremote:wsman:me@srv01:5985', sessionId: 'ps-4', state: 'connected', loss: null });
      expect(toast).not.toHaveBeenCalled();
      toast.mockRestore();
    });
  });

  describe('createSessionManager failure paths', () => {
    it('rejects on sm:error rather than hanging', async () => {
      const promise = sessionManagerStore.createSessionManager('ssh', 'ssh://user@host:22', undefined, EPHEMERAL_SESSION);
      const correlationId = mockSend.mock.calls[0][1].correlationId;

      emit('sm:error', { correlationId, error: 'Host key verification failed' });

      await expect(promise).rejects.toThrow('Host key verification failed');
      expect(sessionManagerStore.connectingMessage).toBeNull();
    });

    it('rejects when the backend goes silent', async () => {
      vi.useFakeTimers();
      try {
        const promise = sessionManagerStore.createSessionManager('ssh', 'ssh://user@host:22', undefined, EPHEMERAL_SESSION);
        const rejects = expect(promise).rejects.toThrow(/no reply and no progress/);
        await vi.advanceTimersByTimeAsync(60_000);
        await rejects;
      } finally {
        vi.useRealTimers();
      }
    });

    /**
     * A slow connect is not a dead one. SSH alone allows 120s, so the deadline has to budget
     * silence and be restarted by each stage the backend reports.
     */
    it('survives a connect far longer than the silence budget while stages keep arriving', async () => {
      vi.useFakeTimers();
      try {
        const promise = sessionManagerStore.createSessionManager('ssh', 'ssh://user@host:22', undefined, EPHEMERAL_SESSION);
        const correlationId = mockSend.mock.calls[0][1].correlationId;

        for (let i = 0; i < 6; i += 1) {
          await vi.advanceTimersByTimeAsync(40_000);
          emit('sm:connecting', { correlationId, stage: 'handshake', message: `stage ${i}` });
        }

        emit('sm:connected', {
          correlationId,
          sessionManagerId: 'sm-slow',
          cwd: '/home/user',
          env: {},
          shell: '/bin/bash'
        });

        await expect(promise).resolves.toMatchObject({ sessionManagerId: 'sm-slow' });
      } finally {
        vi.useRealTimers();
      }
    });

    it('ignores a reply that belongs to a different connect', async () => {
      const first = sessionManagerStore.createSessionManager('ssh', 'ssh://a', undefined, EPHEMERAL_SESSION);
      const firstId = mockSend.mock.calls[0][1].correlationId;
      const second = sessionManagerStore.createSessionManager('wsl', 'wsl://Ubuntu', undefined, EPHEMERAL_SESSION);
      const secondId = mockSend.mock.calls[1][1].correlationId;

      emit('sm:error', { correlationId: secondId, error: 'distro not found' });
      await expect(second).rejects.toThrow('distro not found');

      emit('sm:connected', {
        correlationId: firstId,
        sessionManagerId: 'sm-a',
        cwd: '/',
        env: {},
        shell: '/bin/sh'
      });
      await expect(first).resolves.toMatchObject({ sessionManagerId: 'sm-a' });
      expect(sessionManagerStore.getSessionManager('sm-a')!.connectionKind).toBe('ssh');
    });

    /**
     * A failed connect used to wipe the WHOLE `connectingByCorrelation` map — the only thing that
     * can still be waiting on an id-less entry was believed to be a connect that has not failed,
     * but a second, still-in-flight connect is exactly that, and it lost its progress text the
     * instant the unrelated one failed.
     */
    it('a failed connect clears only its own progress entry, not every in-flight connect', async () => {
      const failing = sessionManagerStore.createSessionManager('ssh', 'ssh://a', undefined, EPHEMERAL_SESSION);
      const failingId = mockSend.mock.calls[0][1].correlationId;
      const surviving = sessionManagerStore.createSessionManager('wsl', 'wsl://Ubuntu', undefined, EPHEMERAL_SESSION);
      const survivingId = mockSend.mock.calls[1][1].correlationId;

      emit('sm:connecting', { correlationId: survivingId, stage: 'handshake', message: 'connecting to Ubuntu' });
      emit('sm:error', { correlationId: failingId, error: 'auth failed' });

      await expect(failing).rejects.toThrow('auth failed');
      // Only one connect is in flight now, so this is unambiguous — and it must still be there.
      expect(sessionManagerStore.connectingMessage).toBe('connecting to Ubuntu');

      emit('sm:connected', {
        correlationId: survivingId, sessionManagerId: 'sm-ubuntu', cwd: '/', env: {}, shell: '/bin/bash'
      });
      await expect(surviving).resolves.toMatchObject({ sessionManagerId: 'sm-ubuntu' });
    });
  });

  describe('sm:connected message', () => {
    it('updates store with sessionManagerId, cwd, env, shell', async () => {
      const promise = sessionManagerStore.createSessionManager('wsl', 'wsl://Ubuntu', undefined, EPHEMERAL_SESSION);
      const correlationId = mockSend.mock.calls[0][1].correlationId;

      emit('sm:connected', {
        correlationId,
        sessionManagerId: 'sm-wsl',
        cwd: '/home/wsluser',
        env: { SHELL: '/bin/zsh', USER: 'wsluser' },
        shell: '/bin/zsh'
      });

      await promise;

      const sm = sessionManagerStore.getSessionManager('sm-wsl');
      expect(sm).toBeDefined();
      expect(sm!.id).toBe('sm-wsl');
      expect(sm!.cwd).toBe('/home/wsluser');
      expect(sm!.env).toEqual({ SHELL: '/bin/zsh', USER: 'wsluser' });
      expect(sm!.shellPath).toBe('/bin/zsh');
    });

    it('surfaces warning to caller when present', async () => {
      const promise = sessionManagerStore.createSessionManager('ssh', 'ssh://user@host:22', undefined, EPHEMERAL_SESSION);
      const correlationId = mockSend.mock.calls[0][1].correlationId;

      emit('sm:connected', {
        correlationId,
        sessionManagerId: 'sm-warn',
        cwd: '/work',
        env: {},
        shell: '/bin/sh',
        warning: 'Requested cwd not found, using /work'
      });

      const result = await promise;
      expect(result.warning).toBe('Requested cwd not found, using /work');
    });
  });

  describe('sm:state-changed message', () => {
    async function setupConnectedSm(id: string): Promise<void> {
      const promise = sessionManagerStore.createSessionManager('ssh', 'ssh://user@host:22', undefined, EPHEMERAL_SESSION);
      const correlationId = mockSend.mock.calls[mockSend.mock.calls.length - 1][1].correlationId;
      emit('sm:connected', {
        correlationId,
        sessionManagerId: id,
        cwd: '/home/user',
        env: {},
        shell: '/bin/bash'
      });
      await promise;
    }

    it('updates connection state to reconnecting with attempt', async () => {
      await setupConnectedSm('sm-1');

      emit('sm:state-changed', {
        sessionManagerId: 'sm-1',
        state: 'reconnecting',
        attempt: 2
      });

      const sm = sessionManagerStore.getSessionManager('sm-1');
      expect(sm!.state).toBe('reconnecting');
    });

    it('updates connection state to disconnected', async () => {
      await setupConnectedSm('sm-1');

      emit('sm:state-changed', {
        sessionManagerId: 'sm-1',
        state: 'disconnected'
      });

      expect(sessionManagerStore.getSessionManager('sm-1')!.state).toBe('disconnected');
    });

    it('updates connection state to failed', async () => {
      await setupConnectedSm('sm-1');

      emit('sm:state-changed', {
        sessionManagerId: 'sm-1',
        state: 'failed'
      });

      expect(sessionManagerStore.getSessionManager('sm-1')!.state).toBe('failed');
    });

    it('updates connection state back to connected', async () => {
      await setupConnectedSm('sm-1');

      emit('sm:state-changed', { sessionManagerId: 'sm-1', state: 'disconnected' });
      emit('sm:state-changed', { sessionManagerId: 'sm-1', state: 'connected' });

      expect(sessionManagerStore.getSessionManager('sm-1')!.state).toBe('connected');
    });

    it("follows one session's own link, which the server reports by session", async () => {
      await setupConnectedSm('sm-1');

      emit('connection:stateChanged', { connectionKey: 'psremote:ops@srv01', sessionId: 'sm-1', state: 'failed', error: 'x' });
      expect(sessionManagerStore.getSessionManager('sm-1')!.state).toBe('failed');

      emit('connection:stateChanged', { connectionKey: 'psremote:ops@srv01', sessionId: 'sm-1', state: 'connected' });
      expect(sessionManagerStore.getSessionManager('sm-1')!.state).toBe('connected');

      // A host's state names no session: sm:state-changed carries it to each one.
      emit('connection:stateChanged', { connectionKey: 'user@host:22', state: 'failed' });
      expect(sessionManagerStore.getSessionManager('sm-1')!.state).toBe('connected');
    });

    it('ignores state changes for unknown session managers', () => {
      emit('sm:state-changed', {
        sessionManagerId: 'unknown',
        state: 'failed'
      });

      expect(sessionManagerStore.getSessionManager('unknown')).toBeUndefined();
    });
  });

  describe('sm:complete message', () => {
    // Backend sends sessionId (= sessionManagerId) via DESIGN-1a CorrelationTuple injection.
    // The payload field is `sessionId`, NOT `sessionManagerId`.
    it('updates cwd when payload uses sessionId field', async () => {
      const promise = sessionManagerStore.createSessionManager('local', null, undefined, EPHEMERAL_SESSION);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('sm:connected', {
        correlationId,
        sessionManagerId: 'sm-local',
        cwd: '/home/user',
        env: {},
        shell: '/bin/bash'
      });
      await promise;

      emit('sm:complete', {
        sessionId: 'sm-local',
        executionId: 'exec-1',
        exitCode: 0,
        cwd: '/home/user/projects'
      });

      expect(sessionManagerStore.getSessionManager('sm-local')!.cwd).toBe('/home/user/projects');
    });

    it('does not update cwd when cwd is absent in payload', async () => {
      const promise = sessionManagerStore.createSessionManager('local', null, undefined, EPHEMERAL_SESSION);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('sm:connected', {
        correlationId,
        sessionManagerId: 'sm-local',
        cwd: '/home/user',
        env: {},
        shell: '/bin/bash'
      });
      await promise;

      emit('sm:complete', {
        sessionId: 'sm-local',
        executionId: 'exec-1',
        exitCode: 0
      });

      expect(sessionManagerStore.getSessionManager('sm-local')!.cwd).toBe('/home/user');
    });

    it('ignores complete payload that uses old sessionManagerId field (no update)', async () => {
      // Regression guard: if backend ever sends sessionManagerId instead of sessionId,
      // nothing should crash and no update should occur.
      const promise = sessionManagerStore.createSessionManager('local', null, undefined, EPHEMERAL_SESSION);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('sm:connected', {
        correlationId,
        sessionManagerId: 'sm-local',
        cwd: '/home/user',
        env: {},
        shell: '/bin/bash'
      });
      await promise;

      emit('sm:complete', {
        sessionManagerId: 'sm-local', // wrong field — backend sends sessionId
        executionId: 'exec-1',
        exitCode: 0,
        cwd: '/should-not-update'
      } as never);

      // CWD must remain unchanged because the handler reads payload.sessionId (undefined here)
      expect(sessionManagerStore.getSessionManager('sm-local')!.cwd).toBe('/home/user');
    });

    it('ignores complete for unknown session managers', () => {
      emit('sm:complete', {
        sessionId: 'unknown',
        executionId: 'exec-1',
        exitCode: 0,
        cwd: '/work'
      });

      expect(sessionManagerStore.getSessionManager('unknown')).toBeUndefined();
    });

    it('updates cwd independently for two session managers', async () => {
      const p1 = sessionManagerStore.createSessionManager('ssh', 'ssh://a', undefined, EPHEMERAL_SESSION);
      const cid1 = mockSend.mock.calls[0][1].correlationId;
      const p2 = sessionManagerStore.createSessionManager('wsl', 'wsl://Ubuntu', undefined, EPHEMERAL_SESSION);
      const cid2 = mockSend.mock.calls[1][1].correlationId;

      emit('sm:connected', { correlationId: cid1, sessionManagerId: 'sm-1', cwd: '/home/host1', env: {}, shell: '/bin/bash' });
      emit('sm:connected', { correlationId: cid2, sessionManagerId: 'sm-2', cwd: '/home/wsl', env: {}, shell: '/bin/bash' });
      await Promise.all([p1, p2]);

      emit('sm:complete', { sessionId: 'sm-1', executionId: 'e1', exitCode: 0, cwd: '/home/host1/projects' });

      expect(sessionManagerStore.getSessionManager('sm-1')!.cwd).toBe('/home/host1/projects');
      expect(sessionManagerStore.getSessionManager('sm-2')!.cwd).toBe('/home/wsl');
    });
  });

  // The command bar's failed state is the daemon's verdict (CommandFailureVerdict), held per session manager for the
  // most recent command and cleared when the next one starts.
  describe('failed command', () => {
    async function connected(id: string, cwd: string) {
      const promise = sessionManagerStore.createSessionManager('local', null, undefined, EPHEMERAL_SESSION);
      const correlationId = mockSend.mock.calls.at(-1)![1].correlationId;
      emit('sm:connected', { correlationId, sessionManagerId: id, cwd, env: {}, shell: '/bin/bash' });
      await promise;
    }
    const failure = (id: string) => sessionManagerStore.getSessionManager(id)!.lastFailure;
    const agnt = '/home/dev/work/core/agnt';

    it('marks the session when a cd failed, and clears it when the next command starts', async () => {
      await connected('sm-cd', agnt);
      emit('sm:exec:started', { sessionId: 'sm-cd', executionId: 'e1' });
      emit('sm:complete', {
        sessionId: 'sm-cd', executionId: 'e1', exitCode: 1, cwd: agnt,
        commandFailure: { kind: 'folder-change', command: 'cd', cwd: agnt, exitCode: 1 }
      });
      expect(failure('sm-cd')).toEqual({ kind: 'folder-change', executionId: 'e1', command: 'cd', cwd: agnt, exitCode: 1 });

      emit('sm:exec:started', { sessionId: 'sm-cd', executionId: 'e2' });
      expect(failure('sm-cd')).toBeUndefined();
      emit('sm:complete', { sessionId: 'sm-cd', executionId: 'e2', exitCode: 0, cwd: '/home/dev/work/personal/story', commandFailure: null });
      expect(failure('sm-cd')).toBeUndefined();
      expect(sessionManagerStore.getSessionManager('sm-cd')!.cwd).toBe('/home/dev/work/personal/story');
    });

    it('marks any failed command with its exit code; a cancelled one (no verdict) is not a failure', async () => {
      await connected('sm-f', '/home/dev');
      emit('sm:exec:started', { sessionId: 'sm-f', executionId: 'e1' });
      emit('sm:complete', { sessionId: 'sm-f', executionId: 'e1', exitCode: 2, cwd: '/home/dev', commandFailure: { kind: 'failed', exitCode: 2 } });
      expect(failure('sm-f')).toEqual({ kind: 'failed', executionId: 'e1', exitCode: 2 });

      emit('sm:exec:started', { sessionId: 'sm-f', executionId: 'e2' });
      emit('sm:complete', { sessionId: 'sm-f', executionId: 'e2', exitCode: -1, cancelled: true, cwd: '/home/dev', commandFailure: null });
      expect(failure('sm-f')).toBeUndefined();
    });

    it('a command routed to a terminal is a start too', async () => {
      await connected('sm-r', '/home/dev');
      emit('sm:exec:started', { sessionId: 'sm-r', executionId: 'e1' });
      emit('sm:complete', { sessionId: 'sm-r', executionId: 'e1', exitCode: 1, cwd: '/home/dev', commandFailure: { kind: 'failed', exitCode: 1 } });
      expect(failure('sm-r')).toBeDefined();
      emit('sm:exec:routed', { sessionId: 'sm-r', route: 'pty', clientExecutionId: 'pending-1' });
      expect(failure('sm-r')).toBeUndefined();
    });

    it('a completion that beats its own start keeps its failure; an earlier command\'s late failure is not the bar\'s', async () => {
      await connected('sm-o', '/home/dev');
      // e1 completes before its sm:exec:started reaches the page.
      emit('sm:complete', { sessionId: 'sm-o', executionId: 'e1', exitCode: 1, cwd: '/home/dev', commandFailure: { kind: 'failed', exitCode: 1 } });
      emit('sm:exec:started', { sessionId: 'sm-o', executionId: 'e1' });
      expect(failure('sm-o')?.executionId).toBe('e1');

      // e2 runs; e3 is typed and acknowledged while e2 still runs; e2 then fails late.
      emit('sm:exec:started', { sessionId: 'sm-o', executionId: 'e2' });
      emit('sm:exec:started', { sessionId: 'sm-o', executionId: 'e3' });
      emit('sm:complete', { sessionId: 'sm-o', executionId: 'e2', exitCode: 1, cwd: '/home/dev', commandFailure: { kind: 'failed', exitCode: 1 } });
      expect(failure('sm-o')).toBeUndefined();
      emit('sm:complete', { sessionId: 'sm-o', executionId: 'e3', exitCode: 3, cwd: '/home/dev', commandFailure: { kind: 'failed', exitCode: 3 } });
      expect(failure('sm-o')).toEqual({ kind: 'failed', executionId: 'e3', exitCode: 3 });
    });

    it('a cleared error is hidden, not forgotten; the same report keeps it cleared and a new one shows', async () => {
      await connected('sm-c', '/home/dev');
      expect(sessionManagerStore.clearFailureMessage('sm-c')).toBe(false);
      const fail = (executionId: string) =>
        emit('sm:complete', { sessionId: 'sm-c', executionId, exitCode: 1, cwd: '/home/dev', commandFailure: { kind: 'folder-change', command: 'cd', cwd: '/home/dev', exitCode: 1 } });
      const cleared = () => sessionManagerStore.getSessionManager('sm-c')!.lastFailureCleared;
      emit('sm:exec:started', { sessionId: 'sm-c', executionId: 'e1' });
      fail('e1');
      expect(sessionManagerStore.clearFailureMessage('sm-c')).toBe(true);
      // A program started now still asks first: the verdict is what that question reads.
      expect(failure('sm-c')?.kind).toBe('folder-change');
      expect(cleared()).toBe(true);
      expect(sessionManagerStore.clearFailureMessage('sm-c')).toBe(false);
      fail('e1');
      expect(cleared()).toBe(true);

      emit('sm:exec:started', { sessionId: 'sm-c', executionId: 'e2' });
      expect(cleared()).toBeUndefined();
      fail('e2');
      expect(failure('sm-c')?.executionId).toBe('e2');
      expect(cleared()).toBeUndefined();
    });

    it('reads nothing into a malformed field', () => {
      expect(parseCommandFailure(undefined, 'e')).toBeUndefined();
      expect(parseCommandFailure({ kind: 'other' }, 'e')).toBeUndefined();
      expect(parseCommandFailure({ kind: 'failed', exitCode: 2 }, '')).toBeUndefined();
      // A folder change without its folder is still a failure, said plainly.
      expect(parseCommandFailure({ kind: 'folder-change', exitCode: 1 }, 'e')).toEqual({ kind: 'failed', executionId: 'e', exitCode: 1 });
    });
  });

  // B1: the daemon's repository identity rides the connect reply and every completion, with the
  // session's command sequence; an older delivery never overwrites a newer one.
  describe('repository identity', () => {
    const appRepo = { state: 'repo', root: '/w/app', mainRoot: '/w/app', branch: 'main', isLinkedWorktree: false, originUrl: 'github.com/Acme/App' };
    const docsRepo = { state: 'repo', root: '/w/docs', mainRoot: '/w/docs', branch: 'trunk', isLinkedWorktree: false };

    async function connect(repoSeq = 0) {
      const promise = sessionManagerStore.createSessionManager('local', null, undefined, EPHEMERAL_SESSION);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('sm:connected', {
        correlationId, sessionManagerId: 'sm-r', cwd: '/w/app', env: {}, shell: 'pwsh', repo: appRepo, repoSeq
      });
      await promise;
    }

    it('records the identity the connect reply carried', async () => {
      await connect(3);
      expect(sessionManagerStore.getSessionManager('sm-r')).toMatchObject({ repo: appRepo, repoSeq: 3 });
    });

    it('replaces it with the identity a later completion carried', async () => {
      await connect(3);
      emit('sm:complete', { sessionId: 'sm-r', executionId: 'e', exitCode: 0, cwd: '/w/docs', repo: docsRepo, repoSeq: 4 });
      expect(sessionManagerStore.getSessionManager('sm-r')).toMatchObject({ cwd: '/w/docs', repo: docsRepo, repoSeq: 4 });
    });

    it('drops a completion older than the one held, cwd and all', async () => {
      await connect(3);
      emit('sm:complete', { sessionId: 'sm-r', executionId: 'e5', exitCode: 0, cwd: '/w/docs', repo: docsRepo, repoSeq: 5 });
      emit('sm:complete', { sessionId: 'sm-r', executionId: 'e4', exitCode: 0, cwd: '/w/app', repo: appRepo, repoSeq: 4 });
      expect(sessionManagerStore.getSessionManager('sm-r')).toMatchObject({ cwd: '/w/docs', repo: docsRepo, repoSeq: 5 });
    });

    it('forgets the identity when a completion moves the cwd without one', async () => {
      await connect(3);
      emit('sm:complete', { sessionId: 'sm-r', executionId: 'e', exitCode: 0, cwd: '/elsewhere' });
      const model = sessionManagerStore.getSessionManager('sm-r')!;
      expect(model.cwd).toBe('/elsewhere');
      expect(model.repo).toBeUndefined();
    });
  });

  describe('multiple session managers tracked independently', () => {
    it('tracks two session managers with separate state', async () => {
      const p1 = sessionManagerStore.createSessionManager('ssh', 'ssh://user@host1:22', undefined, EPHEMERAL_SESSION);
      const cid1 = mockSend.mock.calls[0][1].correlationId;

      const p2 = sessionManagerStore.createSessionManager('wsl', 'wsl://Ubuntu', undefined, EPHEMERAL_SESSION);
      const cid2 = mockSend.mock.calls[1][1].correlationId;

      emit('sm:connected', {
        correlationId: cid1,
        sessionManagerId: 'sm-1',
        cwd: '/home/host1',
        env: { HOST: 'host1' },
        shell: '/bin/bash'
      });

      emit('sm:connected', {
        correlationId: cid2,
        sessionManagerId: 'sm-2',
        cwd: '/home/wsl',
        env: { HOST: 'wsl' },
        shell: '/bin/zsh'
      });

      await Promise.all([p1, p2]);

      const sm1 = sessionManagerStore.getSessionManager('sm-1');
      const sm2 = sessionManagerStore.getSessionManager('sm-2');

      expect(sm1!.connectionKind).toBe('ssh');
      expect(sm1!.cwd).toBe('/home/host1');
      expect(sm2!.connectionKind).toBe('wsl');
      expect(sm2!.cwd).toBe('/home/wsl');
    });

    it('state changes affect only the targeted session manager', async () => {
      const p1 = sessionManagerStore.createSessionManager('ssh', 'ssh://a', undefined, EPHEMERAL_SESSION);
      const cid1 = mockSend.mock.calls[0][1].correlationId;
      const p2 = sessionManagerStore.createSessionManager('ssh', 'ssh://b', undefined, EPHEMERAL_SESSION);
      const cid2 = mockSend.mock.calls[1][1].correlationId;

      emit('sm:connected', { correlationId: cid1, sessionManagerId: 'sm-a', cwd: '/', env: {}, shell: '/bin/sh' });
      emit('sm:connected', { correlationId: cid2, sessionManagerId: 'sm-b', cwd: '/', env: {}, shell: '/bin/sh' });
      await Promise.all([p1, p2]);

      emit('sm:state-changed', { sessionManagerId: 'sm-a', state: 'failed' });

      expect(sessionManagerStore.getSessionManager('sm-a')!.state).toBe('failed');
      expect(sessionManagerStore.getSessionManager('sm-b')!.state).toBe('connected');
    });
  });

  describe('reconnect', () => {
    it('sends sm:reconnect message', () => {
      void sessionManagerStore.reconnect('sm-1');
      expect(mockSend).toHaveBeenCalledWith('sm:reconnect', expect.objectContaining({ sessionManagerId: 'sm-1' }));
    });

    it('says why when the host refused the sign-in before and nothing is tried', async () => {
      const asked = sessionManagerStore.reconnect('sm-1');
      const { correlationId } = mockSend.mock.calls.at(-1)![1];
      emit('sm:reconnect:result', { correlationId, sessionManagerId: 'sm-1', state: 'failed', error: 'Access is denied.' });
      expect(await asked).toEqual({ ok: false, message: 'Access is denied.' });
    });
  });

  describe('cancelReconnect', () => {
    it('sends sm:cancel-reconnect message', () => {
      sessionManagerStore.cancelReconnect('sm-1');
      expect(mockSend).toHaveBeenCalledWith('sm:cancel-reconnect', expect.objectContaining({
        sessionManagerId: 'sm-1',
        correlationId: expect.any(String)
      }));
    });

    async function reconnectingManager(id: string): Promise<void> {
      const promise = sessionManagerStore.createSessionManager('ssh', `ssh://${id}`, undefined, EPHEMERAL_SESSION);
      const correlationId = mockSend.mock.calls.at(-1)![1].correlationId;
      emit('sm:connected', { correlationId, sessionManagerId: id, cwd: '/', env: {}, shell: '/bin/sh' });
      await promise;
      emit('sm:state-changed', { sessionManagerId: id, state: 'reconnecting', attempt: 1 });
    }

    function cancelCorrelationId(): string {
      const call = mockSend.mock.calls.find(([type]) => type === 'sm:cancel-reconnect');
      return call![1].correlationId;
    }

    it('ends a reconnect locally when the backend has not confirmed within 10s', async () => {
      await reconnectingManager('sm-1');
      vi.useFakeTimers();
      try {
        sessionManagerStore.cancelReconnect('sm-1');
        // The backend acknowledges the cancel but publishes no state (a swallowed cancel).
        emit('sm:cancel-reconnect:result', { correlationId: cancelCorrelationId(), sessionManagerId: 'sm-1', cancelled: true });
        await vi.advanceTimersByTimeAsync(9_000);
        expect(sessionManagerStore.getSessionManager('sm-1')!.state).toBe('reconnecting');

        await vi.advanceTimersByTimeAsync(1_500);
        expect(sessionManagerStore.getSessionManager('sm-1')!.state).toBe('disconnected');
      } finally {
        vi.useRealTimers();
      }
    });

    it('a Reconnect asked for after the Cancel is not ended by it', async () => {
      await reconnectingManager('sm-1');
      vi.useFakeTimers();
      try {
        sessionManagerStore.cancelReconnect('sm-1');
        await vi.advanceTimersByTimeAsync(3_000);
        void sessionManagerStore.reconnect('sm-1');
        // The cancel's own failure arriving now is about the reconnect that was given up, not this one.
        emit('sm:cancel-reconnect:error', { correlationId: cancelCorrelationId(), error: 'nope' });
        await vi.advanceTimersByTimeAsync(8_000);
        expect(sessionManagerStore.getSessionManager('sm-1')!.state).toBe('reconnecting');
      } finally {
        vi.useRealTimers();
      }
    });

    it('never overwrites a state the backend already settled', async () => {
      await reconnectingManager('sm-1');
      vi.useFakeTimers();
      try {
        sessionManagerStore.cancelReconnect('sm-1');
        emit('sm:state-changed', { sessionManagerId: 'sm-1', state: 'failed' });
        await vi.advanceTimersByTimeAsync(15_000);
        expect(sessionManagerStore.getSessionManager('sm-1')!.state).toBe('failed');
      } finally {
        vi.useRealTimers();
      }
    });

    it('ends the reconnect at once when the cancel itself fails', async () => {
      await reconnectingManager('sm-1');
      sessionManagerStore.cancelReconnect('sm-1');
      emit('sm:cancel-reconnect:error', { correlationId: cancelCorrelationId(), error: 'nope' });
      await vi.waitFor(() =>
        expect(sessionManagerStore.getSessionManager('sm-1')!.state).toBe('disconnected'));
    });

    it('ends every reconnecting manager when the backend link drops, and only those', async () => {
      await reconnectingManager('sm-a');
      await reconnectingManager('sm-b');
      emit('sm:state-changed', { sessionManagerId: 'sm-b', state: 'failed' });
      const p = sessionManagerStore.createSessionManager('ssh', 'ssh://c', undefined, EPHEMERAL_SESSION);
      emit('sm:connected', { correlationId: mockSend.mock.calls.at(-1)![1].correlationId, sessionManagerId: 'sm-c', cwd: '/', env: {}, shell: '/bin/sh' });
      await p;

      // The store's own listener (the latest registered). rpc.ts's module listener would also
      // reject the connects earlier tests left in flight, which is not what this test is about.
      [...connectionListeners].at(-1)!({ status: 'disconnected' });

      expect(sessionManagerStore.getSessionManager('sm-a')!.state).toBe('disconnected');
      expect(sessionManagerStore.getSessionManager('sm-b')!.state).toBe('failed');
      expect(sessionManagerStore.getSessionManager('sm-c')!.state).toBe('connected');
    });
  });

  describe('sessionManagers getter', () => {
    it('exposes all tracked session managers', async () => {
      const promise = sessionManagerStore.createSessionManager('local', null, undefined, EPHEMERAL_SESSION);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('sm:connected', {
        correlationId,
        sessionManagerId: 'sm-local',
        cwd: '/home',
        env: {},
        shell: '/bin/bash'
      });
      await promise;

      const all = sessionManagerStore.sessionManagers;
      expect(all.size).toBe(1);
      expect(all.has('sm-local')).toBe(true);
    });
  });

  describe('cleanup', () => {
    it('clears state and unsubscribes from messages', async () => {
      const promise = sessionManagerStore.createSessionManager('local', null, undefined, EPHEMERAL_SESSION);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('sm:connected', {
        correlationId,
        sessionManagerId: 'sm-1',
        cwd: '/',
        env: {},
        shell: '/bin/sh'
      });
      await promise;

      expect(sessionManagerStore.getSessionManager('sm-1')).toBeDefined();

      sessionManagerStore.cleanup();

      expect(sessionManagerStore.getSessionManager('sm-1')).toBeUndefined();
      expect(sessionManagerStore.sessionManagers.size).toBe(0);

      // Subsequent messages are ignored
      emit('sm:state-changed', { sessionManagerId: 'sm-1', state: 'failed' });
      expect(sessionManagerStore.getSessionManager('sm-1')).toBeUndefined();
    });
  });

  describe('disconnect', () => {
    it('sends sm:disconnect with the facts of what is ending, never a list of names', () => {
      const ending = { desktopId: 'd1', processId: 'tab-1', type: 'powershell', sessionKey: null, daemonProcessId: 'dp-1' };
      void sessionManagerStore.disconnect('sm-1', ending);
      const payload = mockSend.mock.calls.at(-1)![1];
      expect(mockSend.mock.calls.at(-1)![0]).toBe('sm:disconnect');
      expect(payload).toMatchObject({ sessionManagerId: 'sm-1', ending });
      expect(payload).not.toHaveProperty('processIds');
    });

    it('with nothing ending, names nothing', () => {
      void sessionManagerStore.disconnect('sm-1');
      const payload = mockSend.mock.calls.at(-1)![1];
      expect(payload).not.toHaveProperty('ending');
      expect(payload).not.toHaveProperty('processIds');
    });

    it('resolves retained from the daemon reply, and counts an error as retained', async () => {
      const kept = sessionManagerStore.disconnect('sm-1', { processId: 'pane' });
      const keptCorr = mockSend.mock.calls.at(-1)![1].correlationId;
      emit('sm:disconnected', { sessionManagerId: 'sm-1', retained: true, correlationId: keptCorr });
      await expect(kept).resolves.toEqual({ retained: true });

      const gone = sessionManagerStore.disconnect('sm-1', { processId: 'tab-1' });
      const goneCorr = mockSend.mock.calls.at(-1)![1].correlationId;
      emit('sm:disconnected', { sessionManagerId: 'sm-1', correlationId: goneCorr });
      await expect(gone).resolves.toEqual({ retained: false });

      const failed = sessionManagerStore.disconnect('sm-1', { processId: 'tab-1' });
      const failedCorr = mockSend.mock.calls.at(-1)![1].correlationId;
      emit('sm:error', { sessionManagerId: 'sm-1', error: 'nope', correlationId: failedCorr });
      await expect(failed).resolves.toEqual({ retained: true });
    });

    it('a closed tile whose disconnect failed says its terminal was not ended; a detached one never claims it', async () => {
      const ending = { processId: 'tile', type: 'pty' as const, daemonProcessId: 'dp-1' };
      const fail = () => emit('sm:error', { sessionManagerId: 'sm-1', error: 'nope', correlationId: mockSend.mock.calls.at(-1)![1].correlationId });

      const closed = sessionManagerStore.disconnect('sm-1', ending);
      expect(mockSend.mock.calls.at(-1)![1]).not.toHaveProperty('keepTerminal');
      fail();
      await expect(closed).resolves.toEqual({ retained: true, terminalKept: 'nope' });

      // A tile whose daemon id is not on its row yet: its block shows the terminal.
      const shown = sessionManagerStore.disconnect('sm-1', { processId: 'tile', type: 'pty', shownDaemonProcessIds: ['dp-1'] });
      fail();
      await expect(shown).resolves.toEqual({ retained: true, terminalKept: 'nope' });

      const detached = sessionManagerStore.disconnect('sm-1', ending, { keepTerminal: true });
      expect(mockSend.mock.calls.at(-1)![1]).toMatchObject({ ending, keepTerminal: true });
      fail();
      await expect(detached).resolves.toEqual({ retained: true });
    });

    it('a retained sm:disconnected keeps the manager listed; a plain one removes it', async () => {
      await setupSm('sm-r');
      emit('sm:disconnected', { sessionManagerId: 'sm-r', retained: true });
      expect(sessionManagerStore.getSessionManager('sm-r')).toBeDefined();
      emit('sm:disconnected', { sessionManagerId: 'sm-r' });
      expect(sessionManagerStore.getSessionManager('sm-r')).toBeUndefined();
    });
  });

  // Helper to create a connected session manager in the store
  async function setupSm(id: string, kind: 'local' | 'ssh' | 'wsl' | 'docker' = 'ssh', uri: string | null = 'ssh://user@host:22'): Promise<void> {
    const promise = sessionManagerStore.createSessionManager(kind, uri, undefined, EPHEMERAL_SESSION);
    const correlationId = mockSend.mock.calls[mockSend.mock.calls.length - 1][1].correlationId;
    emit('sm:connected', {
      correlationId,
      sessionManagerId: id,
      cwd: '/home/user',
      env: {},
      shell: '/bin/bash'
    });
    await promise;
  }

  function makeProcess(id: string, sessionManagerId?: string): import('$lib/types/desktop').DesktopProcess {
    return {
      id,
      sessionManagerId,
      type: 'powershell',
      name: `proc-${id}`,
      command: 'pwsh',
      state: 'running',
      source: { kind: 'local' },
      startedAt: new Date().toISOString()
    };
  }

  describe('getStateForProcess', () => {
    it('returns state for a process with a tracked sessionManagerId', async () => {
      await setupSm('sm-1');
      const proc = makeProcess('p1', 'sm-1');
      expect(sessionManagerStore.getStateForProcess(proc)).toBe('connected');
    });

    it('returns undefined for a process without sessionManagerId', () => {
      const proc = makeProcess('p1');
      expect(sessionManagerStore.getStateForProcess(proc)).toBeUndefined();
    });

    it('returns undefined for a process with an unknown sessionManagerId', () => {
      const proc = makeProcess('p1', 'sm-unknown');
      expect(sessionManagerStore.getStateForProcess(proc)).toBeUndefined();
    });

    it('reflects state changes on the session manager', async () => {
      await setupSm('sm-1');
      const proc = makeProcess('p1', 'sm-1');

      emit('sm:state-changed', { sessionManagerId: 'sm-1', state: 'reconnecting', attempt: 1 });
      expect(sessionManagerStore.getStateForProcess(proc)).toBe('reconnecting');
    });
  });

  describe('getWorstStateForProcesses', () => {
    it('returns undefined when no processes have a session manager', () => {
      const procs = [makeProcess('p1'), makeProcess('p2')];
      expect(sessionManagerStore.getWorstStateForProcesses(procs)).toBeUndefined();
    });

    it('returns undefined for empty process list', () => {
      expect(sessionManagerStore.getWorstStateForProcesses([])).toBeUndefined();
    });

    it('returns the single state when one process has a session manager', async () => {
      await setupSm('sm-1');
      const procs = [makeProcess('p1', 'sm-1'), makeProcess('p2')];
      expect(sessionManagerStore.getWorstStateForProcesses(procs)).toBe('connected');
    });

    it('returns the worst state across multiple session managers', async () => {
      await setupSm('sm-1', 'ssh', 'ssh://a');
      await setupSm('sm-2', 'wsl', 'wsl://Ubuntu');

      emit('sm:state-changed', { sessionManagerId: 'sm-2', state: 'failed' });

      const procs = [makeProcess('p1', 'sm-1'), makeProcess('p2', 'sm-2')];
      expect(sessionManagerStore.getWorstStateForProcesses(procs)).toBe('failed');
    });

    it('deduplicates processes sharing the same sessionManagerId', async () => {
      await setupSm('sm-1');
      const procs = [makeProcess('p1', 'sm-1'), makeProcess('p2', 'sm-1')];
      expect(sessionManagerStore.getWorstStateForProcesses(procs)).toBe('connected');
    });
  });

  describe('isRemoteProcess', () => {
    it('returns true for a process with a non-local session manager', async () => {
      await setupSm('sm-1', 'ssh', 'ssh://user@host:22');
      const proc = makeProcess('p1', 'sm-1');
      expect(sessionManagerStore.isRemoteProcess(proc)).toBe(true);
    });

    it('returns false for a process with a local session manager', async () => {
      await setupSm('sm-local', 'local', null);
      const proc = makeProcess('p1', 'sm-local');
      expect(sessionManagerStore.isRemoteProcess(proc)).toBe(false);
    });

    it('returns false for a process without sessionManagerId', () => {
      const proc = makeProcess('p1');
      expect(sessionManagerStore.isRemoteProcess(proc)).toBe(false);
    });

    it('returns false for a process with unknown sessionManagerId', () => {
      const proc = makeProcess('p1', 'sm-unknown');
      expect(sessionManagerStore.isRemoteProcess(proc)).toBe(false);
    });
  });

  describe('hasRemoteProcesses', () => {
    it('returns true if any process is remote', async () => {
      await setupSm('sm-1', 'ssh', 'ssh://user@host:22');
      await setupSm('sm-local', 'local', null);
      const procs = [makeProcess('p1', 'sm-local'), makeProcess('p2', 'sm-1')];
      expect(sessionManagerStore.hasRemoteProcesses(procs)).toBe(true);
    });

    it('returns false if all processes are local', async () => {
      await setupSm('sm-local', 'local', null);
      const procs = [makeProcess('p1', 'sm-local'), makeProcess('p2')];
      expect(sessionManagerStore.hasRemoteProcesses(procs)).toBe(false);
    });

    it('returns false for empty process list', () => {
      expect(sessionManagerStore.hasRemoteProcesses([])).toBe(false);
    });
  });

  describe('getConnectedSessionManagerIds', () => {
    it('returns IDs of connected session managers', async () => {
      await setupSm('sm-1', 'ssh', 'ssh://a');
      await setupSm('sm-2', 'wsl', 'wsl://Ubuntu');

      const ids = sessionManagerStore.getConnectedSessionManagerIds();
      expect(ids).toContain('sm-1');
      expect(ids).toContain('sm-2');
      expect(ids).toHaveLength(2);
    });

    it('excludes disconnected session managers', async () => {
      await setupSm('sm-1', 'ssh', 'ssh://a');
      await setupSm('sm-2', 'wsl', 'wsl://Ubuntu');

      emit('sm:state-changed', { sessionManagerId: 'sm-2', state: 'disconnected' });

      const ids = sessionManagerStore.getConnectedSessionManagerIds();
      expect(ids).toEqual(['sm-1']);
    });

    it('returns empty array when no session managers exist', () => {
      expect(sessionManagerStore.getConnectedSessionManagerIds()).toEqual([]);
    });
  });

  describe('managersOn', () => {
    it('groups managers by connection key, falling back to the URI when the backend sent none', async () => {
      await setupSm('sm-1', 'ssh', 'workspace://user@host:22');
      await setupSm('sm-2', 'ssh', 'workspace://user@host:22');
      await setupSm('sm-3', 'wsl', 'wsl://Ubuntu');
      await setupSm('sm-4', 'local', null);

      expect(sessionManagerStore.managersOn('user@host:22').map((m) => m.id)).toEqual(['sm-1', 'sm-2']);
      expect(sessionManagerStore.managersOn('Ubuntu').map((m) => m.id)).toEqual(['sm-3']);
      expect(sessionManagerStore.managersOn('local').map((m) => m.id)).toEqual(['sm-4']);
      expect(sessionManagerStore.managersOn('elsewhere')).toEqual([]);
    });
  });

  describe('a manager whose daemon was replaced (sm:retired)', () => {
    const retire = (id: string) => emit('sm:retired', { sessionManagerId: id, reason: 'daemon-restarted' });

    it('is no longer connected, nor a session on its host', async () => {
      await setupSm('sm-old', 'ssh', 'workspace://user@host:22');
      await setupSm('sm-new', 'ssh', 'workspace://user@host:22');
      retire('sm-old');
      expect(sessionManagerStore.managersOn('user@host:22').map((m) => m.id)).toEqual(['sm-new']);
      expect(sessionManagerStore.getConnectedSessionManagerIds()).toEqual(['sm-new']);
    });

    it('still names its host for the tab that has not connected again, which shows no lost connection', async () => {
      await setupSm('sm-old', 'ssh', 'workspace://user@host:22');
      retire('sm-old');
      const tab = makeProcess('p1', 'sm-old');
      expect(sessionManagerStore.getSessionManager('sm-old')).toMatchObject({ connectionUri: 'workspace://user@host:22', cwd: '/home/user' });
      expect(sessionManagerStore.isRemoteProcess(tab)).toBe(true);
      expect(sessionManagerStore.getWorstStateForProcesses([tab])).toBeUndefined();
      expect(sessionManagerStore.getStateForProcess(tab)).toBe('retired');
    });

    it('is not brought back by a late word about its old connection', async () => {
      await setupSm('sm-old', 'ssh', 'workspace://user@host:22');
      retire('sm-old');
      emit('sm:state-changed', { sessionManagerId: 'sm-old', state: 'connected' });
      emit('connection:stateChanged', { sessionId: 'sm-old', state: 'connected' });
      expect(sessionManagerStore.getConnectedSessionManagerIds()).toEqual([]);
    });

    it('adds nothing for a manager this page never knew', () => {
      retire('sm-unknown');
      expect(sessionManagerStore.getSessionManager('sm-unknown')).toBeUndefined();
    });
  });
});
