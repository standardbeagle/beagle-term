import { describe, it, expect, vi, beforeEach } from 'vitest';

// vi.hoisted runs before vi.mock hoisting, so these are available in mock factories
const { handlers, mockSend, mockDesktops, mockActiveForegroundProcess, mockGetSessionManager, mockTryRequest } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockTryRequest: vi.fn(async (..._args: any[]): Promise<any> => ({ ok: true, value: {} })),
  mockSend: vi.fn(),
  mockDesktops: vi.fn((): any[] => []),
  mockActiveForegroundProcess: vi.fn((): any => null),
  mockGetSessionManager: vi.fn((..._args: any[]): any => undefined)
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
    if (!handlers.has('__connectionChange')) handlers.set('__connectionChange', new Set());
    handlers.get('__connectionChange')!.add(handler as (payload: unknown) => void);
    return () => { handlers.get('__connectionChange')?.delete(handler as (payload: unknown) => void); };
  }),
  getConnectionStatus: vi.fn(() => 'connected')
}));

vi.mock('$lib/stores/rpc', () => ({
  tryRequest: (...args: unknown[]) => mockTryRequest(...args)
}));

// Svelte's server-side flushSync is a no-op -- replace with pass-through
vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

// Mock the desktop store for process/desktop lookups
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: {
    get desktops() { return mockDesktops(); },
    get activeForegroundProcess() { return mockActiveForegroundProcess(); }
  }
}));

// Mock session manager store
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    getSessionManager: (...args: unknown[]) => mockGetSessionManager(...args),
  }
}));

function emit(type: string, payload: unknown) {
  const set = handlers.get(type);
  if (set) set.forEach((h) => h(payload));
}

// Helper: configure session manager mock to return the right model for an ID
function setupSessionManager(id: string, connectionKind: string, connectionUri: string | null) {
  const prev = mockGetSessionManager.getMockImplementation();
  mockGetSessionManager.mockImplementation((smId: string) => {
    if (smId === id) return { id, connectionKind, connectionUri };
    return prev ? prev(smId) : undefined;
  });
}

function setupSessionManagers(managers: Array<{ id: string; connectionKind: string; connectionUri: string | null }>) {
  const map = new Map(managers.map(m => [m.id, m]));
  mockGetSessionManager.mockImplementation((smId: string) => map.get(smId));
}

import { resetHeardDisconnects, userOpened } from './user-open';
import {
  connectionStore,
  connectionKeyFromUri,
  processConnectionKey,
  formatFailureReason,
  describeOlderServer
} from './connection.svelte';
import { learnConnectionKey, resetLearnedConnectionKeys, managerConnectionKey } from '$lib/utils/connection';

describe('connectionKeyFromUri', () => {
  it('extracts key from workspace URI', () => {
    expect(connectionKeyFromUri('workspace://alice@myhost:22')).toBe('alice@myhost:22');
  });

  it('extracts key from wsl URI', () => {
    expect(connectionKeyFromUri('wsl://Ubuntu')).toBe('Ubuntu');
  });

  it('extracts key from ssh URI', () => {
    expect(connectionKeyFromUri('ssh://bob@server:2222')).toBe('bob@server:2222');
  });

  it('keys a default-distro wsl URI as the backend does', () => {
    // It read as "no key", so the tab followed the local daemon's state instead of its own.
    expect(connectionKeyFromUri('wsl://')).toBe('default');
  });

  it('returns undefined for local/missing URIs', () => {
    expect(connectionKeyFromUri(undefined)).toBeUndefined();
    expect(connectionKeyFromUri('')).toBeUndefined();
    expect(connectionKeyFromUri('local')).toBeUndefined();
  });
});

describe('processConnectionKey', () => {
  beforeEach(() => mockGetSessionManager.mockReset());

  it("uses the session manager's key when the process has one", () => {
    setupSessionManager('sm-1', 'workspace', 'workspace://alice@box:22');
    expect(processConnectionKey({ sessionManagerId: 'sm-1' })).toBe('alice@box:22');
  });

  it('keys a remote process that has not connected yet by its recorded host, not as local', () => {
    expect(processConnectionKey({ source: { kind: 'workspace', uri: 'workspace://alice@box:22' } }))
      .toBe('alice@box:22');
  });

  it('keys a local or sourceless process as local', () => {
    expect(processConnectionKey({})).toBe('local');
    expect(processConnectionKey({ source: { kind: 'local', uri: 'local' } })).toBe('local');
  });

  // A profile URI omits a defaulted port (and may omit the user); the backend's key does not. A
  // tile that has not connected — or failed to — used to be keyed `alice@box`, so the
  // `connection:stateChanged` for `alice@box:22` (connecting, failed) matched no tile at all.
  it("keys an unconnected process by the backend's key for its URI once a connect reported one", () => {
    resetLearnedConnectionKeys();
    const proc = { source: { kind: 'workspace', uri: 'workspace://alice@box' } };
    expect(processConnectionKey(proc)).toBe('alice@box');
    learnConnectionKey('workspace://alice@box', 'alice@box:22');
    expect(processConnectionKey(proc)).toBe('alice@box:22');
    resetLearnedConnectionKeys();
  });

  it('ignores an empty learned key or URI', () => {
    resetLearnedConnectionKeys();
    learnConnectionKey('workspace://alice@box', '');
    learnConnectionKey('', 'x@y:22');
    learnConnectionKey(undefined, 'x@y:22');
    expect(connectionKeyFromUri('workspace://alice@box')).toBe('alice@box');
  });
});

