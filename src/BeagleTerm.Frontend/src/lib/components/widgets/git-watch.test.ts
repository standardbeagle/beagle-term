import { describe, it, expect, vi, beforeEach } from 'vitest';

const { handlers, watch, unwatch } = vi.hoisted(() => ({
  handlers: new Map<string, (p: unknown) => void>(),
  watch: vi.fn(),
  unwatch: vi.fn(),
}));
vi.mock('$lib/stores/messages', () => ({
  on: (type: string, fn: (p: unknown) => void) => {
    handlers.set(type, fn);
    return () => handlers.delete(type);
  },
  send: vi.fn(),
}));
vi.mock('$lib/stores/filetree.svelte', () => ({ fileTreeStore: { watch, unwatch } }));

import { gitWatchDirs, isRelevantChange, createRefreshScheduler, watchGitRepo, type Timers } from './git-watch';

/** A manual clock for the scheduler. */
function fakeTimers() {
  let now = 0;
  let next = 1;
  const pending = new Map<number, { at: number; fn: () => void }>();
  const timers: Timers = {
    now: () => now,
    set: (fn, ms) => { const id = next++; pending.set(id, { at: now + ms, fn }); return id; },
    clear: (h) => { pending.delete(h as number); },
  };
  const flush = async () => { for (let i = 0; i < 10; i++) await Promise.resolve(); };
  async function advance(ms: number) {
    await flush();
    const until = now + ms;
    for (;;) {
      const due = [...pending.entries()].filter(([, t]) => t.at <= until).sort((a, b) => a[1].at - b[1].at)[0];
      if (!due) break;
      pending.delete(due[0]);
      now = due[1].at;
      due[1].fn();
      await flush();
    }
    now = until;
  }
  return { timers, advance };
}

describe('what a panel watches', () => {
  it('watches the root, .git and its branch and tag refs, in the path\'s own separator', () => {
    expect(gitWatchDirs('/repo/')).toEqual(['/repo', '/repo/.git', '/repo/.git/refs/heads', '/repo/.git/refs/tags']);
    expect(gitWatchDirs('C:\\src\\app')).toEqual(['C:\\src\\app', 'C:\\src\\app\\.git', 'C:\\src\\app\\.git\\refs\\heads', 'C:\\src\\app\\.git\\refs\\tags']);
  });

  it.each([
    ['/repo/.git/HEAD', true],
    ['/repo/.git/index', true],
    ['/repo/.git/MERGE_HEAD', true],
    ['/repo/.git/refs/heads/main', true],
    ['/repo/README.md', true],
    ['/repo/.git/index.lock', false],
    ['/repo/.git/refs/heads/main.lock', false],
    ['/repo/.git/objects', false],
    ['/repo/.git/COMMIT_EDITMSG', false],
    ['/repo/.git', false],
    ['/other/file', false],
  ])('%s relevant: %s', (path, want) => expect(isRelevantChange('/repo', path)).toBe(want));

  it('matches Windows paths whatever their slashes or drive case', () => {
    expect(isRelevantChange('C:\\src\\app', 'c:/src/app/.git/index')).toBe(true);
  });
});

describe('createRefreshScheduler', () => {
  it('folds a burst into one run after the debounce', async () => {
    const { timers, advance } = fakeTimers();
    const run = vi.fn();
    const s = createRefreshScheduler(run, { debounceMs: 100, minIntervalMs: 0, timers });
    s.poke(); s.poke(); s.poke();
    await advance(99);
    expect(run).not.toHaveBeenCalled();
    await advance(1);
    expect(run).toHaveBeenCalledTimes(1);
  });

  it('keeps runs apart by the floor, so a refresh\'s own echo cannot loop', async () => {
    const { timers, advance } = fakeTimers();
    const run = vi.fn();
    const s = createRefreshScheduler(run, { debounceMs: 10, minIntervalMs: 1000, timers });
    s.poke();
    await advance(10);
    s.poke(); // the echo
    await advance(500);
    expect(run).toHaveBeenCalledTimes(1);
    await advance(500);
    expect(run).toHaveBeenCalledTimes(2);
  });

  it('a poke during a run re-runs once after it, never alongside', async () => {
    const { timers, advance } = fakeTimers();
    let release!: () => void;
    let active = 0;
    let maxActive = 0;
    const run = vi.fn(async () => {
      active++; maxActive = Math.max(maxActive, active);
      await new Promise<void>((r) => (release = r));
      active--;
    });
    const s = createRefreshScheduler(run, { debounceMs: 10, minIntervalMs: 0, timers });
    s.poke();
    await advance(10);
    s.poke(); s.poke();
    release();
    await advance(20);
    release();
    await advance(20);
    expect(run).toHaveBeenCalledTimes(2);
    expect(maxActive).toBe(1);
  });

  it('does nothing after dispose', async () => {
    const { timers, advance } = fakeTimers();
    const run = vi.fn();
    const s = createRefreshScheduler(run, { debounceMs: 10, timers });
    s.poke();
    s.dispose();
    await advance(100);
    expect(run).not.toHaveBeenCalled();
  });
});

describe('watchGitRepo', () => {
  beforeEach(() => {
    handlers.clear();
    watch.mockClear();
    unwatch.mockClear();
  });

  it('takes the four watches and releases exactly those', () => {
    const stop = watchGitRepo({ sessionManagerId: 'sm1', repoPath: '/repo' }, () => {});
    expect(watch.mock.calls.map((c) => c[1])).toEqual(gitWatchDirs('/repo'));
    expect(handlers.has('filetree:event')).toBe(true);
    stop();
    expect(unwatch.mock.calls).toEqual(watch.mock.calls);
    expect(handlers.has('filetree:event')).toBe(false);
  });

  it('only reacts to its own host\'s relevant events', async () => {
    vi.useFakeTimers();
    try {
      const onChange = vi.fn();
      const stop = watchGitRepo({ sessionManagerId: 'sm1', repoPath: '/repo' }, onChange);
      const fire = handlers.get('filetree:event')!;
      fire({ sessionId: 'sm2', path: '/repo/.git/index', changeType: 'changed' });
      fire({ sessionId: 'sm1', path: '/repo/.git/index.lock', changeType: 'created' });
      await vi.advanceTimersByTimeAsync(2000);
      expect(onChange).not.toHaveBeenCalled();
      fire({ sessionId: 'sm1', path: '/repo/.git/refs/heads/main', changeType: 'changed' });
      await vi.advanceTimersByTimeAsync(2000);
      expect(onChange).toHaveBeenCalledTimes(1);
      fire({ sessionId: 'sm1', path: '/repo/.git/refs/tags', changeType: 'resync' });
      await vi.advanceTimersByTimeAsync(2000);
      expect(onChange).toHaveBeenCalledTimes(2);
      stop();
    } finally {
      vi.useRealTimers();
    }
  });

  it('also reacts to the message it was given', async () => {
    vi.useFakeTimers();
    try {
      const onChange = vi.fn();
      const stop = watchGitRepo({ sessionManagerId: 'sm1', repoPath: '/repo' }, onChange, 'git:historyProposed');
      handlers.get('git:historyProposed')!({});
      await vi.advanceTimersByTimeAsync(2000);
      expect(onChange).toHaveBeenCalledTimes(1);
      stop();
      expect(handlers.has('git:historyProposed')).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });

  it('does not watch for an unbound panel', () => {
    watchGitRepo({ sessionManagerId: '', repoPath: '/repo' }, () => {});
    expect(watch).not.toHaveBeenCalled();
  });
});
