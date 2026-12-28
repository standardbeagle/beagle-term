// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';
import {
  ATTEMPT_KEY,
  CHECK_INTERVAL_MS,
  COOLDOWN_MS,
  SKIP_WAITING_MESSAGE,
  VISIBLE_RECHECK_MS,
  createUpdater,
  decide,
  entryOf,
  pageIsIdle,
  parseHostBuild,
  saveResume,
  shortBuild,
  takeResume,
  wireUpdater,
  type HostBuild,
  type RegistrationLike,
  type UpdateEnv,
  type UpdateTriggers
} from './app-update';
import { SKIP_WAITING_MESSAGE as WORKER_SKIP_WAITING_MESSAGE } from './push-notify';
import { holdUpdates, updateHolds } from './update-holds';

const A = '/assets/mobile-AAAA1111.js';
const B = '/assets/mobile-BBBB2222.js';

function memory() {
  const m = new Map<string, string>();
  return {
    getItem: (k: string) => m.get(k) ?? null,
    setItem: (k: string, v: string) => void m.set(k, v),
    removeItem: (k: string) => void m.delete(k),
    map: m
  };
}

/** One page load: its own build, the host's answer, whether it is idle; storage shared across loads like the browser's. */
function page(opts: {
  own?: string | null;
  host?: HostBuild | null;
  idle?: boolean;
  now?: number;
  session?: ReturnType<typeof memory>;
  local?: ReturnType<typeof memory>;
  registration?: RegistrationLike | null;
}) {
  const reloads: Array<string | null> = [];
  const asked: boolean[] = [];
  const state = { idle: opts.idle ?? true, now: opts.now ?? 1_000_000, host: opts.host ?? null };
  const session = opts.session ?? memory();
  const local = opts.local ?? memory();
  const env: UpdateEnv = {
    ownBuild: () => (opts.own === undefined ? A : opts.own),
    hostBuild: async (bust) => {
      asked.push(bust);
      return state.host;
    },
    registration: async () => opts.registration ?? null,
    isIdle: () => state.idle,
    reload: (bust) => void reloads.push(bust),
    now: () => state.now,
    session,
    local
  };
  return { env, reloads, asked, state, session, local };
}

describe('decide: the whole policy', () => {
  const base = { own: A, host: B, idle: true, attempt: null, now: 0 };

  it('the same build, or nothing known, is nothing to do', () => {
    expect(decide({ ...base, host: A })).toBe('none');
    expect(decide({ ...base, host: null })).toBe('none');
    expect(decide({ ...base, own: null })).toBe('none');
  });

  it('a newer build reloads when the page is idle and waits when it is not', () => {
    expect(decide(base)).toBe('reload');
    expect(decide({ ...base, idle: false })).toBe('wait');
  });

  it('a reload that landed on the old build again is not repeated within the cooldown (no loop)', () => {
    const attempt = { from: A, to: B, at: 0 };
    expect(decide({ ...base, attempt, now: 1000 })).toBe('pending');
    expect(decide({ ...base, attempt, now: COOLDOWN_MS - 1 })).toBe('pending');
    expect(decide({ ...base, attempt, now: COOLDOWN_MS })).toBe('reload');
    // A Refresh is the user asking: it is never held back.
    expect(decide({ ...base, attempt, now: 1000, manual: true })).toBe('reload');
    // A different move (the host has moved on again) is a new attempt.
    expect(decide({ ...base, attempt, host: '/assets/mobile-C.js', now: 1000 })).toBe('reload');
  });
});

