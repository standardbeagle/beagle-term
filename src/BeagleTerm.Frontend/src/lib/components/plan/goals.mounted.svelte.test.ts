// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL components; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});
vi.mock('$lib/stores/messages', () => ({
  send, on: () => () => {}, getConnectionStatus: () => 'connected', onConnectionChange: () => () => {}, discardQueued: () => {}
}));

const { world, opened, send } = vi.hoisted(() => ({
  send: vi.fn(),
  world: { scene: null as unknown, asked: [] as Array<{ type: string; payload: Record<string, unknown> }>, answer: null as null | ((type: string, payload: Record<string, unknown>) => Promise<unknown>) },
  opened: { posts: [] as string[], pages: [] as unknown[], terminals: [] as string[], refuse: null as string | null }
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (type: string, payload: Record<string, unknown> = {}) => {
    world.asked.push({ type, payload });
    try { return { ok: true, value: await world.answer!(type, payload) }; } catch (error) { return { ok: false, error }; }
  }
}));
vi.mock('$lib/stores/posts.svelte', () => ({ posts: {
  all: [{ id: 'post-1', hostKey: 'local', from: { processId: 't-auth' }, surface: { id: 's-1' } }], closed: []
}, notices: { openPanel: () => {}, unreadCount: () => 0 } }));
vi.mock('$lib/utils/post-open', () => ({ openPostInColumn: async (p: { id: string }) => { opened.posts.push(p.id); return true; } }));
vi.mock('$lib/stores/browser-open', () => ({ openPage: async (r: unknown) => { opened.pages.push(r); return null; } }));
vi.mock('$lib/stores/show-terminal', () => ({
  showTerminal: (id: string) => { opened.terminals.push(id); return true; },
  pressShowTerminal: async (id: string, show: () => boolean) => { if (opened.refuse) return opened.refuse; show(); return id ? null : null; }
}));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: { activeDesktopId: 'd1', locateDaemonProcessPane: () => null } }));
vi.mock('$lib/stores/center-focus.svelte', () => ({ centerFocus: { request: () => {} } }));
vi.mock('$lib/stores/unplaced.svelte', () => ({ unplacedStore: { start: () => () => {} } }));

import axe from 'axe-core';
import { flushSync, mount, tick, unmount } from 'svelte';
import AllProjects from './AllProjects.svelte';
import { NOW, SECOND, answerPlan, scenes, type PlanScene } from './plan-fixtures';
import { refusal, withGoals, withoutGoals } from './goal-fixtures';
import '$lib/stores/host-links.svelte';
import '$lib/stores/plan-shell-window';
import { MAY_NOT_GOALS, planAccess } from '$lib/stores/plan-access.svelte';
import { planGroup } from '$lib/stores/plan-group.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import { projectGoalsStore } from '$lib/stores/project-goals.svelte';
import { projectPlanStore } from '$lib/stores/project-plan.svelte';
import { resolveFormats, useFormats } from '$lib/utils/formats.svelte';

let host: HTMLElement;
let page: Record<string, unknown> | null = null;
const one = <T extends HTMLElement = HTMLElement>(q: string) => host.querySelector<T>(q);
const all = (q: string) => [...host.querySelectorAll<HTMLElement>(q)];
const words = (e: Element | null) => e?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const button = (name: string) => all('button').find((b) => words(b) === name)!;
const press = (e: HTMLElement) => { e.focus(); e.click(); flushSync(); };

async function settle() { for (let i = 0; i < 6; i++) { await new Promise((r) => setTimeout(r)); flushSync(); await tick(); } }
async function show(scene: PlanScene, by: 'project' | 'goal' = 'goal') {
  world.answer = async (type, payload) => (type === 'ui:pref:get' ? { key: payload.key, value: by } : answerPlan(scene, type, payload));
  planView.open('overview');
  page = mount(AllProjects, { target: host, props: { now: NOW } });
  await settle();
}
const id = (name: string) => `[data-testid="${name}"]`;
const at = (name: string) => one(id(name))!;
const changes = () => world.asked.filter((a) => /^goal:(?!list|history)/.test(a.type));
const type = (e: HTMLElement, value: string) => { (e as HTMLInputElement).value = value; e.dispatchEvent(new Event('input', { bubbles: true })); flushSync(); };
const submit = async () => { at('goal-form').dispatchEvent(new SubmitEvent('submit', { bubbles: true, cancelable: true })); await settle(); };
async function openPiece(title: string) { press(all(id('plan-piece')).find((e) => words(e.querySelector('.title')) === title)!); await settle(); }