describe('managerConnectionKey', () => {
  it('is local for a local manager, the backend key when sent, else the URI parse', () => {
    expect(managerConnectionKey({ connectionKind: 'local', connectionKey: 'x' })).toBe('local');
    expect(managerConnectionKey({ connectionKind: 'ssh', connectionKey: 'a@b:22', connectionUri: 'workspace://a@b' })).toBe('a@b:22');
    expect(managerConnectionKey({ connectionKind: 'ssh', connectionUri: 'workspace://a@b:2200' })).toBe('a@b:2200');
    expect(managerConnectionKey({ connectionKind: 'wsl', connectionUri: 'wsl://' })).toBe('default');
  });
});

describe('connectionStore', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockDesktops.mockReturnValue([]);
    mockActiveForegroundProcess.mockReturnValue(null);
    mockGetSessionManager.mockReset();
    connectionStore.cleanup();
    connectionStore.initialize();
  });

  describe('bridge link status', () => {
    it('reflects transport-link status changes', () => {
      // Seeded from getConnectionStatus() mock ('connected') at construction.
      expect(connectionStore.bridgeStatus).toBe('connected');

      emit('__connectionChange', { status: 'disconnected', reconnected: false });
      expect(connectionStore.bridgeStatus).toBe('disconnected');

      emit('__connectionChange', { status: 'connecting', reconnected: false });
      expect(connectionStore.bridgeStatus).toBe('connecting');

      emit('__connectionChange', { status: 'connected', reconnected: true });
      expect(connectionStore.bridgeStatus).toBe('connected');
    });
  });

  it('carries that a host is away and when it was last seen, until it is back', () => {
    emit('connection:stateChanged', { connectionKey: 'me@box:22', state: 'reconnecting', away: true, lastSeen: 1234 });
    expect(connectionStore.getConnectionState('me@box:22')).toMatchObject({ state: 'reconnecting', away: true, lastSeen: 1234 });
    emit('connection:stateChanged', { connectionKey: 'me@box:22', state: 'connected', away: false, lastSeen: null });
    expect(connectionStore.getConnectionState('me@box:22')?.away).toBeUndefined();
  });

  it('a host on an early build says so until its next state change', () => {
    emit('connection:stateChanged', { connectionKey: 'me@box:22', state: 'connected' });
    emit('connection:earlyBuildAttached', { connectionKey: 'me@box:22', build: 'a1b2c3d4e5', until: 9 });
    expect(connectionStore.getEarlyBuild('me@box:22')).toEqual({ build: 'a1b2c3d4e5', until: 9 });
    expect(connectionStore.getEarlyBuild('other')).toBeUndefined();

    emit('connection:stateChanged', { connectionKey: 'me@box:22', state: 'reconnecting', attempt: 1 });
    expect(connectionStore.getEarlyBuild('me@box:22')).toBeUndefined();
  });

  describe('a connection kept on an older session server', () => {
    // An unanswered replace prompt used to be logged as the user's decline and left them on a
    // stale daemon with nothing on screen. The backend now says so after Connected.
    it('is shown after connected, with why it was kept', () => {
      emit('connection:stateChanged', { connectionKey: 'Ubuntu-24.04', state: 'connected' });
      emit('connection:olderServerAttached', {
        connectionKey: 'Ubuntu-24.04', localVersion: '6078e415aa', remoteVersion: '37716594bb', reason: 'unanswered'
      });

      const notice = connectionStore.getOlderServer('Ubuntu-24.04');
      expect(notice).toEqual({ localVersion: '6078e415aa', remoteVersion: '37716594bb', reason: 'unanswered' });
      const line = describeOlderServer('Ubuntu-24.04', notice!);
      expect(line).toContain('37716594');
      expect(line).toContain('6078e415');
      expect(line).toContain('nobody answered');
      // A hash mismatch says the builds differ, not which is newer: never claim "older".
      expect(line).not.toContain('older');
      expect(line).toContain('different session server build');
      expect(line).toContain('newer than this app');
    });

    it('says when the upgrade failed and the previous server was kept', () => {
      emit('connection:olderServerAttached', {
        connectionKey: 'host', localVersion: '6078e415aa', remoteVersion: '37716594bb',
        reason: 'upgrade-failed', detail: 'not enough disk space on the host to stage the upgrade'
      });

      const notice = connectionStore.getOlderServer('host');
      expect(notice?.reason).toBe('upgrade-failed');
      const line = describeOlderServer('host', notice!);
      expect(line).toContain('upgrading it to 6078e415 failed');
      expect(line).toContain('not enough disk space');
      expect(line).toContain('retries the upgrade');
    });

    it('goes with the next state change, which starts a new attempt', () => {
      emit('connection:olderServerAttached', { connectionKey: 'k', reason: 'declined' });
      emit('connection:stateChanged', { connectionKey: 'k', state: 'connected' });
      expect(connectionStore.getOlderServer('k')?.reason).toBe('declined');

      emit('connection:stateChanged', { connectionKey: 'k', state: 'reconnecting', attempt: 1 });
      expect(connectionStore.getOlderServer('k')).toBeUndefined();
    });

    it('Replace now asks the backend to replace it, and Keep only hides it', () => {
      emit('connection:olderServerAttached', { connectionKey: 'a', reason: 'unanswered' });
      emit('connection:olderServerAttached', { connectionKey: 'b', reason: 'unanswered' });

      connectionStore.replaceOlderServer('a', 'now');
      expect(mockTryRequest).toHaveBeenCalledWith('connection:replaceServer', { connectionKey: 'a', when: 'now' });
      expect(connectionStore.getOlderServer('a')).toBeUndefined();

      mockSend.mockClear();
      connectionStore.dismissOlderServer('b');
      expect(mockSend).not.toHaveBeenCalled();
      expect(connectionStore.getOlderServer('b')).toBeUndefined();
    });

    it('Replace all tracks each host until it lands, keeping a failure with its reason', async () => {
      mockTryRequest.mockClear();
      mockTryRequest.mockResolvedValue({ ok: true, value: { started: true } });
      for (const k of ['a', 'b', 'c']) emit('connection:olderServerAttached', { connectionKey: k, reason: 'unanswered' });

      connectionStore.replaceOlderServers(['a', 'b', 'c', 'a'].map((key) => ({ key, when: 'now' as const })));
      await Promise.resolve();
      expect(mockTryRequest).toHaveBeenCalledTimes(3);
      expect([...connectionStore.replacements.values()].map((i) => i.phase)).toEqual(['sent', 'sent', 'sent']);
      expect(connectionStore.olderServers.size).toBe(0);

      // a lands on the new server; b comes back on the old one (the upgrade failed there).
      emit('connection:stateChanged', { connectionKey: 'a', state: 'reconnecting' });
      emit('connection:stateChanged', { connectionKey: 'a', state: 'connected' });
      emit('connection:stateChanged', { connectionKey: 'b', state: 'reconnecting' });
      emit('connection:stateChanged', { connectionKey: 'b', state: 'connected' });
      emit('connection:olderServerAttached', { connectionKey: 'b', reason: 'upgrade-failed', detail: 'no room' });
      expect(connectionStore.replacements.get('a')?.phase).toBe('done');
      expect(connectionStore.replacements.get('b')).toMatchObject({ phase: 'failed', error: 'no room' });

      // c fails to reconnect: nothing is in flight, so what landed is dropped and failures stay.
      emit('connection:stateChanged', { connectionKey: 'c', state: 'reconnecting' });
      emit('connection:stateChanged', { connectionKey: 'c', state: 'failed', error: 'auth refused' });
      expect([...connectionStore.replacements.keys()].sort()).toEqual(['b', 'c']);

      connectionStore.dismissReplaceFailure('c');
      expect(connectionStore.replacements.has('c')).toBe(false);
      mockTryRequest.mockReset();
      mockTryRequest.mockImplementation(async () => ({ ok: true, value: {} }));
    });

    it('Replace when idle waits with no answer cap, starts on the go-ahead, and Keep older server takes it back', async () => {
      vi.useFakeTimers();
      try {
        mockTryRequest.mockClear();
        mockTryRequest.mockResolvedValue({ ok: true, value: { started: true } });
        for (const k of ['a', 'b']) emit('connection:olderServerAttached', { connectionKey: k, reason: 'unanswered' });

        connectionStore.replaceOlderServer('a');
        connectionStore.replaceOlderServer('b', 'idle');
        expect(mockTryRequest).toHaveBeenCalledWith('connection:replaceServer', { connectionKey: 'a', when: 'idle' });
        await Promise.resolve();
        expect(connectionStore.replacements.get('a')?.phase).toBe('waiting');
        expect(connectionStore.olderServers.size).toBe(0);

        // Hours may pass: a waiting replace is never reported as failed for want of an answer.
        vi.advanceTimersByTime(60 * 60_000);
        expect(connectionStore.replacements.get('a')?.phase).toBe('waiting');

        // a: every terminal went idle and the daemon said go.
        emit('connection:replaceStarted', { connectionKey: 'a' });
        expect(connectionStore.replacements.get('a')?.phase).toBe('sent');

        // b: the user kept the older server; the backend reports it older again and it is offered, not failed.
        connectionStore.cancelPendingReplace('b');
        expect(mockTryRequest).toHaveBeenCalledWith('connection:cancelReplace', { connectionKey: 'b' });
        expect(connectionStore.replacements.has('b')).toBe(false);
        emit('connection:olderServerAttached', { connectionKey: 'b', reason: 'declined' });
        expect(connectionStore.replacements.has('b')).toBe(false);
        expect(connectionStore.getOlderServer('b')).toBeDefined();
      } finally {
        vi.useRealTimers();
        mockTryRequest.mockReset();
        mockTryRequest.mockImplementation(async () => ({ ok: true, value: {} }));
      }
    });

    it('a waiting replace reported older again (cancelled from the alert) is offered again, not failed', () => {
      emit('connection:olderServerAttached', { connectionKey: 'w', reason: 'unanswered' });
      connectionStore.replaceOlderServer('w', 'idle');
      emit('connection:olderServerAttached', { connectionKey: 'w', reason: 'declined' });
      expect(connectionStore.replacements.has('w')).toBe(false);
      expect(connectionStore.getOlderServer('w')).toBeDefined();
    });

    it('a waiting replace ends when the host answers from another daemon (installer, stop-daemon, a crash)', () => {
      emit('connection:olderServerAttached', { connectionKey: 'i', reason: 'unanswered' });
      connectionStore.replaceOlderServer('i', 'idle');
      expect(connectionStore.replacements.get('i')?.phase).toBe('waiting');
      emit('connection:daemonRestarted', { connectionKey: 'i', daemonInstanceId: 'd2', previousDaemonInstanceId: 'd1' });
      expect(connectionStore.replacements.has('i')).toBe(false);
    });

    it('endWaitingReplace ends only a waiting replace: one in flight reports through connection state', () => {
      connectionStore.noteReplaceChosen('x', 'idle');
      connectionStore.noteReplaceChosen('y', 'now');
      connectionStore.endWaitingReplace('x');
      connectionStore.endWaitingReplace('y');
      expect(connectionStore.replacements.has('x')).toBe(false);
      expect(connectionStore.replacements.get('y')?.phase).toBe('sent');
      emit('connection:stateChanged', { connectionKey: 'y', state: 'failed', error: 'gone' });
      connectionStore.dismissReplaceFailure('y');
    });

    it('ignores a notice with no connection key', () => {
      emit('connection:olderServerAttached', { reason: 'unanswered' });
      expect(connectionStore.getOlderServer('')).toBeUndefined();
    });
  });

  describe('an in-progress badge always ends', () => {
    it('a Cancel the backend never confirms settles the badge as cancelled', () => {
      vi.useFakeTimers();
      try {
        emit('connection:stateChanged', { connectionKey: 'u@h:22', state: 'connecting' });
        connectionStore.cancelConnect('u@h:22');
        expect(mockSend).toHaveBeenCalledWith('workspace:cancel', { connectionKey: 'u@h:22' });
        expect(connectionStore.getConnectionState('u@h:22')!.state).toBe('connecting');

        vi.advanceTimersByTime(10_000);
        const s = connectionStore.getConnectionState('u@h:22')!;
        expect(s.state).toBe('failed');
        expect(s.failureReason).toBe('cancelled');
      } finally {
        vi.useRealTimers();
      }
    });

    it('a confirmed cancel is left as the backend reported it', () => {
      vi.useFakeTimers();
      try {
        emit('connection:stateChanged', { connectionKey: 'u@h:22', state: 'connecting' });
        connectionStore.cancelConnect('u@h:22');
        emit('connection:stateChanged', { connectionKey: 'u@h:22', state: 'connected' });
        vi.advanceTimersByTime(10_000);
        expect(connectionStore.getConnectionState('u@h:22')!.state).toBe('connected');
      } finally {
        vi.useRealTimers();
      }
    });

    it('a retry after a confirmed cancel is not ended by that cancel', () => {
      vi.useFakeTimers();
      try {
        emit('connection:stateChanged', { connectionKey: 'u@h:22', state: 'connecting' });
        connectionStore.cancelConnect('u@h:22');
        emit('connection:stateChanged', { connectionKey: 'u@h:22', state: 'failed', failureReason: 'cancelled' });
        vi.advanceTimersByTime(3_000);
        emit('connection:stateChanged', { connectionKey: 'u@h:22', state: 'connecting' });
        vi.advanceTimersByTime(10_000);
        expect(connectionStore.getConnectionState('u@h:22')!.state).toBe('connecting');
      } finally {
        vi.useRealTimers();
      }
    });

    it('a Reconnect asked for before the cancel was confirmed is not ended by it', () => {
      vi.useFakeTimers();
      try {
        emit('connection:stateChanged', { connectionKey: 'u@h:22', state: 'reconnecting' });
        connectionStore.cancelConnect('u@h:22');
        vi.advanceTimersByTime(3_000);
        connectionStore.reconnect('u@h:22');
        vi.advanceTimersByTime(10_000);
        expect(connectionStore.getConnectionState('u@h:22')!.state).toBe('reconnecting');
      } finally {
        vi.useRealTimers();
      }
    });

    it('a cancel from before the link dropped does not end the reconnect after it', () => {
      vi.useFakeTimers();
      try {
        emit('connection:stateChanged', { connectionKey: 'u@h:22', state: 'reconnecting' });
        connectionStore.cancelConnect('u@h:22');
        emit('__connectionChange', { status: 'disconnected', reconnected: false });
        emit('__connectionChange', { status: 'connected', reconnected: true });
        emit('connection:stateChanged', { connectionKey: 'u@h:22', state: 'connecting' });
        vi.advanceTimersByTime(10_000);
        expect(connectionStore.getConnectionState('u@h:22')!.state).toBe('connecting');
      } finally {
        vi.useRealTimers();
      }
    });

    it('the link to the backend dropping ends every connecting badge, and only those', () => {
      emit('connection:stateChanged', { connectionKey: 'a@h:22', state: 'connecting' });
      emit('connection:stateChanged', { connectionKey: 'b@h:22', state: 'reconnecting' });
      emit('connection:stateChanged', { connectionKey: 'c@h:22', state: 'connected' });

      emit('__connectionChange', { status: 'disconnected', reconnected: false });

      expect(connectionStore.getConnectionState('a@h:22')!.state).toBe('failed');
      expect(connectionStore.getConnectionState('b@h:22')!.failureReason).toBe('disconnected');
      expect(connectionStore.getConnectionState('c@h:22')!.state).toBe('connected');
    });
  });

  describe('state tracking via connection:stateChanged', () => {
    it('stores connection state on stateChanged message', () => {
      emit('connection:stateChanged', {
        connectionKey: 'user@host:22',
        state: 'connected'
      });

      const state = connectionStore.getConnectionState('user@host:22');
      expect(state).toBeDefined();
      expect(state!.state).toBe('connected');
    });

    it('updates state through transitions', () => {
      emit('connection:stateChanged', {
        connectionKey: 'user@host:22',
        state: 'connected'
      });

      emit('connection:stateChanged', {
        connectionKey: 'user@host:22',
        state: 'disconnected'
      });

      expect(connectionStore.getConnectionState('user@host:22')!.state).toBe('disconnected');

      emit('connection:stateChanged', {
        connectionKey: 'user@host:22',
        state: 'reconnecting',
        attempt: 3
      });

      const state = connectionStore.getConnectionState('user@host:22');
      expect(state!.state).toBe('reconnecting');
      expect(state!.attempt).toBe(3);
    });

    it('tracks failed state with error', () => {
      emit('connection:stateChanged', {
        connectionKey: 'user@host:22',
        state: 'failed',
        error: 'Connection refused'
      });

      const state = connectionStore.getConnectionState('user@host:22');
      expect(state!.state).toBe('failed');
      expect(state!.error).toBe('Connection refused');
    });

    it('tracks multiple connections independently', () => {
      emit('connection:stateChanged', {
        connectionKey: 'user@host1:22',
        state: 'connected'
      });
      emit('connection:stateChanged', {
        connectionKey: 'Ubuntu',
        state: 'reconnecting',
        attempt: 1
      });

      expect(connectionStore.getConnectionState('user@host1:22')!.state).toBe('connected');
      expect(connectionStore.getConnectionState('Ubuntu')!.state).toBe('reconnecting');
    });
  });

  describe('getConnectionState', () => {
    it('returns undefined for unknown keys', () => {
      expect(connectionStore.getConnectionState('nonexistent')).toBeUndefined();
    });
  });

  describe('getProcessConnectionState', () => {
    it('looks up process sessionManagerId to find connection state', () => {
      setupSessionManager('sm-ws', 'ssh', 'workspace://alice@myhost:22');
      mockDesktops.mockReturnValue([{
        id: 'd1',
        processes: [{ id: 'p1', sessionManagerId: 'sm-ws' }]
      }]);

      emit('connection:stateChanged', {
        connectionKey: 'alice@myhost:22',
        state: 'connected'
      });

      const state = connectionStore.getProcessConnectionState('p1');
      expect(state).toBeDefined();
      expect(state!.state).toBe('connected');
    });

    it('returns undefined for local processes', () => {
      mockDesktops.mockReturnValue([{
        id: 'd1',
        processes: [{ id: 'p1' }]
      }]);

      expect(connectionStore.getProcessConnectionState('p1')).toBeUndefined();
    });

    it('returns undefined for unknown process ID', () => {
      expect(connectionStore.getProcessConnectionState('unknown')).toBeUndefined();
    });
  });

  describe('activeDesktopConnectionState', () => {
    it('returns connection state for active foreground process', () => {
      setupSessionManager('sm-ws', 'ssh', 'workspace://user@server:22');
      mockActiveForegroundProcess.mockReturnValue({
        id: 'p1',
        sessionManagerId: 'sm-ws'
      });

      emit('connection:stateChanged', {
        connectionKey: 'user@server:22',
        state: 'reconnecting',
        attempt: 2
      });

      const state = connectionStore.activeDesktopConnectionState;
      expect(state).toBeDefined();
      expect(state!.state).toBe('reconnecting');
      expect(state!.attempt).toBe(2);
    });

    it('returns undefined when no active foreground process', () => {
      mockActiveForegroundProcess.mockReturnValue(null);
      expect(connectionStore.activeDesktopConnectionState).toBeUndefined();
    });

    it('returns undefined for local foreground process', () => {
      mockActiveForegroundProcess.mockReturnValue({
        id: 'p1'
      });
      expect(connectionStore.activeDesktopConnectionState).toBeUndefined();
    });
  });

  describe('getAffectedProcessIds', () => {
    it('finds all processes sharing a connectionKey', () => {
      setupSessionManagers([
        { id: 'sm-ws', connectionKind: 'ssh', connectionUri: 'workspace://user@host:22' },
      ]);
      mockDesktops.mockReturnValue([
        {
          id: 'd1',
          processes: [
            { id: 'p1', sessionManagerId: 'sm-ws' },
            { id: 'p2' }
          ]
        },
        {
          id: 'd2',
          processes: [
            { id: 'p3', sessionManagerId: 'sm-ws' }
          ]
        }
      ]);

      const ids = connectionStore.getAffectedProcessIds('user@host:22');
      expect(ids).toEqual(['p1', 'p3']);
    });

    it('returns empty array for no matches', () => {
      mockDesktops.mockReturnValue([]);
      expect(connectionStore.getAffectedProcessIds('nope')).toEqual([]);
    });
  });

  describe('getAffectedDesktopIds', () => {
    it('finds all desktops with affected processes', () => {
      setupSessionManagers([
        { id: 'sm-ws', connectionKind: 'ssh', connectionUri: 'workspace://user@host:22' },
        { id: 'sm-wsl', connectionKind: 'wsl', connectionUri: 'wsl://Ubuntu' },
      ]);
      mockDesktops.mockReturnValue([
        {
          id: 'd1',
          processes: [{ id: 'p1', sessionManagerId: 'sm-ws' }]
        },
        {
          id: 'd2',
          processes: [{ id: 'p2' }]
        },
        {
          id: 'd3',
          processes: [{ id: 'p3', sessionManagerId: 'sm-wsl' }]
        }
      ]);

      expect(connectionStore.getAffectedDesktopIds('user@host:22')).toEqual(['d1']);
      expect(connectionStore.getAffectedDesktopIds('Ubuntu')).toEqual(['d3']);
    });
  });

  describe('reconnect / cancelReconnect', () => {
    it('asks the backend to reconnect, and says whether it had anything to retry', async () => {
      mockTryRequest.mockResolvedValueOnce({ ok: true, value: { triggered: true } });
      await expect(connectionStore.reconnect('user@host:22')).resolves.toBe(true);
      expect(mockTryRequest).toHaveBeenCalledWith('connection:reconnect', { connectionKey: 'user@host:22' });
      mockTryRequest.mockResolvedValueOnce({ ok: false, error: new Error('gone') });
      await expect(connectionStore.reconnect('user@host:22')).resolves.toBe(false);
    });

    it('sends connection:cancelReconnect message', () => {
      connectionStore.cancelReconnect('user@host:22');
      expect(mockSend).toHaveBeenCalledWith('connection:cancelReconnect', { connectionKey: 'user@host:22' });
    });
  });

  describe('disconnect', () => {
    beforeEach(() => resetHeardDisconnects());

    it('asks for connection:detach by key, never sm:disconnect (§4.2)', async () => {
      mockTryRequest.mockClear();
      await expect(connectionStore.disconnect('user@host:22')).resolves.toBe(true);
      expect(mockTryRequest).toHaveBeenCalledWith('connection:detach', { connectionKey: 'user@host:22', disconnectId: expect.any(String) });
      expect(mockSend).not.toHaveBeenCalledWith('sm:disconnect', expect.anything());
      // What is opened next can say it came after this press.
      expect(userOpened().userOpened!.seenDisconnects).toEqual([mockTryRequest.mock.calls[0][1].disconnectId]);
    });

    it('hears of a disconnect pressed in another window', () => {
      emit('connection:stateChanged', { connectionKey: 'user@host:22', state: 'disconnected', disconnectId: 'elsewhere' });
      expect(userOpened().userOpened!.seenDisconnects).toEqual(['elsewhere']);
    });

    it('a page that loads, or whose link comes back, learns which hosts are held', async () => {
      const held = (id: string) => ({ ok: true, value: { held: [{ connectionKey: 'user@host:22', disconnectId: id }] } });
      mockTryRequest.mockResolvedValueOnce(held('before-load'));
      connectionStore.initialize();
      await Promise.resolve();
      await Promise.resolve();
      expect(mockTryRequest).toHaveBeenLastCalledWith('connection:disconnects', {});
      expect(connectionStore.getConnectionState('user@host:22')?.state).toBe('disconnected');
      expect(userOpened().userOpened!.seenDisconnects).toEqual(['before-load']);

      mockTryRequest.mockResolvedValueOnce(held('while-away'));
      emit('__connectionChange', { status: 'connected', reconnected: true });
      await Promise.resolve();
      await Promise.resolve();
      expect(userOpened().userOpened!.seenDisconnects).toEqual(['while-away']);
    });

    it('a page that was not there to hear it asks which connected hosts keep an early build', async () => {
      const early = [{ connectionKey: 'user@host:22', build: 'a1b2', until: 9 }, { connectionKey: 'gone@host:22', build: 'c3d4', until: 9 }, null];
      mockTryRequest.mockResolvedValueOnce({ ok: true, value: { held: [{ connectionKey: 'gone@host:22', disconnectId: 'd' }], earlyBuilds: early } });
      connectionStore.initialize();
      await Promise.resolve();
      await Promise.resolve();
      expect(connectionStore.getEarlyBuild('user@host:22')).toEqual({ build: 'a1b2', until: 9 });
      expect(connectionStore.getEarlyBuild('gone@host:22')).toBeUndefined();
    });

    it('a host that ended its early build while the page could not hear it loses the tag', async () => {
      connectionStore.initialize();
      await Promise.resolve();
      await Promise.resolve();
      emit('connection:earlyBuildAttached', { connectionKey: 'ended@host:22', build: 'a1b2', until: 9 });
      expect(connectionStore.getEarlyBuild('ended@host:22')).toBeDefined();
      let answer!: (value: unknown) => void;
      mockTryRequest.mockReturnValueOnce(new Promise((resolve) => { answer = resolve; }));
      emit('__connectionChange', { status: 'connected', reconnected: true });
      emit('connection:earlyBuildAttached', { connectionKey: 'new@host:22', build: 'c3d4', until: 9 });
      answer({ ok: true, value: { held: [], earlyBuilds: [{ connectionKey: 'new@host:22', build: 'old', until: 1 }] } });
      await Promise.resolve();
      await Promise.resolve();
      expect(connectionStore.getEarlyBuild('ended@host:22')).toBeUndefined();
      expect(connectionStore.getEarlyBuild('new@host:22')).toEqual({ build: 'c3d4', until: 9 });
    });

    it('reports a refused detach', async () => {
      mockTryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'no' } });
      await expect(connectionStore.disconnect('user@host:22')).resolves.toBe(false);
    });
  });

  describe('cleanup', () => {
    it('clears state and unsubscribes from messages', () => {
      emit('connection:stateChanged', {
        connectionKey: 'user@host:22',
        state: 'connected'
      });
      expect(connectionStore.getConnectionState('user@host:22')).toBeDefined();

      connectionStore.cleanup();

      expect(connectionStore.getConnectionState('user@host:22')).toBeUndefined();
      expect(connectionStore.connectionStates.size).toBe(0);

      emit('connection:stateChanged', {
        connectionKey: 'user@host:22',
        state: 'failed'
      });
      expect(connectionStore.getConnectionState('user@host:22')).toBeUndefined();
    });
  });

  describe('connectionStates getter', () => {
    it('exposes the full map', () => {
      emit('connection:stateChanged', { connectionKey: 'a', state: 'connected' });
      emit('connection:stateChanged', { connectionKey: 'b', state: 'failed', error: 'timeout' });

      const states = connectionStore.connectionStates;
      expect(states.size).toBe(2);
      expect(states.get('a')!.state).toBe('connected');
      expect(states.get('b')!.state).toBe('failed');
    });
  });

  describe('getDesktopWorstState', () => {
    it('returns undefined for desktop with no remote processes', () => {
      mockDesktops.mockReturnValue([{
        id: 'd1',
        processes: [{ id: 'p1' }]
      }]);
      expect(connectionStore.getDesktopWorstState('d1')).toBeUndefined();
    });

    it('returns undefined for unknown desktop', () => {
      expect(connectionStore.getDesktopWorstState('nonexistent')).toBeUndefined();
    });

    it('returns the single remote connection state', () => {
      setupSessionManager('sm-ws', 'ssh', 'workspace://user@host:22');
      mockDesktops.mockReturnValue([{
        id: 'd1',
        processes: [{ id: 'p1', sessionManagerId: 'sm-ws' }]
      }]);
      emit('connection:stateChanged', { connectionKey: 'user@host:22', state: 'connected' });

      const state = connectionStore.getDesktopWorstState('d1');
      expect(state).toBeDefined();
      expect(state!.state).toBe('connected');
    });

    it('returns the worst state across multiple connections', () => {
      setupSessionManagers([
        { id: 'sm-ws', connectionKind: 'ssh', connectionUri: 'workspace://user@host1:22' },
        { id: 'sm-wsl', connectionKind: 'wsl', connectionUri: 'wsl://Ubuntu' },
      ]);
      mockDesktops.mockReturnValue([{
        id: 'd1',
        processes: [
          { id: 'p1', sessionManagerId: 'sm-ws' },
          { id: 'p2', sessionManagerId: 'sm-wsl' }
        ]
      }]);
      emit('connection:stateChanged', { connectionKey: 'user@host1:22', state: 'connected' });
      emit('connection:stateChanged', { connectionKey: 'Ubuntu', state: 'failed', error: 'timeout' });

      const state = connectionStore.getDesktopWorstState('d1');
      expect(state!.state).toBe('failed');
    });

    it('ranks severity: failed > disconnected > reconnecting > connected', () => {
      setupSessionManagers([
        { id: 'sm-a', connectionKind: 'ssh', connectionUri: 'workspace://a:22' },
        { id: 'sm-b', connectionKind: 'ssh', connectionUri: 'workspace://b:22' },
        { id: 'sm-c', connectionKind: 'ssh', connectionUri: 'workspace://c:22' },
      ]);
      mockDesktops.mockReturnValue([{
        id: 'd1',
        processes: [
          { id: 'p1', sessionManagerId: 'sm-a' },
          { id: 'p2', sessionManagerId: 'sm-b' },
          { id: 'p3', sessionManagerId: 'sm-c' }
        ]
      }]);
      emit('connection:stateChanged', { connectionKey: 'a:22', state: 'connected' });
      emit('connection:stateChanged', { connectionKey: 'b:22', state: 'reconnecting', attempt: 1 });
      emit('connection:stateChanged', { connectionKey: 'c:22', state: 'disconnected' });

      expect(connectionStore.getDesktopWorstState('d1')!.state).toBe('disconnected');
    });

    it('deduplicates processes sharing the same connectionKey', () => {
      setupSessionManager('sm-ws', 'ssh', 'workspace://user@host:22');
      mockDesktops.mockReturnValue([{
        id: 'd1',
        processes: [
          { id: 'p1', sessionManagerId: 'sm-ws' },
          { id: 'p2', sessionManagerId: 'sm-ws' }
        ]
      }]);
      emit('connection:stateChanged', { connectionKey: 'user@host:22', state: 'reconnecting', attempt: 2 });

      const state = connectionStore.getDesktopWorstState('d1');
      expect(state!.state).toBe('reconnecting');
    });
  });

  describe('desktopHasRemoteProcesses', () => {
    it('returns false for unknown desktop', () => {
      expect(connectionStore.desktopHasRemoteProcesses('nonexistent')).toBe(false);
    });

    it('returns false for desktop with only local processes', () => {
      mockDesktops.mockReturnValue([{
        id: 'd1',
        processes: [{ id: 'p1' }]
      }]);
      expect(connectionStore.desktopHasRemoteProcesses('d1')).toBe(false);
    });

    it('returns true for desktop with remote processes', () => {
      setupSessionManager('sm-ws', 'ssh', 'workspace://user@host:22');
      mockDesktops.mockReturnValue([{
        id: 'd1',
        processes: [
          { id: 'p1' },
          { id: 'p2', sessionManagerId: 'sm-ws' }
        ]
      }]);
      expect(connectionStore.desktopHasRemoteProcesses('d1')).toBe(true);
    });
  });

  // DESIGN-2: Connecting state, failureReason, cancel wiring.
  describe('DESIGN-2 connecting / failed / cancel', () => {
    it('tracks connecting state with failureReason undefined', () => {
      emit('connection:stateChanged', {
        connectionKey: 'user@host:22',
        state: 'connecting'
      });

      const state = connectionStore.getConnectionState('user@host:22');
      expect(state!.state).toBe('connecting');
      expect(state!.failureReason).toBeUndefined();
      expect(state!.since).toBeGreaterThan(0);
    });

    it('records failureReason on failed state', () => {
      emit('connection:stateChanged', {
        connectionKey: 'user@host:22',
        state: 'failed',
        error: 'hung bootstrap',
        failureReason: 'timeout'
      });

      const state = connectionStore.getConnectionState('user@host:22');
      expect(state!.state).toBe('failed');
      expect(state!.failureReason).toBe('timeout');
      expect(formatFailureReason(state!)).toBe('hung bootstrap');
    });

    it('formatFailureReason falls back to a friendly default when error is empty', () => {
      expect(
        formatFailureReason({ state: 'failed', failureReason: 'timeout' })
      ).toBe('Connection timed out');
      expect(
        formatFailureReason({ state: 'failed', failureReason: 'authfailed' })
      ).toBe('Authentication failed');
      expect(
        formatFailureReason({ state: 'failed', failureReason: 'probefailed' })
      ).toBe('Remote environment probe failed');
      expect(
        formatFailureReason({ state: 'failed', failureReason: 'uploadfailed' })
      ).toBe('Session server upload failed');
      expect(
        formatFailureReason({ state: 'failed', failureReason: 'deployfailed' })
      ).toBe('Session server deployment failed');
      expect(
        formatFailureReason({ state: 'failed', failureReason: 'cancelled' })
      ).toBe('Cancelled');
      // The transport reports an unusable ssh config as ConfigInvalid; it has its own label, not
      // the generic "Connection failed".
      expect(
        formatFailureReason({ state: 'failed', failureReason: 'configinvalid' })
      ).toBe('The SSH config for this host could not be applied');
      // A host whose session data is from a newer build: the fix is updating this app.
      expect(
        formatFailureReason({ state: 'failed', failureReason: 'serverdatanewer' })
      ).toBe('This host has session data from a newer BeagleTerm — update this app to connect');
      // A host the user disconnected: a background connect is refused, and Reconnect is the way back.
      expect(
        formatFailureReason({ state: 'failed', failureReason: 'detachedbyuser' })
      ).toBe('You disconnected this host — reconnect it to use it again');
      expect(formatFailureReason({ state: 'failed' })).toBe('Connection failed');
    });

    it('shows a host as being installed on only after the backend took the yes, and until that connect ends', async () => {
      const say = (state: string) => emit('connection:stateChanged', { connectionKey: 'u@fresh:22', state });
      mockTryRequest.mockResolvedValueOnce({ ok: true, value: { allowed: false } });
      expect(await connectionStore.allowInstall('u@fresh:22')).toBe(false);
      expect(connectionStore.isInstalling('u@fresh:22')).toBe(false);

      mockTryRequest.mockResolvedValueOnce({ ok: true, value: { allowed: true } });
      expect(await connectionStore.allowInstall('u@fresh:22')).toBe(true);
      expect(connectionStore.isInstalling('u@fresh:22')).toBe(false); // nothing runs yet
      say('connecting');
      expect(connectionStore.isInstalling('u@fresh:22')).toBe(true);
      say('failed');
      expect(connectionStore.isInstalling('u@fresh:22')).toBe(false);
    });

    it('cancelConnect sends workspace:cancel with connectionKey', () => {
      connectionStore.cancelConnect('user@host:22');
      expect(mockSend).toHaveBeenCalledWith('workspace:cancel', {
        connectionKey: 'user@host:22'
      });
    });

    it('findConnectionStateForProfile looks up the key the backend sent with the profile', () => {
      emit('connection:stateChanged', {
        connectionKey: 'bob@example:22',
        state: 'connecting'
      });
      const match = connectionStore.findConnectionStateForProfile({ connectionKey: 'bob@example:22' });
      expect(match).toBeDefined();
      expect(match!.connectionKey).toBe('bob@example:22');
      expect(match!.state.state).toBe('connecting');
    });

    // The old page-side copy keyed a user-less profile '@example:22' and took ANY key ending in it,
    // so another account's connection to the same host showed as this profile's (and its cancel
    // button cancelled that connection). The backend's key names the account the connect uses.
    it("findConnectionStateForProfile never takes another account's connection to the same host", () => {
      emit('connection:stateChanged', {
        connectionKey: 'alice@example:22',
        state: 'failed',
        failureReason: 'timeout',
        error: 'timed out'
      });
      expect(connectionStore.findConnectionStateForProfile({ connectionKey: 'bob@example:22' })).toBeUndefined();
      // A profile with no session server has no key, and so no connection state.
      expect(connectionStore.findConnectionStateForProfile({})).toBeUndefined();
    });

    it('preserves `since` across same-state re-emissions but resets on transition', () => {
      emit('connection:stateChanged', {
        connectionKey: 'Ubuntu',
        state: 'connecting'
      });
      const first = connectionStore.getConnectionState('Ubuntu')!.since!;

      // Same-state re-emit preserves `since`.
      emit('connection:stateChanged', {
        connectionKey: 'Ubuntu',
        state: 'connecting'
      });
      expect(connectionStore.getConnectionState('Ubuntu')!.since).toBe(first);

      // Different state transition resets.
      emit('connection:stateChanged', {
        connectionKey: 'Ubuntu',
        state: 'failed',
        failureReason: 'timeout'
      });
      expect(
        connectionStore.getConnectionState('Ubuntu')!.since
      ).toBeGreaterThanOrEqual(first);
    });
  });
});
