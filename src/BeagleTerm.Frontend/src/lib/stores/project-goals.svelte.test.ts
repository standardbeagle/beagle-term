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

import { LOCAL, NOW, ORCHARD, PASSKEYS, PASSKEYS_GOAL, SECOND, SIGN_IN, SUGGESTS, asSent, goalAnswers, host, project } from '$lib/components/plan/plan-fixtures';
import { mergeOverviews, type PlanPiece, type PlanProject } from '$lib/utils/project-plan';
import { resolveFormats, useFormats } from '$lib/utils/formats.svelte';
import type { Goal, GoalLink, GoalsResult } from '$lib/types/project-goals';
import type { PlanHost, WorkPiece } from '$lib/types/project-plan';

type Outcome = { ok: true; value: unknown } | { ok: false; error: Error & { code: string; payload?: unknown } };
let asked: Array<{ type: string; payload: Record<string, unknown> }> = [];
let hosts: PlanHost<GoalsResult>[] = [];
let behind: unknown[] = [];
/** What the backend answers to a change. */
let reply: (type: string, payload: Record<string, unknown>) => Outcome | Promise<Outcome>;
/** Holds the next lists back until they are let through. */
let hold: Promise<void> | null = null;
const listed = () => asSent({ hosts, behind });
vi.mock('./rpc', () => ({
  tryRequest: async (type: string, payload: Record<string, unknown>) => {
    asked.push({ type, payload });
    if (type !== 'goal:list') return reply(type, payload);
    const value = listed();
    await hold;
    return { ok: true, value };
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

const { projectGoalsStore: store, pieceKey, NEW_GOAL } = await import('./project-goals.svelte');
const { PLAN_CHANGED_MS } = await import('./plan-source.svelte');
const { planAccess } = await import('./plan-access.svelte');

const settle = () => vi.advanceTimersByTimeAsync(0);
/** The first host has these from now on; one that was deleted it still lists, as a host does that has not got it yet. */
function have(goals: Goal[]) {
  const [h, ...more] = hosts;
  const list = [...h.result!.goals];
  for (const goal of goals.filter((g) => !g.deleted)) {
    const at = list.findIndex((g) => g.goal.id === goal.id);
    if (at < 0) list.push({ goal, pieces: [], piecesTotal: 0, dueBy: null, overdue: false });
    else list[at] = { ...list[at], goal };
  }
  hosts = [{ ...h, result: { ...h.result!, goals: list } }, ...more];
}
const wrote = (goals: Goal[], links: GoalLink[] = [], hostKey = LOCAL): Outcome => { have(goals); return { ok: true, value: { hostKey, goals, links, behind } }; };
const refused = (message: string, payload: Record<string, unknown>): Outcome => ({ ok: false, error: Object.assign(new Error(message), { code: 'backend', payload }) });
const last = () => asked.filter((a) => a.type !== 'goal:list').at(-1)!;
const onScreen = (piece: Partial<WorkPiece> = {}): { p: PlanProject; x: PlanPiece } => {
  const o = { at: NOW, daemonInstanceId: 'd', reading: 0, projectsTotal: 1, goalsText: null, projects: [project(ORCHARD, 'orchard-api', [{ ...PASSKEYS, ...piece }])],
    attention: { at: NOW, daemonInstanceId: 'd', needsYouTotal: 0, forAgentsTotal: 0, forAgentsAtLeast: false, terminalsNotPlaced: 0, projectsNotRead: 0, needsYou: [], forAgents: [] } };
  const read = mergeOverviews([host(o)])!.projects[0];
  const p = { ...read, pieces: read.pieces.map((x) => store.withGoal(read, x)) };
  return { p, x: p.pieces[0] };
};
const mine = () => store.goal(SIGN_IN.id)!;

beforeEach(async () => {
  vi.useFakeTimers({ now: NOW });
  useFormats({ locale: 'en-US', timeZone: 'UTC', hourCycle: 'h23', firstDay: 7 });
  asked = []; behind = []; hold = null;
  hosts = [host(goalAnswers.normal)];
  reply = () => { throw new Error('Nothing was to be changed'); };
  store.start();
  await settle();
});
afterEach(() => { store.reset(); planAccess.reset(); useFormats(resolveFormats()); vi.useRealTimers(); });

describe('reading', () => {
  it('has the goals of the hosts, and reads them again when a daemon says that they changed', async () => {
    expect(store.goals.map((g) => g.goal.id)).toEqual(['g-1', 'g-2']);
    expect(store.open.map((g) => g.goal.id)).toEqual(['g-1']);
    const before = asked.length;
    for (const h of heard.get('goal:changed')!) h({});
    await vi.advanceTimersByTimeAsync(PLAN_CHANGED_MS);
    expect(asked.length).toBe(before + 1);
  });

  it('says of which host the goals cannot be read, and never that there are none', async () => {
    hosts = [host(goalAnswers.unavailable), host(null as GoalsResult | null, { hostKey: SECOND, label: 'cellar', error: 'The connection was lost' })];
    store.reset(); store.start(); await settle();
    expect(store.readable).toBe(false);
    expect(store.unread.map((h) => h.text)).toEqual(['The goals on this host could not be read.', 'The connection was lost.']);
  });

  it('says who has not got the last change', async () => {
    behind = [{ hostKey: SECOND, label: 'cellar', connected: false }];
    await store.refresh();
    expect(store.behind).toEqual(['cellar gets it when it is connected again']);
  });
});

describe('changing a goal', () => {
  it('always says its day, which a rename must not take away', async () => {
    reply = () => wrote([{ ...SIGN_IN, title: 'Passkeys', revision: 4 }]);
    expect(await store.rename(mine(), 'Passkeys')).toBe(true);
    expect(last()).toEqual({ type: 'goal:edit', payload: { hostKey: LOCAL, id: 'g-1', revision: 3, dueOn: '2026-03-20', title: 'Passkeys' } });
    expect(mine().goal.title).toBe('Passkeys');
    reply = () => wrote([{ ...SIGN_IN, title: 'Passkeys', revision: 5, dueOn: undefined }]);
    await store.setDay(mine(), null);
    expect(last().payload).toEqual({ hostKey: LOCAL, id: 'g-1', revision: 4, dueOn: null });
  });

  it('is not undone on screen by an answer that was asked before it', async () => {
    let through!: () => void;
    hold = new Promise((r) => { through = r; });
    const older = store.refresh();
    await settle();
    reply = () => wrote([{ ...SIGN_IN, title: 'Passkeys', revision: 4 }]);
    await store.rename(mine(), 'Passkeys');
    hold = null;
    through();
    await settle();
    expect(mine().goal.title).toBe('Passkeys');
    await older;
    expect(mine().goal.title).toBe('Passkeys');
  });

  it('gives way to a later answer that has the goal no more', async () => {
    reply = () => wrote([{ ...SIGN_IN, id: 'g-9', title: 'New', revision: 1 }]);
    const id = await store.create('New', null);
    expect(last().payload).toEqual({ hostKey: LOCAL, title: 'New', dueOn: null });
    expect(id).toBe('g-9');
    // Another window deletes it: the host lists it no longer.
    hosts = [host(goalAnswers.normal)];
    await store.refresh();
    expect(store.goal('g-9')).toBeNull();
  });

  it('has a new goal at every moment while the answer that brings it is taken', async () => {
    const made = { ...SIGN_IN, id: 'g-9', title: 'New', revision: 1 };
    const seen: boolean[] = [];
    const stop = $effect.root(() => { $effect(() => { seen.push(store.goal('g-9') !== null); }); });
    reply = () => { have([made]); return wrote([made]); };
    await store.create('New', null);
    await store.refresh();
    await settle();
    stop();
    const first = seen.indexOf(true);
    expect(first).toBeGreaterThanOrEqual(0);
    expect(seen.slice(first)).not.toContain(false);
  });

  it('shows a piece under no goal once another host tells that the goal is gone', async () => {
    hosts = [host(goalAnswers.normal), host({ ...goalAnswers.none, goals: [{ goal: { ...SIGN_IN, revision: 9, deleted: true }, pieces: [], piecesTotal: 0, dueBy: null, overdue: false }] }, { hostKey: SECOND, label: 'cellar' })];
    await store.refresh();
    expect(store.goal(SIGN_IN.id)).toBeNull();
    expect(onScreen().x.goal).toBeNull();
  });

  it('shows what it is now when it was changed meanwhile, and makes nothing', async () => {
    const now = { ...SIGN_IN, revision: 7, title: 'Sign-in for all', dueOn: '2026-04-02' };
    have([now]);
    reply = () => refused('The goal was changed meanwhile', { code: 'changed', goal: now });
    expect(await store.rename(mine(), 'Mine')).toBe(false);
    expect(store.faultAt('g-1')).toBe('It was changed meanwhile, so nothing was done. It is “Sign-in for all” now, its day is Apr 2. Look at it, and choose again.');
    expect(mine().goal).toMatchObject({ title: 'Sign-in for all', revision: 7 });
    await store.refresh();
    expect(store.faultAt('g-1')).not.toBeNull();
    reply = () => wrote([{ ...SIGN_IN, revision: 8 }]);
    await store.rename(mine(), 'Mine');
    expect(last().payload.revision).toBe(7);
    expect(store.faultAt('g-1')).toBeNull();
  });

  it('says that it is not known when no answer came', async () => {
    reply = () => refused('The computer did not say whether this was changed', { code: 'no-word' });
    await store.setDone(mine(), true);
    expect(store.faultAt('g-1')).toMatch(/it is not known whether this was done/);
  });

  it('is deleted, stays away while a host still lists it, and comes back with Undo', async () => {
    const gone = { ...SIGN_IN, revision: 4, deleted: true };
    reply = () => wrote([gone]);
    await store.remove(mine());
    await store.refresh();
    expect(store.goal('g-1')).toBeNull();
    expect(onScreen().x.goal).toBeNull();
    expect(store.undoable!.text).toBe('“Sign-in without passwords” was deleted. The work under it goes on.');
    reply = () => wrote([{ ...SIGN_IN, revision: 5 }]);
    expect(await store.undo()).toBe(true);
    expect(last()).toEqual({ type: 'goal:restore', payload: { hostKey: LOCAL, id: 'g-1', revision: 4 } });
    expect(onScreen().x.goal).toMatchObject({ id: 'g-1' });
    expect(store.undoable).toBeNull();
  });

  it('is made by nobody but the window', async () => {
    planAccess.ofDevice(true);
    expect(await store.rename(mine(), 'Mine')).toBe(false);
    expect(asked.every((a) => a.type === 'goal:list')).toBe(true);
  });
});

describe('putting a piece under a goal', () => {
  const link = (o: Partial<GoalLink>): GoalLink => ({ ...PASSKEYS_GOAL, revision: 2, version: 'v-3', ...o });

  it('sends the choice that is shown, null too, and shows the new one before the pieces are read again', async () => {
    reply = () => wrote([], [link({ version: 'v-1' })]);
    const { p, x } = onScreen({ goal: null, goalChoice: null });
    expect(await store.put(p, x, 'g-1')).toBe(true);
    expect(last()).toEqual({ type: 'goal:link', payload: { hostKey: LOCAL, id: 'g-1', project: ORCHARD, piece: PASSKEYS.id, seen: null } });
    expect(onScreen({ goal: null, goalChoice: null }).x).toMatchObject({ goal: { id: 'g-1', title: SIGN_IN.title }, goalChoice: 'v-1' });
    // From then on the piece's own word counts, whatever it is.
    expect(onScreen({ goal: null, goalChoice: 'v-8' }).x.goal).toBeNull();
  });

  it('takes it off, and Undo puts it back on what taking it off wrote', async () => {
    reply = () => wrote([], [link({ goalId: null })]);
    const { p, x } = onScreen();
    await store.takeOff(p, x);
    expect(last()).toEqual({ type: 'goal:unlink', payload: { hostKey: LOCAL, project: ORCHARD, piece: PASSKEYS.id, seen: 'v-2' } });
    expect(onScreen().x).toMatchObject({ goal: null, goalChoice: 'v-3' });
    reply = () => wrote([], [link({ version: 'v-4', revision: 3 })]);
    await store.undo();
    expect(last()).toEqual({ type: 'goal:link', payload: { hostKey: LOCAL, id: 'g-1', project: ORCHARD, piece: PASSKEYS.id, seen: 'v-3' } });
    // The piece may still show either of the two choices from before.
    for (const goalChoice of ['v-2', 'v-3']) expect(onScreen({ goalChoice }).x).toMatchObject({ goal: { id: 'g-1' }, goalChoice: 'v-4' });
  });

  it('makes nothing when the choice moved meanwhile, and shows the one there is', async () => {
    reply = () => refused('The goal of this work was changed meanwhile', { code: 'changed', link: link({ goalId: null }) });
    const { p, x } = onScreen();
    expect(await store.put(p, x, 'g-2')).toBe(false);
    expect(store.faultAt(pieceKey(p, x))).toBe('Its goal was changed meanwhile, so nothing was done. It is under no goal now. Look at it, and choose again.');
    expect(onScreen().x).toMatchObject({ goal: null, goalChoice: 'v-3' });
  });

  it('makes a goal for it on its own host, and says so when only the goal was made', async () => {
    const made = { ...SIGN_IN, id: 'g-9', title: 'New one', revision: 1 };
    reply = (type) => (type === 'goal:create' ? wrote([made], [], SECOND) : refused('This host could not save it; nothing was changed', { code: 'not-saved' }));
    const { p, x } = onScreen();
    expect(await store.createFor(p, { ...x, goalHost: SECOND }, 'New one', '2026-05-01')).toBe(false);
    expect(asked.filter((a) => a.type !== 'goal:list').map((a) => [a.type, a.payload.hostKey])).toEqual([['goal:create', SECOND], ['goal:link', SECOND]]);
    expect(store.faultAt(pieceKey(p, x))).toBe('“New one” was set, but this piece was not put under it. This host could not save it; nothing was changed.');
    expect(store.goal('g-9')).not.toBeNull();
  });

  it('keeps a failed new goal at the form', async () => {
    reply = () => refused('This host keeps no goals', { code: 'not-saved' });
    expect(await store.create('New', null)).toBeNull();
    expect(store.faultAt(NEW_GOAL)).toBe('This host keeps no goals.');
  });
});

describe('an agent\'s idea', () => {
  const idea = { ...SUGGESTS, piece: PASSKEYS.id };

  it('is taken on the host it was made on, and is gone at once', async () => {
    reply = () => wrote([], [{ ...PASSKEYS_GOAL, version: 'v-1' }]);
    const { p, x } = onScreen({ goal: null, goalChoice: null, suggestions: [idea] });
    await store.take(p, x, x.suggestions[0]);
    expect(last()).toEqual({ type: 'goal:take', payload: { hostKey: LOCAL, suggestion: 'sg-1', seen: null } });
    expect(onScreen({ goal: null, goalChoice: null, suggestions: [idea] }).x).toMatchObject({ goal: { id: 'g-1' }, suggestions: [] });
  });

  it('is turned down, also when it is gone already', async () => {
    reply = () => refused('That suggestion is not open any more', { code: 'not-found' });
    const { p, x } = onScreen({ goal: null, goalChoice: null, suggestions: [idea] });
    expect(await store.refuse(p, x, x.suggestions[0])).toBe(true);
    expect(onScreen({ goal: null, goalChoice: null, suggestions: [idea] }).x.suggestions).toEqual([]);
  });
});