beforeEach(() => {
  useFormats({ locale: 'en-GB', timeZone: 'UTC', hourCycle: 'h23', firstDay: 1 });
  host = document.body.appendChild(document.createElement('div'));
  Object.assign(opened, { posts: [], pages: [], terminals: [], refuse: null });
  world.asked = [];
});
afterEach(async () => {
  if (page) await unmount(page);
  page = null;
  planView.close();
  projectPlanStore.reset();
  planAccess.reset();
  planGroup.reset();
  projectGoalsStore.reset();
  host.remove();
  useFormats(resolveFormats());
});

describe('All projects by goal', () => {
  it('has the open goals by day, those without one after them, then what is under none, and the done ones folded', async () => {
    await show(withGoals());
    expect(all(`${id('goal-group')} h3`).map(words)).toEqual(['Spring release', 'Sign-in without passwords', 'Work without a connection']);
    const first = all(id('goal-group'))[0];
    expect([...first.querySelectorAll('.title')].map(words)).toEqual(['Load test the new sign-in', 'Compress old snapshots']);
    expect([...first.querySelectorAll(id('piece-under'))].map(words)).toEqual(['orchard-api', 'tidepool']);
    // The piece without a time comes before the time of the others, so none hides it.
    expect(words(at('goal-head'))).toMatch(/^Spring release 11 Mar, 0 of 2 pieces done 1 piece has no time yet the other /);
    expect(words(at('goal-none'))).toMatch(/^No goal set/);
    press(at('goals-done'));
    expect(all(`${id('goal-group')} h3`).map(words)).toContain('The first page in under a second');
  });

  it('has the room below the goals', async () => {
    await show(withGoals());
    const order = all(`${id('goal-group')}, ${id('goal-none')}, [aria-label="Machines"], [aria-label="AI accounts"]`).map((e) => e.getAttribute('aria-label'));
    expect(order).toEqual(['Spring release', 'Sign-in without passwords', 'Work without a connection', 'No goal set', 'Machines', 'AI accounts']);
  });

  it('says what goals are for where there are none, and sets the first', async () => {
    await show(withoutGoals());
    expect(words(at('goals-empty'))).toContain('No goals set yet');
    press(at('goals-set-first'));
    await settle();
    expect(document.activeElement).toBe(at('goal-name'));
    await submit();
    expect(words(at('goal-form'))).toContain('Give the goal a name.');
    type(at('goal-name'), 'Beta');
    type(at('goal-day'), '2026-04-02');
    await submit();
    expect(changes().map((a) => [a.type, a.payload])).toEqual([['goal:create', { hostKey: 'local', title: 'Beta', dueOn: '2026-04-02' }]]);
    expect(words(at('plan-detail'))).toContain('Beta');
    expect(words(at('goal-day-text'))).toBe('2 Apr');
  });

  it('never takes goals that could not be read for none', async () => {
    const s = withoutGoals();
    s.goals = s.goals!.map((h) => ({ ...h, result: null, error: 'The goals did not come' }));
    await show(s);
    expect(one(id('goals-empty'))).toBeNull();
    expect(words(at('goals-unread'))).toContain('The goals did not come.');
  });

  it('is remembered, and written only once the stored choice was read', async () => {
    await show(withGoals(), 'project');
    expect(one(id('goal-group'))).toBeNull();
    // Each row names its goal there.
    expect(words(one(id('piece-under')))).toBe('Sign-in without passwords');
    press(button('By goal'));
    await settle();
    expect(send).toHaveBeenCalledWith('ui:pref:set', { key: 'plan.groupBy', value: 'goal' });
    expect(at('goal-group')).not.toBeNull();
  });

  it('has nothing for axe to find, with a goal open', async () => {
    await show(withGoals());
    press(one(`${id('goal-head')} button`)!);
    await settle();
    const found = await axe.run(host, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } });
    expect(found.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.html).join(' | ')}`)).toEqual([]);
  });
});

describe('the goal of a piece', () => {
  it('is taken off without a question, and Undo puts it back', async () => {
    await show(withGoals());
    await openPiece('Move sign-in to passkeys');
    expect(words(at('piece-goal'))).toContain('Sign-in without passwords, 20 Mar');
    press(at('piece-goal-off'));
    await settle();
    expect(words(at('piece-goal'))).toContain('No goal set');
    expect(document.activeElement).toBe(at('piece-goal-change'));
    press(at('goal-undo'));
    await settle();
    expect(words(at('piece-goal'))).toContain('Sign-in without passwords');
    expect(changes().map((a) => [a.type, a.payload.seen])).toEqual([['goal:unlink', 'v-2'], ['goal:link', expect.stringMatching(/^v-new-/)]]);
  });

  it('is chosen from the open goals by typing, or is a new one', async () => {
    await show(withGoals());
    await openPiece('Faster first sign-in');
    press(at('piece-goal-change'));
    await settle();
    expect(all(id('goal-option')).map((e) => words(e))).toEqual(['Spring release11 Mar', 'Sign-in without passwords20 Mar', 'Work without a connection']);
    type(at('goal-find'), 'SPRING');
    expect(all(id('goal-option'))).toHaveLength(1);
    at('goal-find').dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    await settle();
    expect(words(at('piece-goal'))).toContain('Spring release');
    expect(one(id('goal-choice'))).toBeNull();
    press(at('piece-goal-change'));
    await settle();
    press(at('goal-new'));
    await settle();
    type(at('goal-name'), 'Quick start');
    await submit();
    expect(words(at('piece-goal'))).toContain('Quick start');
    expect(changes().map((a) => a.type)).toEqual(['goal:link', 'goal:create', 'goal:link']);
  });

  it('that changed meanwhile is shown as it is now, with nothing made', async () => {
    const s = withGoals();
    await show(s);
    await openPiece('Move sign-in to passkeys');
    const answer = world.answer!;
    world.answer = async (t, p) => {
      if (t === 'goal:unlink') throw refusal('changed', 'The goal of this work was changed meanwhile', { link: { project: p.project, piece: p.piece, goalId: 'g-5', revision: 4, changedAt: NOW, version: 'v-77' } });
      return answer(t, p);
    };
    press(at('piece-goal-off'));
    await settle();
    expect(words(at('piece-goal-fault'))).toBe('Its goal was changed meanwhile, so nothing was done. It is under “Work without a connection” now. Look at it, and choose again.');
    expect(words(at('piece-goal-name'))).toBe('Work without a connection');
  });

  it('that an agent suggests waits there, and counts nowhere', async () => {
    const s = scenes.normal();
    await show(s, 'project');
    const needs = words(one('[aria-labelledby="plan-needs"]'));
    expect(needs).not.toContain('Sign-in without passwords');
    await openPiece('Load test the new sign-in');
    expect(words(at('goal-idea'))).toBe('auth, claude suggests “Sign-in without passwords”. Put it there No');
    press(button('Put it there'));
    await settle();
    expect(one(id('goal-idea'))).toBeNull();
    expect(words(at('piece-goal-name'))).toBe('Sign-in without passwords');
    expect(changes()).toEqual([{ type: 'goal:take', payload: { hostKey: 'local', suggestion: 'sg-1', seen: null } }]);
  });
});

describe('a goal', () => {
  async function openGoal(title: string) { press(all(`${id('goal-head')} button`).find((b) => words(b) === title)!); await settle(); }

  it('has its pieces, what a merge replaced, and says that deleting stops no work', async () => {
    await show(withGoals());
    await openGoal('Sign-in without passwords');
    expect(all(`${id('goal-pieces')} li`)).toHaveLength(2);
    expect(words(at('goal-replaced'))).toBe('“Sign-in with passkeys only”, 27 MarChanged 3 days ago');
    expect(words(at('plan-detail'))).toContain('Deleting a goal stops no work.');
    await openGoal('Spring release');
    expect(one(id('goal-replaced'))).toBeNull();
  });

  it('is renamed without losing its day, and deleted with a way back', async () => {
    await show(withGoals());
    await openGoal('Sign-in without passwords');
    press(at('goal-rename'));
    await settle();
    type(at('goal-name'), 'Passkeys');
    await submit();
    expect(changes()[0].payload).toEqual({ hostKey: 'local', id: 'g-1', revision: 3, dueOn: '2026-03-20', title: 'Passkeys' });
    expect(document.activeElement).toBe(at('goal-rename'));
    press(at('goal-delete'));
    await settle();
    expect(one(id('plan-detail'))).toBeNull();
    expect(all(`${id('goal-group')} h3`).map(words)).not.toContain('Passkeys');
    expect(document.activeElement).not.toBe(document.body);
    expect(words(at('goal-undo-bar'))).toContain('“Passkeys” was deleted. The work under it goes on.');
    press(at('goal-undo'));
    await settle();
    expect(all(`${id('goal-group')} h3`).map(words)).toContain('Passkeys');
  });

  it('that was changed elsewhere while its form is open is not written over', async () => {
    const s = withGoals();
    await show(s);
    await openGoal('Sign-in without passwords');
    press(at('goal-set-day'));
    await settle();
    type(at('goal-day'), '2026-04-10');
    // Another window gives it another day, which this page has not read yet.
    const now = { ...projectGoalsStore.goal('g-1')!.goal, revision: 7, dueOn: '2026-04-02' };
    s.goals = s.goals!.map((h) => (h.result ? { ...h, result: { ...h.result, goals: h.result.goals.map((g) => (g.goal.id === 'g-1' ? { ...g, goal: now } : g)) } } : h));
    await submit();
    expect(changes().map((c) => c.payload.revision)).toEqual([3]);
    expect(words(at('goal-fault'))).toContain('It was changed meanwhile, so nothing was done.');
    expect((at('goal-day') as HTMLInputElement).value).toBe('2026-04-10');
    // The user has read that now, and saves again.
    await submit();
    expect(changes().map((c) => [c.payload.revision, c.payload.dueOn])).toEqual([[3, '2026-04-10'], [7, '2026-04-10']]);
    expect(one(id('goal-form'))).toBeNull();
  });

  it('that is newer on another host while its form is open is not written over on the one that lacks the change', async () => {
    const s = withGoals();
    await show(s);
    await openGoal('Sign-in without passwords');
    press(at('goal-set-day'));
    await settle();
    type(at('goal-day'), '2026-04-10');
    const now = { ...projectGoalsStore.goal('g-1')!.goal, revision: 7, dueOn: '2026-04-02' };
    const [mine] = s.goals!;
    const copy = mine.result!.goals.find((g) => g.goal.id === 'g-1')!;
    s.goals = [mine, { ...mine, hostKey: SECOND, label: 'cellar', result: { ...mine.result!, goals: [{ ...copy, goal: now, pieces: [], piecesTotal: 0 }] } }];
    await projectGoalsStore.refresh();
    await settle();
    expect(words(at('goal-day-text'))).toContain('2 Apr');
    await submit();
    // The first host would have taken it: it has the old one.
    expect(changes()).toEqual([]);
    expect(words(at('goal-fault'))).toContain('It was changed meanwhile, so nothing was done.');
    await submit();
    expect(changes().map((c) => [c.payload.hostKey, c.payload.revision, c.payload.dueOn])).toEqual([[SECOND, 7, '2026-04-10']]);
  });

  it('says which computer gets a change later', async () => {
    const s = withGoals();
    s.behind = [{ hostKey: SECOND, label: 'cellar', connected: false }];
    await show(s);
    expect(words(at('goal-behind'))).toContain('cellar gets it when it is connected again.');
  });

  it('is read on a phone with one sentence why, and no button that would be refused', async () => {
    planAccess.ofDevice(true);
    await show(withGoals(), 'project');
    press(button('By goal'));
    await settle();
    expect(one(id('goals-set'))).toBeNull();
    await openGoal('Sign-in without passwords');
    expect(words(at('plan-detail'))).toContain(MAY_NOT_GOALS);
    expect(one(`${id('goal-rename')}, ${id('goal-delete')}`)).toBeNull();
    press(one(`${id('goal-pieces')} button`)!);
    await settle();
    expect(one(`${id('piece-goal-change')}, ${id('piece-goal-off')}`)).toBeNull();
  });
});
