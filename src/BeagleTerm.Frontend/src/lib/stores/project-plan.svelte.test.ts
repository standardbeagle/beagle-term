// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

// What the store derives must be worked out again when an answer comes: force Svelte's client build (see rail-graph.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { flushSync } from 'svelte';
import { LOCAL, MIN, NOW, ORCHARD, SECOND, UNDO, answerPlan, scenes, type PlanScene } from '$lib/components/plan/plan-fixtures';

type Outcome = { ok: true; value: unknown } | { ok: false; error: Error & { code: string } };
let scene: PlanScene;
let asked: Array<{ type: string; payload: Record<string, unknown> }> = [];
/** What the backend does instead of answering from the scene. */
let instead: ((type: string, payload: Record<string, unknown>) => Promise<Outcome> | undefined) | null = null;
vi.mock('./rpc', () => ({
  tryRequest: (type: string, payload: Record<string, unknown>) => {
    asked.push({ type, payload });
    return instead?.(type, payload) ?? Promise.resolve({ ok: true, value: answerPlan(scene, type, payload) });
  }
}));

const { heard } = vi.hoisted(() => ({ heard: new Map<string, Set<(payload: unknown) => void>>() }));
vi.mock('./messages', () => ({
  send: () => {},
  on: (type: string, handler: (payload: unknown) => void) => {
    heard.set(type, (heard.get(type) ?? new Set()).add(handler));
    return () => heard.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));
const emit = (type: string) => { for (const h of [...(heard.get(type) ?? [])]) h({}); };

const { PLAN_POLL_MS, projectPlanStore: store } = await import('./project-plan.svelte');
const { PLAN_CHANGED_MS, PLAN_READING_MS } = await import('./plan-source.svelte');
const { planView } = await import('./plan-view.svelte');
const { pageVisibility } = await import('./page-visibility.svelte');
const { pageUse, UNUSED_AFTER_MS, UNUSED_POLL_MS } = await import('./page-use');

const settle = () => vi.advanceTimersByTimeAsync(0);
const times = (type: string) => asked.filter((a) => a.type === type).length;
const refused = (message: string, code = 'backend', why?: string): Promise<Outcome> => Promise.resolve({ ok: false, error: Object.assign(new Error(message), { code, payload: { code: why } }) });

beforeEach(() => {
  vi.useFakeTimers({ now: NOW });
  scene = scenes.normal();
  asked = [];
  instead = null;
});
afterEach(() => {
  store.reset();
  planView.close();
  pageVisibility.setMinimized(false);
  vi.useRealTimers();
});

describe('asking', () => {
  it('asks while somebody looks, once for several, and stops with the last', async () => {
    const stops = [store.start('overview'), store.start('overview')];
    await settle();
    expect(times('plan:overview')).toBe(1);
    expect(store.overview!.projects).toHaveLength(3);
    await vi.advanceTimersByTimeAsync(PLAN_POLL_MS.overview);
    expect(times('plan:overview')).toBe(2);
    stops.forEach((s) => s());
    stops[0]();
    await vi.advanceTimersByTimeAsync(10 * PLAN_POLL_MS.overview);
    expect(times('plan:overview')).toBe(2);
  });

  it('reads the backlog soon after it changed, a burst of changes once, and nothing once nobody looks', async () => {
    const stop = store.start('backlog', 'overview');
    await settle();
    expect(times('plan:backlog')).toBe(1);
    for (const type of ['backlog:changed', 'backlog:changed', 'backlog:state', 'backlog:removed']) emit(type);
    await vi.advanceTimersByTimeAsync(PLAN_CHANGED_MS);
    expect(times('plan:backlog')).toBe(2);
    expect(times('plan:overview')).toBe(1);
    // One that never rests is read all the same.
    for (let i = 0; i < 4; i++) { emit('backlog:changed'); await vi.advanceTimersByTimeAsync(PLAN_CHANGED_MS / 2); }
    expect(times('plan:backlog')).toBe(4);
    emit('backlog:state');
    stop();
    emit('backlog:state');
    await vi.advanceTimersByTimeAsync(PLAN_POLL_MS.backlog);
    expect(times('plan:backlog')).toBe(4);
  });

  it('reads the pieces soon after a goal changed, which each of them names', async () => {
    const stop = store.startWork(ORCHARD);
    await settle();
    const [overviews, works] = [times('plan:overview'), times('plan:work')];
    emit('goal:changed');
    await vi.advanceTimersByTimeAsync(PLAN_CHANGED_MS);
    expect(times('plan:overview')).toBe(overviews + 1);
    expect(times('plan:work')).toBeGreaterThan(works);
    stop();
  });

  it('asks nothing of a window nobody can see, and at once when it is seen again', async () => {
    pageVisibility.setMinimized(true);
    store.start();
    await vi.advanceTimersByTimeAsync(5 * MIN);
    expect(asked).toEqual([]);
    pageVisibility.setMinimized(false);
    await settle();
    expect(asked.map((a) => a.type).sort()).toEqual(['plan:accounts', 'plan:backlog', 'plan:machines', 'plan:overview']);
  });

  it('asks less often while nobody touches the window, and at once when somebody does', async () => {
    const stopUse = pageUse.start();
    try {
      store.start('overview');
      await vi.advanceTimersByTimeAsync(UNUSED_AFTER_MS);
      const inUse = times('plan:overview');
      await vi.advanceTimersByTimeAsync(3 * UNUSED_POLL_MS);
      expect(times('plan:overview')).toBe(inUse + 3);
      window.dispatchEvent(new Event('pointerdown'));
      await settle();
      expect(times('plan:overview')).toBe(inUse + 4);
    } finally { stopUse(); }
  });

  it('asks again soon while a host is still reading', async () => {
    scene = scenes.firstRead();
    store.start('overview');
    await settle();
    scene = scenes.normal();
    await vi.advanceTimersByTimeAsync(PLAN_READING_MS);
    expect(times('plan:overview')).toBe(2);
    await vi.advanceTimersByTimeAsync(PLAN_READING_MS);
    expect(times('plan:overview')).toBe(2);
  });

  it('slows down to the poll where the reading does not get on, until the user asks', async () => {
    scene = scenes.firstRead();
    store.start('overview');
    await vi.advanceTimersByTimeAsync(2 * MIN);
    const soFar = times('plan:overview');
    expect(soFar).toBeLessThan(12);
    await vi.advanceTimersByTimeAsync(MIN);
    expect(times('plan:overview')).toBe(soFar + MIN / PLAN_POLL_MS.overview);
    await store.refresh();
    const asked = times('plan:overview');
    await vi.advanceTimersByTimeAsync(PLAN_READING_MS);
    expect(times('plan:overview')).toBe(asked + 1);
  });

  it('does not hurry a host whose GitHub reads are held back', async () => {
    scene = scenes.heldBack();
    store.start('overview');
    await settle();
    expect(store.overview!.reading).toBe(2);
    await vi.advanceTimersByTimeAsync(PLAN_POLL_MS.overview - 1);
    expect(times('plan:overview')).toBe(1);
  });

  it('keeps the last answer when it could not ask, and a silent host\'s own', async () => {
    store.start('overview');
    await settle();
    instead = () => refused('The link dropped', 'disconnected');
    await store.refresh();
    expect(store.error('overview')).toBe('The link dropped');
    expect(store.overview!.projects).toHaveLength(3);
    instead = null;
    scene = scenes.hostAway();
    await store.refresh();
    expect(store.error('overview')).toBeNull();
    expect(store.overview!.projects[0].parts.map((p) => p.hostKey)).toEqual([LOCAL, SECOND]);
    expect(store.silent('overview')).toMatchObject([{ hostKey: SECOND }]);
    expect(store.sources(NOW + 5 * MIN).at(-1)!.text).toBe('The host did not answer in time, shown as it was 5 min ago');
  });

  it('keeps what a host said that is not connected any more, and says so', async () => {
    store.start('overview');
    await settle();
    scene.overview[1] = { ...scene.overview[1], result: null, error: 'The host is not connected', away: true };
    await store.refresh();
    expect(store.overview!.projects[0].parts.map((p) => p.hostKey)).toEqual([LOCAL, SECOND]);
    expect(store.silent('overview')).toMatchObject([{ hostKey: SECOND, away: true }]);
    // A computer that is off is no fault.
    expect(store.sources(NOW).at(-1)).toMatchObject({ state: 'old', text: expect.stringContaining('not connected') });
  });

  it('reads the sources anew after an ask that was out when the user asked for it', async () => {
    let answer!: (o: Outcome) => void;
    instead = (type) => (type === 'plan:overview' && times(type) === 1 ? new Promise((r) => { answer = r; }) : undefined);
    store.start('overview');
    const again = store.refresh();
    expect(times('plan:overview')).toBe(1);
    answer({ ok: true, value: answerPlan(scene, 'plan:overview', {}) });
    await again;
    expect(asked.filter((a) => a.type === 'plan:overview').map((a) => a.payload)).toEqual([{}, { refresh: true }]);
    // Once: the next ordinary ask is ordinary again.
    await vi.advanceTimersByTimeAsync(PLAN_POLL_MS.overview);
    expect(asked.filter((a) => a.type === 'plan:overview').at(-1)!.payload).toEqual({});
  });

  it('does not read a project anew that nobody looks at', async () => {
    const stop = store.startWork(ORCHARD);
    await settle();
    stop();
    const before = times('plan:work');
    await store.refresh();
    expect(times('plan:work')).toBe(before);
  });

  it('reads one project from each of its hosts, by the key each knows it by', async () => {
    const stop = store.startWork(ORCHARD);
    await settle();
    expect(asked.filter((a) => a.type === 'plan:work').map((a) => a.payload)).toEqual([{ hostKey: LOCAL, project: ORCHARD }, { hostKey: SECOND, project: ORCHARD }]);
    expect(store.workLoaded(ORCHARD)).toBe(true);
    expect(store.work(ORCHARD)[0].result!.github.pullRequests).toHaveLength(2);
    stop();
    const n = asked.length;
    await vi.advanceTimersByTimeAsync(5 * MIN);
    expect(asked).toHaveLength(n);
  });
});

describe('a page that starts its reads in an effect', () => {
  it('starts them once, whatever they bring', async () => {
    let runs = 0;
    const stop = $effect.root(() => {
      $effect(() => { runs++; return store.start('overview', 'backlog'); });
      $effect(() => { runs++; return store.startWork(ORCHARD); });
    });
    flushSync();
    await settle();
    store.previewMove(LOCAL, { id: 'b-digest', beforeId: 'b-load' });
    await vi.advanceTimersByTimeAsync(PLAN_POLL_MS.backlog);
    expect(runs).toBe(2);
    stop();
  });
});

describe('moving an item', () => {
  const titles = () => store.lines[0].plan.items.map((i) => i.id);
  async function look() {
    store.start('backlog');
    await settle();
    store.previewMove(LOCAL, { id: 'b-digest', beforeId: 'b-load' });
    await settle();
  }

  it('shows it, makes it with the order it was shown on, and undoes it', async () => {
    await look();
    expect(titles()).toEqual(['b-passkeys', 'b-digest', 'b-load', 'b-guide']);
    expect(times('plan:move')).toBe(0);
    store.applyMove();
    await settle();
    expect(asked.find((a) => a.type === 'plan:move')!.payload).toEqual({ hostKey: LOCAL, id: 'b-digest', beforeId: 'b-load', order: 'order-1' });
    expect(store.move.undo).toMatchObject({ title: 'Weekly digest e-mail', undo: UNDO });
    store.undoMove();
    await settle();
    expect(asked.filter((a) => a.type === 'plan:move')[1].payload).toEqual({ hostKey: LOCAL, ...UNDO });
    expect(store.move.undo).toBeNull();
  });

  it('puts the line back when the preview is let go', async () => {
    await look();
    store.cancelMove();
    expect(titles()).toEqual(['b-passkeys', 'b-load', 'b-digest', 'b-guide']);
  });

  it('says that the host is not connected where nobody could show the move', async () => {
    await look();
    store.cancelMove();
    instead = (type, payload) => (type === 'plan:backlog' && payload.move ? Promise.resolve({ ok: true, value: { hosts: [] } }) : undefined);
    store.previewMove(LOCAL, { id: 'b-digest', beforeId: 'b-load' });
    await settle();
    expect(store.move.told).toBe('The host is not connected');
  });

  it('says why it was refused and reads the line again', async () => {
    await look();
    instead = (type) => (type === 'plan:move' ? refused('The queue has changed since; look at it again before you move this item') : undefined);
    const before = times('plan:backlog');
    store.applyMove();
    await settle();
    expect(store.move).toMatchObject({ phase: 'idle', told: 'The queue has changed since; look at it again before you move this item' });
    expect(times('plan:backlog')).toBe(before + 1);
  });

  it('does not claim to know what became of a move nobody answered', async () => {
    await look();
    instead = (type) => (type === 'plan:move' ? refused('plan:move: no answer', 'timeout') : undefined);
    store.applyMove();
    await settle();
    expect(store.move.told).toContain('not known whether this was done');
  });

  it('keeps the undo when it reached nobody, and not when the daemon refused it', async () => {
    await look();
    store.applyMove();
    await settle();
    for (const [code, why] of [['backend', 'not-connected'], ['backend', 'not-saved'], ['disconnected', 'link-down']]) {
      instead = (type) => (type === 'plan:move' ? refused('Not now', code, why) : undefined);
      store.undoMove();
      await settle();
      expect(store.move.told, why).not.toContain('not known');
      expect(store.move.undo, why).not.toBeNull();
    }
    instead = (type) => (type === 'plan:move' ? refused('It was moved again since', 'backend', 'changed') : undefined);
    store.undoMove();
    await settle();
    expect(store.move).toMatchObject({ told: 'It was moved again since', undo: null });
  });

  // Model plan-move, `the-move-stays`.
  it('drops an answer that was asked for before the move was made', async () => {
    await look();
    let answer: (o: Outcome) => void = () => {};
    const old = answerPlan(scene, 'plan:backlog');
    instead = (type) => (type === 'plan:backlog' ? new Promise((r) => { answer = r; }) : undefined);
    await vi.advanceTimersByTimeAsync(PLAN_POLL_MS.backlog);
    store.applyMove();
    await settle();
    expect(store.move.phase).toBe('settling');
    const outBefore = times('plan:backlog');
    instead = () => new Promise(() => {});
    answer({ ok: true, value: old });
    await settle();
    expect(titles()).toEqual(['b-passkeys', 'b-digest', 'b-load', 'b-guide']);
    expect(times('plan:backlog')).toBe(outBefore + 1);
  });

  // Model plan-move, `made-as-shown`.
  it('looks again when the line it was shown on has changed', async () => {
    await look();
    scene.backlog[0].result!.order = 'order-2';
    await vi.advanceTimersByTimeAsync(PLAN_POLL_MS.backlog);
    expect(store.move).toMatchObject({ phase: 'previewed', preview: { order: 'order-2' } });
    store.applyMove();
    await settle();
    expect(asked.find((a) => a.type === 'plan:move')!.payload.order).toBe('order-2');
  });
});

describe('the page that is open', () => {
  it('goes back over pages, not over details, and closes in one step', () => {
    planView.open('overview');
    planView.pick('branch:a');
    planView.open('project', { projectKey: ORCHARD });
    planView.pick('branch:b');
    planView.pick(null);
    planView.back();
    expect([planView.page, planView.pieceId, planView.canGoBack]).toEqual(['overview', 'branch:a', false]);
    planView.open('days');
    planView.close();
    expect([planView.isOpen, planView.canGoBack]).toEqual([false, false]);
  });
});