describe('what a build is', () => {
  it('is the module entry script the shell loads, resolved as the page resolves its own', () => {
    expect(entryOf('<script type="module" crossorigin src="./assets/mobile-AAAA1111.js"></script>')).toBe(A);
    expect(entryOf("<script crossorigin src='assets/mobile-c.js' type='module'></script>")).toBe('/assets/mobile-c.js');
    expect(entryOf('<script src="/x.js"></script><script type=module src=/assets/m.js?v=1></script>')).toBe('/assets/m.js');
    expect(entryOf('<html>Sign in</html>')).toBeNull();
    expect(entryOf('<script type="module">inline()</script>')).toBeNull();
  });

  it('is shown by its content hash', () => {
    expect(shortBuild(A)).toBe('AAAA1111');
    expect(shortBuild('/assets/mobile-Xy_9-abcdefgh.js')).toBe('Xy_9-abc');
    expect(shortBuild('/src/mobile/main.ts')).toBe('main');
    expect(shortBuild(null)).toBe('unknown');
  });

  it('is read from the host safely', () => {
    expect(parseHostBuild({ build: B, builtAt: '2026-12-11T10:00:00Z' })).toEqual({ build: B, builtAt: '2026-12-11T10:00:00Z' });
    expect(parseHostBuild({ build: B, builtAt: 'nonsense' })).toEqual({ build: B, builtAt: null });
    for (const bad of [null, {}, { build: null }, { build: 'https://evil/x.js' }, { build: 42 }, 'x']) expect(parseHostBuild(bad)).toBeNull();
  });
});

describe('the updater', () => {
  it('does nothing when the host serves the build that is running, and remembers its time', async () => {
    const p = page({ host: { build: A, builtAt: '2026-12-11T10:00:00Z' } });
    const u = createUpdater(p.env);
    expect(await u.check()).toBe('current');
    expect(p.reloads).toEqual([]);
    expect(u.state.ownBuiltAt).toBe('2026-12-11T10:00:00Z');
    // The next launch knows its build's time before the host says it.
    expect(createUpdater(page({ local: p.local }).env).state.ownBuiltAt).toBe('2026-12-11T10:00:00Z');
  });

  it('moves onto a newer build at once when idle, keeps where the page was, and the new page says "Updated"', async () => {
    const p = page({ host: { build: B, builtAt: null } });
    const beforeReload = vi.fn();
    const u = createUpdater(p.env, { beforeReload });
    await u.check();
    expect(p.reloads).toEqual([null]);
    expect(beforeReload).toHaveBeenCalledOnce();
    expect(JSON.parse(p.session.getItem(ATTEMPT_KEY)!)).toMatchObject({ from: A, to: B });

    // The page after the reload is B.
    const next = createUpdater(page({ own: B, session: p.session }).env);
    expect(next.state.status).toBe('updated');
    expect(p.session.getItem(ATTEMPT_KEY)).toBeNull();
    next.clearUpdated();
    expect(next.state.status).toBe('current');
  });

  it('waits while the user is busy, and moves as soon as the page settles', async () => {
    const p = page({ host: { build: B, builtAt: null }, idle: false });
    const u = createUpdater(p.env);
    const seen: string[] = [];
    u.subscribe((s) => seen.push(s.status));
    expect(await u.check()).toBe('ready');
    expect(p.reloads).toEqual([]);
    expect(u.settle()).toBe('ready'); // still typing
    expect(p.reloads).toEqual([]);
    p.state.idle = true;
    u.settle();
    expect(p.reloads).toEqual([null]);
    expect(seen).toContain('ready');
  });

  it('does not loop when the reload lands on the old build: "Update pending", and Refresh reloads past every cache', async () => {
    const host = { build: B, builtAt: null };
    const first = page({ host });
    await createUpdater(first.env).check();
    expect(first.reloads).toEqual([null]);

    // A stale cache served A again.
    const again = page({ own: A, host, session: first.session, now: 1_000_000 + 5000 });
    const u = createUpdater(again.env);
    expect(u.state.status).toBe('current');
    expect(await u.check()).toBe('pending');
    expect(u.consider(host)).toBe('pending'); // the hello, too
    expect(again.reloads).toEqual([]);

    // Refresh: asks past caches and reloads to a URL no cache has seen.
    await u.check({ manual: true });
    expect(again.asked.at(-1)).toBe(true);
    expect(again.reloads).toHaveLength(1);
    expect(again.reloads[0]).toMatch(/^BBBB2222-/);

    // After the cooldown it tries once more by itself.
    const later = page({ own: A, host, session: again.session, now: 1_000_000 + 5000 + COOLDOWN_MS + 1 });
    await createUpdater(later.env).check();
    expect(later.reloads).toEqual([null]);
  });

  it('has the service worker look for a newer worker, and lets a waiting one take over', async () => {
    const postMessage = vi.fn();
    const update = vi.fn(async () => {});
    const p = page({ host: { build: A, builtAt: null }, registration: { waiting: { postMessage }, update } });
    await createUpdater(p.env).check();
    expect(update).toHaveBeenCalledOnce();
    expect(postMessage).toHaveBeenCalledWith({ type: SKIP_WAITING_MESSAGE });
  });

  it('a host that names nothing, or fails, proves nothing', async () => {
    const p = page({ host: null });
    p.env.registration = async () => {
      throw new Error('no sw');
    };
    expect(await createUpdater(p.env).check()).toBe('current');
    p.env.hostBuild = async () => {
      throw new Error('offline');
    };
    expect(await createUpdater(p.env).check()).toBe('current');
    expect(p.reloads).toEqual([]);
  });
});

