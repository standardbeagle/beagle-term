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
      emit('environment:info', { ...baseEnv, cwd: '/work/new-desk1', sessionId: 'sess-1' });

      expect(environmentStore.getInfo('sess-1')?.cwd).toBe('/work/new-desk1');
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
      });
      // ...but NOT the git fields: latestInfo's branch belongs to another session's directory
      // (spec §6.1). Unknown until an identity arrives with the cwd.
      expect(info?.gitBranch).toBeUndefined();
      expect(info?.repo).toBeUndefined();
    });

    it('changes only cwd when the session already has a full entry', () => {
      emit('environment:info', { ...baseEnv, cwd: '/a', user: 'bob', gitBranch: 'dev', sessionId: 'setcwd-full' });

      environmentStore.setCwd('setcwd-full', '/b');

      const info = environmentStore.getInfo('setcwd-full');
      expect(info).toMatchObject({
        cwd: '/b',
        user: 'bob',
        powerShellVersion: '7.4.0',
      });
      // The branch described /a; the session is in /b now and nothing said what /b is.
      expect(info?.gitBranch).toBeUndefined();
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

  // B1 / spec §6.1: the repository identity arrives with the cwd, or the git fields are cleared;
  // a delivery older than the one held is dropped.
  describe('setCwd with a repository identity', () => {
    const app = { state: 'repo' as const, root: '/w/app', mainRoot: '/w/app', branch: 'main', isLinkedWorktree: false, originUrl: 'github.com/Acme/App' };
    const docs = { state: 'repo' as const, root: '/w/docs', mainRoot: '/w/docs', branch: 'trunk', isLinkedWorktree: false };

    it('carries the identity into getSessionInfo, with its branch and root', () => {
      environmentStore.setCwd('r-1', '/w/app/src', { repo: app, repoSeq: 1 });
      expect(environmentStore.getSessionInfo('r-1')).toMatchObject({
        cwd: '/w/app/src', repo: app, repoSeq: 1, gitBranch: 'main', gitRepo: '/w/app'
      });
    });

    it('clears the identity when the next cwd arrives without one', () => {
      environmentStore.setCwd('r-2', '/w/app', { repo: app, repoSeq: 1 });
      environmentStore.setCwd('r-2', '/work');
      const info = environmentStore.getSessionInfo('r-2');
      expect(info?.cwd).toBe('/work');
      expect(info?.repo).toBeUndefined();
      expect(info?.gitBranch).toBeUndefined();
      expect(info?.gitRepo).toBeUndefined();
    });

    it('never borrows the identity or branch from the global latestInfo', () => {
      emit('environment:info', { ...baseEnv, cwd: '/w/app', gitBranch: 'main', gitRepo: '/w/app', repo: app });
      environmentStore.setCwd('r-3', '/somewhere');
      const info = environmentStore.getSessionInfo('r-3');
      expect(info?.repo).toBeUndefined();
      expect(info?.gitBranch).toBeUndefined();
      expect(info?.user).toBe('testuser');
    });

    it('a "none" identity is kept as known-not-a-repository, with no branch', () => {
      environmentStore.setCwd('r-4', '/work', { repo: { state: 'none' }, repoSeq: 2 });
      const info = environmentStore.getSessionInfo('r-4');
      expect(info?.repo).toEqual({ state: 'none' });
      expect(info?.gitBranch).toBeUndefined();
    });

    it('drops a delivery older than the one held, cwd and all', () => {
      environmentStore.setCwd('r-5', '/w/docs', { repo: docs, repoSeq: 5 });
      environmentStore.setCwd('r-5', '/w/app', { repo: app, repoSeq: 4 });
      expect(environmentStore.getSessionInfo('r-5')).toMatchObject({ cwd: '/w/docs', repo: docs, repoSeq: 5 });
    });

    it('accepts an equal sequence (a connect reply read after the completion it follows)', () => {
      environmentStore.setCwd('r-6', '/w/app', { repo: app, repoSeq: 5 });
      environmentStore.setCwd('r-6', '/w/docs', { repo: docs, repoSeq: 5 });
      expect(environmentStore.getSessionInfo('r-6')?.repo).toEqual(docs);
    });

    it('a delivery with no sequence (an older daemon) applies and keeps the sequence held', () => {
      environmentStore.setCwd('r-7', '/w/app', { repo: app, repoSeq: 5 });
      environmentStore.setCwd('r-7', '/w/docs', { repo: docs });
      expect(environmentStore.getSessionInfo('r-7')).toMatchObject({ cwd: '/w/docs', repo: docs, repoSeq: 5 });
      // ...and a later stale numbered delivery is still refused against it.
      environmentStore.setCwd('r-7', '/w/app', { repo: app, repoSeq: 4 });
      expect(environmentStore.getSessionInfo('r-7')?.cwd).toBe('/w/docs');
    });

    it('a reply made without the daemon keeps the branch a command reported for the folder', () => {
      environmentStore.setCwd('bare-1', '/w/app', { repo: app, repoSeq: 3 });
      const guess = { ...baseEnv, cwd: '/w/app', home: '~', repoSeq: null, fallback: true, sessionId: 'bare-1' };
      emit('environment:info', guess);
      expect(environmentStore.getSessionInfo('bare-1')).toMatchObject({ gitBranch: 'main', gitRepo: '/w/app', repo: app });
      // The daemon's own reply without a branch is its word, an older one's without a sequence too: none now.
      emit('environment:info', { ...baseEnv, cwd: '/w/app', repoSeq: null, sessionId: 'bare-1' });
      expect(environmentStore.getSessionInfo('bare-1')).toMatchObject({ gitBranch: null, home: '/home/testuser' });
      // ...and what it said of the machine stays over a later guess.
      emit('environment:info', guess);
      expect(environmentStore.getSessionInfo('bare-1')?.home).toBe('/home/testuser');
    });

    it('a session-scoped environment:info keeps the identity it does not carry', () => {
      environmentStore.setCwd('r-8', '/w/app', { repo: app, repoSeq: 2 });
      emit('environment:info', { ...baseEnv, cwd: '/w/app', sessionId: 'r-8' });
      expect(environmentStore.getSessionInfo('r-8')).toMatchObject({ repo: app, repoSeq: 2 });
    });

    it('a reply asked for before the last cd keeps the newer folder and its branch', () => {
      environmentStore.setCwd('late-1', '/w/app', { repo: app, repoSeq: 3 });
      emit('environment:info', { ...baseEnv, cwd: '/home/testuser', repoSeq: 2, sessionId: 'late-1' });
      expect(environmentStore.getSessionInfo('late-1')).toMatchObject({
        cwd: '/w/app', gitBranch: 'main', gitRepo: '/w/app', repo: app, repoSeq: 3,
        // What it says of the machine still counts.
        user: 'testuser', powerShellVersion: '7.4.0'
      });
    });

    it('a reply asked for before a git switch in the same folder keeps the newer branch', () => {
      environmentStore.setCwd('late-2', '/w/app', { repo: app, repoSeq: 3 });
      emit('environment:info', { ...baseEnv, cwd: '/w/app', gitBranch: 'old', repoSeq: 2, sessionId: 'late-2' });
      expect(environmentStore.getSessionInfo('late-2')?.gitBranch).toBe('main');
    });

    it('an older daemon numbers no reply: one for another folder is the late one', () => {
      environmentStore.setCwd('late-3', '/w/app', { repo: app, repoSeq: 3 });
      emit('environment:info', { ...baseEnv, repoSeq: null, sessionId: 'late-3' });
      expect(environmentStore.getSessionInfo('late-3')).toMatchObject({ cwd: '/w/app', gitBranch: 'main', repoSeq: 3 });
    });

    it('a current reply for the same folder brings a branch switched elsewhere', () => {
      environmentStore.setCwd('now-1', '/w/app', { repo: app, repoSeq: 3 });
      emit('environment:info', { ...baseEnv, cwd: '/w/app', gitBranch: 'switched', repoSeq: 3, sessionId: 'now-1' });
      expect(environmentStore.getSessionInfo('now-1')).toMatchObject({ gitBranch: 'switched', repo: app, repoSeq: 3 });
    });

    it('a newer reply for another folder drops the identity of the folder left', () => {
      environmentStore.setCwd('now-2', '/w/app', { repo: app, repoSeq: 3 });
      emit('environment:info', { ...baseEnv, cwd: '/w/elsewhere', repoSeq: 4, sessionId: 'now-2' });
      const info = environmentStore.getSessionInfo('now-2');
      expect(info).toMatchObject({ cwd: '/w/elsewhere', repoSeq: 4 });
      expect(info?.repo).toBeUndefined();
    });

    it('identities are per session', () => {
      environmentStore.setCwd('r-9a', '/w/app', { repo: app, repoSeq: 1 });
      environmentStore.setCwd('r-9b', '/w/docs', { repo: docs, repoSeq: 1 });
      expect(environmentStore.getSessionInfo('r-9a')?.repo).toEqual(app);
      expect(environmentStore.getSessionInfo('r-9b')?.repo).toEqual(docs);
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

    it('keeps a session manager the daemon retained (sm:disconnected retained: true)', () => {
      emit('environment:info', { ...baseEnv, cwd: '/still', sessionId: 'sm-retained' });
      emit('sm:disconnected', { sessionManagerId: 'sm-retained', retained: true });
      expect(environmentStore.getSessionInfo('sm-retained')?.cwd).toBe('/still');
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
