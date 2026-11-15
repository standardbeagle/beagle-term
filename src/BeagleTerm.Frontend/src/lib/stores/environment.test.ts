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
  onConnectionChange: vi.fn(() => () => {})
}));

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

import { environmentStore, MAX_ENVIRONMENT_SESSIONS } from './environment.svelte';

const baseEnv = {
  user: 'testuser',
  hostname: 'testhost',
  cwd: '/home/testuser',
  home: '/home/testuser',
  gitBranch: null,
  gitRepo: null,
  pythonVersion: null,
  platform: 'linux',
  powerShellVersion: '7.4.0'
};

describe('environmentStore', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    environmentStore.cleanup();
    environmentStore.initialize();
  });

  describe('initialize', () => {
    // This asserted that init fires an UNSCOPED getEnvironment. That request resolves the
    // literal session id "default" on the backend, which is never registered — so it failed on
    // every page load and populated nothing. The test was pinning a call that could only error.
    it('does not make an unscoped getEnvironment request on init', () => {
      const unscoped = mockSend.mock.calls.filter(
        ([type, payload]) => type === 'getEnvironment' && !(payload as { sessionId?: string })?.sessionId
      );
      expect(unscoped).toEqual([]);
    });

    it('asks for a specific session when refreshed with one', () => {
      mockSend.mockClear();
      environmentStore.refresh('sess-1');
      expect(mockSend).toHaveBeenCalledWith('getEnvironment', { sessionId: 'sess-1' });
    });
  });

  describe('environment:info without sessionId (global)', () => {
    it('updates latestInfo (info getter)', () => {
      emit('environment:info', { ...baseEnv, cwd: '/global-cwd' });
      expect(environmentStore.info?.cwd).toBe('/global-cwd');
    });

    it('getInfo(null) returns latestInfo', () => {
      emit('environment:info', { ...baseEnv, cwd: '/global-cwd' });
      expect(environmentStore.getInfo(null)?.cwd).toBe('/global-cwd');
    });

    it('getInfo(undefined) returns latestInfo', () => {
      emit('environment:info', { ...baseEnv, cwd: '/global-cwd' });
      expect(environmentStore.getInfo(undefined)?.cwd).toBe('/global-cwd');
    });
  });

  describe('environment:info with sessionId (session-scoped)', () => {
    it('stores per-session info accessible via getInfo(sessionId)', () => {
      emit('environment:info', { ...baseEnv, cwd: '/session-a', sessionId: 'sess-a' });
      expect(environmentStore.getInfo('sess-a')?.cwd).toBe('/session-a');
    });

    it('does NOT update latestInfo when sessionId is present', () => {
      emit('environment:info', { ...baseEnv, cwd: '/global-initial' });
      emit('environment:info', { ...baseEnv, cwd: '/session-a', sessionId: 'sess-a' });
      // latestInfo must still be the global-initial value
      expect(environmentStore.info?.cwd).toBe('/global-initial');
    });

    it('two sessions are tracked independently', () => {
      emit('environment:info', { ...baseEnv, cwd: '/home/desk1', sessionId: 'sess-1' });
      emit('environment:info', { ...baseEnv, cwd: '/home/desk2', sessionId: 'sess-2' });

      expect(environmentStore.getInfo('sess-1')?.cwd).toBe('/home/desk1');
      expect(environmentStore.getInfo('sess-2')?.cwd).toBe('/home/desk2');
    });

    it('updating one session does not affect the other', () => {
      emit('environment:info', { ...baseEnv, cwd: '/home/desk1', sessionId: 'sess-1' });
      emit('environment:info', { ...baseEnv, cwd: '/home/desk2', sessionId: 'sess-2' });
      emit('environment:info', { ...baseEnv, cwd: '/tmp/new-desk1', sessionId: 'sess-1' });

      expect(environmentStore.getInfo('sess-1')?.cwd).toBe('/tmp/new-desk1');
      expect(environmentStore.getInfo('sess-2')?.cwd).toBe('/home/desk2');
    });

    it('getInfo(sessionId) falls back to latestInfo when session has no entry', () => {
      emit('environment:info', { ...baseEnv, cwd: '/global-fallback' });
      // No session-specific entry for 'unknown-sess'
      expect(environmentStore.getInfo('unknown-sess')?.cwd).toBe('/global-fallback');
    });
  });

  describe('multiple desktop CWD isolation', () => {
    it('session-specific cd does not pollute other desktops via latestInfo', () => {
      // Establish a known global latestInfo (simulates initial environment:get response)
      emit('environment:info', { ...baseEnv, cwd: '/home/testuser' });
      expect(environmentStore.info?.cwd).toBe('/home/testuser');

      // Both desktops get session-specific env updates (cd operations)
      emit('environment:info', { ...baseEnv, cwd: '/projects', sessionId: 'desktop-1-sess' });
      emit('environment:info', { ...baseEnv, cwd: '/home/testuser', sessionId: 'desktop-2-sess' });

      // Desktop 1 changes directory
      emit('environment:info', { ...baseEnv, cwd: '/projects/myapp', sessionId: 'desktop-1-sess' });

      // Desktop 2 CWD must be unchanged
      expect(environmentStore.getInfo('desktop-2-sess')?.cwd).toBe('/home/testuser');
      // latestInfo must still be the original global value — session-scoped events must NOT update it
      expect(environmentStore.info?.cwd).toBe('/home/testuser');
    });
  });

  describe('setCwd', () => {
    it('merges the cwd patch over latestInfo when the session has no entry', () => {
      // Global env info establishes the latestInfo fallback (user/home/version/...).
      emit('environment:info', { ...baseEnv, cwd: '/orig', gitBranch: 'main' });

      environmentStore.setCwd('setcwd-new', '/patched/path');

      // The bug: a bare { cwd } entry shadowed the fallback, blanking these fields.
      const info = environmentStore.getInfo('setcwd-new');
      expect(info).toMatchObject({
        cwd: '/patched/path',
        user: 'testuser',
        home: '/home/testuser',
        powerShellVersion: '7.4.0',
        gitBranch: 'main',
      });
    });

    it('changes only cwd when the session already has a full entry', () => {
      emit('environment:info', { ...baseEnv, cwd: '/a', user: 'bob', gitBranch: 'dev', sessionId: 'setcwd-full' });

      environmentStore.setCwd('setcwd-full', '/b');

      expect(environmentStore.getInfo('setcwd-full')).toMatchObject({
        cwd: '/b',
        user: 'bob',
        gitBranch: 'dev',
        powerShellVersion: '7.4.0',
      });
    });

    it('is a no-op when sessionId is empty', () => {
      emit('environment:info', { ...baseEnv, cwd: '/global' });

      environmentStore.setCwd('', '/ignored');

      // No bogus '' entry created; getInfo('') returns the latestInfo fallback.
      expect(environmentStore.getInfo('')?.cwd).toBe('/global');
    });

    it('is a no-op when cwd is empty (no shadow entry created)', () => {
      emit('environment:info', { ...baseEnv, cwd: '/global', user: 'dave' });

      environmentStore.setCwd('setcwd-emptycwd', '');

      // The session has no entry, so getInfo falls back to latestInfo with all fields.
      expect(environmentStore.getInfo('setcwd-emptycwd')).toMatchObject({ cwd: '/global', user: 'dave' });
    });
  });

  describe('cleanup', () => {
    it('stops responding to environment:info after cleanup', () => {
      emit('environment:info', { ...baseEnv, cwd: '/before-cleanup' });
      expect(environmentStore.info?.cwd).toBe('/before-cleanup');

      environmentStore.cleanup();

      emit('environment:info', { ...baseEnv, cwd: '/after-cleanup' });
      expect(environmentStore.info?.cwd).toBe('/before-cleanup');
    });
  });

  describe('retention', () => {
    it('forgets a session manager on sm:disconnected', () => {
      emit('environment:info', { ...baseEnv, cwd: '/gone', sessionId: 'sm-gone' });
      emit('environment:info', { ...baseEnv, cwd: '/kept', sessionId: 'sm-kept' });

      emit('sm:disconnected', { sessionManagerId: 'sm-gone' });

      expect(environmentStore.getSessionInfo('sm-gone')).toBeNull();
      expect(environmentStore.getSessionInfo('sm-kept')?.cwd).toBe('/kept');
    });

    it('caps the sessions it holds, evicting the least recently updated', () => {
      for (let i = 0; i < MAX_ENVIRONMENT_SESSIONS + 30; i++) {
        environmentStore.setCwd(`cap-${i}`, `/d${i}`);
        // Keep the first one fresh: it must survive the eviction.
        environmentStore.setCwd('cap-0', '/fresh');
      }
      expect(environmentStore.sessionCount).toBeLessThanOrEqual(MAX_ENVIRONMENT_SESSIONS);
      expect(environmentStore.getSessionInfo('cap-0')?.cwd).toBe('/fresh');
      expect(environmentStore.getSessionInfo('cap-1')).toBeNull();
    });
  });

  describe('refresh', () => {
    it('sends getEnvironment without sessionId when called without args', () => {
      mockSend.mockClear();
      environmentStore.refresh();
      expect(mockSend).toHaveBeenCalledWith('getEnvironment', {});
    });

    it('sends getEnvironment with sessionId when called with a session', () => {
      mockSend.mockClear();
      environmentStore.refresh('my-session');
      expect(mockSend).toHaveBeenCalledWith('getEnvironment', { sessionId: 'my-session' });
    });

    it('sends getEnvironment without sessionId when called with null', () => {
      mockSend.mockClear();
      environmentStore.refresh(null);
      expect(mockSend).toHaveBeenCalledWith('getEnvironment', {});
    });
  });
});