describe('when it asks', () => {
  function triggers(visible = true) {
    const h: Record<string, (...a: never[]) => void> = {};
    const ticks: Array<() => void> = [];
    const settles: Array<() => void> = [];
    const t: UpdateTriggers & { now_: number; visible_: boolean } = {
      now_: 0,
      visible_: visible,
      onLink: (f) => ((h.link = f as never), () => {}),
      onHello: (f) => ((h.hello = f as never), () => {}),
      onVisibility: (f) => ((h.visibility = f as never), () => {}),
      onActivity: (f) => ((h.activity = f as never), () => {}),
      every: (ms, fn) => {
        if (ms === CHECK_INTERVAL_MS) ticks.push(fn);
        else settles.push(fn);
        return () => {};
      },
      visible: () => t.visible_,
      now: () => t.now_
    };
    return { t, h: h as Record<string, (...a: unknown[]) => void>, tick: () => ticks.forEach((f) => f()), poll: () => settles.forEach((f) => f()) };
  }

  it('a reconnect (every deploy restarts the web host) asks the host, and moves onto the new build', async () => {
    const p = page({ host: { build: A, builtAt: null } });
    const u = createUpdater(p.env);
    const { t, h } = triggers();
    wireUpdater(u, t);
    h.link('connected', false);
    await vi.waitFor(() => expect(p.asked).toHaveLength(1));
    expect(p.reloads).toEqual([]);

    p.state.host = { build: B, builtAt: null };
    h.link('disconnected', false);
    expect(p.asked).toHaveLength(1);
    h.link('connected', true);
    await vi.waitFor(() => expect(p.reloads).toEqual([null]));
  });

  it('the host’s hello is enough on its own', () => {
    const p = page({});
    const u = createUpdater(p.env);
    const { t, h } = triggers();
    wireUpdater(u, t);
    h.hello({ build: A, builtAt: null });
    expect(p.reloads).toEqual([]);
    h.hello({ build: B, builtAt: null });
    expect(p.reloads).toEqual([null]);
  });

  it('asks on return to the screen (not more than once per few seconds) and on the interval only while on screen', async () => {
    const p = page({ host: { build: A, builtAt: null } });
    const u = createUpdater(p.env);
    const { t, h, tick } = triggers();
    wireUpdater(u, t);
    h.visibility(true);
    await vi.waitFor(() => expect(p.asked).toHaveLength(1));
    t.now_ += 1000;
    h.visibility(true);
    t.now_ += VISIBLE_RECHECK_MS;
    h.visibility(true);
    await vi.waitFor(() => expect(p.asked).toHaveLength(2));
    tick();
    await vi.waitFor(() => expect(p.asked).toHaveLength(3));
    t.visible_ = false;
    tick();
    await new Promise((r) => setTimeout(r, 0));
    expect(p.asked).toHaveLength(3);
  });

  it('a waiting update applies when the user stops typing, or when the page is hidden', () => {
    const p = page({ idle: false });
    const u = createUpdater(p.env);
    const { t, h } = triggers();
    wireUpdater(u, t);
    h.hello({ build: B, builtAt: null });
    expect(u.state.status).toBe('ready');
    h.activity();
    expect(p.reloads).toEqual([]);
    p.state.idle = true;
    h.visibility(false);
    expect(p.reloads).toEqual([null]);
  });

  it('a waiting update also applies when a field is emptied without an event (the poll)', () => {
    const p = page({ idle: false });
    const u = createUpdater(p.env);
    const { t, h, poll } = triggers();
    wireUpdater(u, t);
    poll();
    expect(p.reloads).toEqual([]); // nothing waiting: the poll does nothing
    h.hello({ build: B, builtAt: null });
    poll();
    expect(p.reloads).toEqual([]);
    p.state.idle = true;
    poll();
    expect(p.reloads).toEqual([null]);
  });
});

describe('the page is idle', () => {
  afterEach(() => {
    document.body.innerHTML = '';
  });

  it('with empty fields and none focused', () => {
    document.body.innerHTML = '<textarea></textarea><input type="text"><input type="checkbox" checked><input type="file">';
    expect(pageIsIdle(document, 0, true)).toBe(true);
  });

  it('never with typed text anywhere — a draft always wins, hidden or not', () => {
    document.body.innerHTML = '<textarea></textarea>';
    document.querySelector('textarea')!.value = 'half a thought';
    expect(pageIsIdle(document, 0, true)).toBe(false);
    expect(pageIsIdle(document, 0, false)).toBe(false);
    document.body.innerHTML = '<input type="search">';
    document.querySelector('input')!.value = ' ';
    expect(pageIsIdle(document, 0, false)).toBe(false);
  });

  it('never with a secure field open, or work held', () => {
    document.body.innerHTML = '<input type="password">';
    expect(pageIsIdle(document, 0, false)).toBe(false);
    document.body.innerHTML = '';
    const release = holdUpdates();
    expect(pageIsIdle(document, updateHolds(), false)).toBe(false);
    release();
    release(); // twice is once
    expect(updateHolds()).toBe(0);
    expect(pageIsIdle(document, updateHolds(), false)).toBe(true);
  });

  it('not while a field is focused on screen (the keyboard is up), but that does not hold a hidden page', () => {
    document.body.innerHTML = '<textarea></textarea>';
    document.querySelector('textarea')!.focus();
    expect(pageIsIdle(document, 0, true)).toBe(false);
    expect(pageIsIdle(document, 0, false)).toBe(true);
  });
});

describe('where the page was', () => {
  it('is kept across the reload, once', () => {
    const s = memory();
    saveResume(s, { view: 'terminals', opened: 'p-1', scrollTop: 340 });
    expect(takeResume(s)).toEqual({ view: 'terminals', opened: 'p-1', scrollTop: 340, plan: null });
    expect(takeResume(s)).toBeNull();
    saveResume(s, { view: 'inbox', opened: null, scrollTop: 0, plan: { page: 'project', projectKey: 'repo:demo' } });
    expect(takeResume(s)?.plan).toEqual({ page: 'project', projectKey: 'repo:demo' });
    s.setItem('beagle.mobile.resume', '{"view":"inbox","plan":{"page":"gone"}}');
    expect(takeResume(s)?.plan).toBeNull();
    s.setItem('beagle.mobile.resume', '{"view":"desktop"}');
    expect(takeResume(s)).toBeNull();
  });
});

describe('the skip-waiting message', () => {
  it('is the name the worker listens for (the page keeps its own copy so it shares no chunk with the worker)', () => {
    expect(SKIP_WAITING_MESSAGE).toBe(WORKER_SKIP_WAITING_MESSAGE);
  });
});
