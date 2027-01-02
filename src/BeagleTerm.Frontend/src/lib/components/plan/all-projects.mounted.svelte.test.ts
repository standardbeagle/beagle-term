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
  send: vi.fn(), on: () => () => {}, getConnectionStatus: () => 'connected', onConnectionChange: () => () => {}, discardQueued: () => {}
}));

const { world, opened } = vi.hoisted(() => ({
  world: { scene: null as unknown, asked: [] as string[], answer: null as null | ((type: string, payload: Record<string, unknown>) => Promise<unknown>) },
  opened: { posts: [] as string[], pages: [] as unknown[], terminals: [] as string[], refuse: null as string | null }
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (type: string, payload: Record<string, unknown> = {}) => {
    world.asked.push(type);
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
import { windowKeyOf } from '$lib/utils/rail-projects';
import { LOCAL, NOW, ORCHARD, PAPERKITE, answerPlan, scenes, type PlanScene, type SceneName } from './plan-fixtures';
import '$lib/stores/host-links.svelte';
import '$lib/stores/plan-shell-window';
import { backlogStore } from '$lib/stores/backlog.svelte';
import { planGroup } from '$lib/stores/plan-group.svelte';
import { taskView } from '$lib/stores/task-view.svelte';
import { taskGraphStore } from '$lib/stores/task-graph.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import { projectGoalsStore } from '$lib/stores/project-goals.svelte';
import { projectPlanStore } from '$lib/stores/project-plan.svelte';
import { resolveFormats, useFormats } from '$lib/utils/formats.svelte';

let host: HTMLElement;
let page: Record<string, unknown> | null = null;
const one = <T extends HTMLElement = HTMLElement>(q: string) => host.querySelector<T>(q);
const all = (q: string) => [...host.querySelectorAll<HTMLElement>(q)];
const words = (e: Element | null) => e?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const button = (name: string | RegExp) => all('button').find((b) => (typeof name === 'string' ? words(b) === name : name.test(words(b))))!;
const press = (e: HTMLElement) => { e.focus(); e.click(); flushSync(); };

async function settle() { for (let i = 0; i < 6; i++) { await new Promise((r) => setTimeout(r)); flushSync(); await tick(); } }
async function show(scene: SceneName | PlanScene) {
  const s = typeof scene === 'string' ? scenes[scene]() : scene;
  world.answer = async (type, payload) => answerPlan(s, type, payload);
  planView.open('overview');
  page = mount(AllProjects, { target: host, props: { now: NOW } });
  await settle();
}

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
  projectGoalsStore.reset();
  planGroup.reset();
  taskView.reset();
  taskGraphStore.reset();
  host.remove();
  useFormats(resolveFormats());
});

describe('All projects', () => {
  it('has what needs the user before what an agent should pick up, then the projects', async () => {
    await show('normal');
    expect(all('h3').map(words)).toEqual(['Needs you', 'An agent should pick this up', 'AI accounts', 'Machines, room free right now']);
    expect(all('[data-testid="plan-waits"] .t').map(words)).toEqual([
      'orchard-api Keep password sign-in for old accounts?', 'tidepool Delete the old index on the test copy', 'orchard-api Faster first sign-in', 'tidepool Upgrade the map library']);
    expect(all('[data-testid="plan-project"]').map((p) => p.getAttribute('aria-label'))).toEqual(['orchard-api', 'tidepool']);
    expect(all(`[data-project="${ORCHARD}"] .title`).map(words)).toEqual(['Move sign-in to passkeys', 'Rate limits per customer', 'Load test the new sign-in', 'Faster first sign-in']);
  });

  it('has the room on accounts and machines above what it lists', async () => {
    await show('tasks');
    const order = all('[aria-labelledby="plan-needs"], [data-testid="plan-list"], [aria-label="Machines"], [aria-label="AI accounts"]')
      .map((e) => e.getAttribute('aria-labelledby') ?? e.getAttribute('aria-label') ?? 'list');
    expect(order).toEqual(['plan-needs', 'AI accounts', 'Machines', 'list']);
  });

  it('lists the tasks of every project by project, and the pieces where no backlog has any', async () => {
    taskView.look = 'list';
    await show('tasks');
    expect(all('[data-testid="task-group"]').map((g) => g.dataset.group)).toEqual(['orchard-api', 'tidepool']);
    press(button('Pieces'));
    await settle();
    expect(all('[data-testid="plan-project"]').length).toBeGreaterThan(0);
    expect(one('[data-testid="tasks"]')).toBeNull();
    await unmount(page!);
    planGroup.reset();
    taskGraphStore.reset();
    await show('normal');
    expect(button('Tasks')).toBeUndefined();
    expect(all('[data-testid="plan-project"]').length).toBeGreaterThan(0);
  });

  it('asks for no source that it does not show', async () => {
    await show('normal');
    expect([...new Set(world.asked)].sort()).toEqual(['goal:list', 'plan:accounts', 'plan:backlog', 'plan:machines', 'plan:overview', 'plan:tasks', 'ui:pref:get']);
  });

  it('folds a project nobody is on, and opens it in place', async () => {
    await show('normal');
    const fold = one('[data-testid="plan-resting"]')!;
    expect([words(fold), fold.getAttribute('aria-expanded')]).toEqual(['paperkite (1)', 'false']);
    press(fold);
    expect(one(`[data-project="${windowKeyOf(PAPERKITE, LOCAL)}"]`)).not.toBeNull();
    press(fold);
    expect(one(`[data-project="${windowKeyOf(PAPERKITE, LOCAL)}"]`)).toBeNull();
  });

  it('answers a question on the desktop, and leaves the page for it', async () => {
    await show('normal');
    press(button('Answer'));
    await settle();
    expect(opened.posts).toEqual(['post-1']);
    expect(planView.isOpen).toBe(false);
  });

  it('opens a pull request and stays', async () => {
    await show('normal');
    press(button('Open the pull request'));
    await settle();
    expect(opened.pages).toEqual([{ url: 'https://github.com/acme/orchard-api/pull/36', target: 'system' }]);
    expect(planView.isOpen).toBe(true);
  });

  it('says beside the row why it could not be opened, and stays', async () => {
    await show('normal');
    opened.refuse = 'It has just ended.';
    press(all('button').filter((b) => words(b) === 'Answer')[1]);
    await settle();
    expect(words(one('[role="alert"]'))).toBe('It has just ended.');
    expect(planView.isOpen).toBe(true);
  });

  it('opens a project by its name', async () => {
    await show('normal');
    press(one('[data-testid="plan-project-name"]')!);
    expect([planView.page, planView.projectKey]).toEqual(['project', ORCHARD]);
  });

  it('shows a piece beside the page, with what it waits for, and gives the keyboard back', async () => {
    await show('normal');
    const row = one('[data-testid="plan-piece"]')!;
    press(row);
    await settle();
    const detail = one('[data-testid="plan-detail"]')!;
    expect(row.getAttribute('aria-pressed')).toBe('true');
    expect(words(detail)).toContain('Keep password sign-in for old accounts?');
    expect(words(detail)).toContain('Claude, main: empty 15:50 to 18:20 at this pace');
    expect(words(detail)).toContain('After you answer');
    expect(words(detail)).not.toContain('basis');
    detail.querySelector<HTMLElement>('[aria-label="Close the detail"]')!.click();
    await settle();
    expect(one('[data-testid="plan-detail"]')).toBeNull();
    expect(document.activeElement).toBe(row);
  });

  it('shows every piece\'s detail, from every host', async () => {
    await show('normal');
    for (const row of all('[data-testid="plan-piece"]')) {
      press(row);
      await settle();
      expect(words(one('[data-testid="plan-detail"] h3'))).toBe(words(row.querySelector('.title')));
    }
    expect(words(one('[data-testid="plan-detail"]')).match(/Not moving/g)?.length ?? 0).toBeLessThan(2);
  });
});

describe('its states', () => {
  it('says that it reads, until a host has answered', async () => {
    world.answer = () => new Promise(() => {});
    planView.open('overview');
    page = mount(AllProjects, { target: host, props: { now: NOW } });
    await settle();
    expect(words(one('[role="status"]'))).toBe('Reading your projects');
  });

  it('says why it could not read them, and reads again', async () => {
    world.answer = async () => { throw new Error('The backend is not there'); };
    planView.open('overview');
    page = mount(AllProjects, { target: host, props: { now: NOW } });
    await settle();
    expect(words(one('[data-testid="plan-no-answer"]'))).toContain('The backend is not there');
    world.answer = async (type, payload) => answerPlan(scenes.normal(), type, payload);
    press(button('Read again'));
    await settle();
    expect(one('[data-testid="plan-say"]')).not.toBeNull();
  });

  it('says how a first project comes about', async () => {
    await show('empty');
    expect(words(one('[data-testid="plan-empty"]'))).toContain('No projects yet');
    expect(all('[data-testid="plan-waits"]')).toEqual([]);
  });

  it('has no list of what needs the user when nothing does, and says so', async () => {
    await show('nothingWaits');
    expect(one('[aria-labelledby="plan-needs"]')).toBeNull();
    expect(words(one('[data-testid="plan-say"]'))).toContain('Nothing needs you');
  });

  it('is whole without any source, and no missing one is a fault', async () => {
    await show('noSources');
    expect(all('[data-state="error"]')).toEqual([]);
    expect(all('[data-testid="plan-caution"]')).toEqual([]);
    expect(all('h3').map(words)).toEqual(['Machines, room free right now']);
    expect(words(one('[aria-label="Machines"]'))).toBe('laptop 5 of 8 cores, 9 of 16 GB free');
  });

  it('says beside the answer that it is old', async () => {
    await show('oldData');
    expect(words(one('[data-testid="plan-caution"]'))).toContain('last read 1.1 days ago');
    expect(all('h3').map(words)).toContain('Machines, when last read');
  });

  it('shows the work of a host that is gone as last known, in the row and in its detail', async () => {
    await show('hostGone');
    const row = one('[data-piece="branch:feat/passkeys"]')!;
    expect(words(row)).toContain('auth, as last known, cellar does not answer');
    press(row);
    expect(words(one('[data-testid="plan-detail"]'))).toContain('waits for you, as last known, cellar does not answer');
  });

  it('names a host that does not answer, and an older one with what it needs', async () => {
    await show('hostAway');
    expect(words(one('[data-testid="plan-say"]'))).toContain('cellar does not answer.');
    if (page) await unmount(page);
    projectPlanStore.reset();
    await show('olderHost');
    expect(words(one('.sources'))).toContain('cellar needs a newer BeagleTerm to show this');
  });

  it('keeps the first read apart from "nothing there"', async () => {
    await show('firstRead');
    expect(words(one('[data-testid="plan-caution"]'))).toBe('3 projects are still being read, so there may be more.');
  });

  it('says "at least" where not everything was counted, and what it could not place', async () => {
    await show('cutShort');
    const said = words(host);
    expect(said).toContain('At least 13. Nothing for you to do');
    expect(said).toContain('At least 11 more are not listed here.');
    expect(words(one(`[data-project="${ORCHARD}"]`))).toMatch(/At least \d+ more are not listed here\./);
    expect(said).not.toMatch(/(^|[^t] )(13|347)( |\.)/);
    expect(words(one('[data-testid="plan-caution"]'))).toBe('The folders of 2 terminals did not answer, so it is not known which project they are in.');
  });

  it('says of a piece that stands still since when, and draws it no time', async () => {
    await show('standsStill');
    const row = all('[data-testid="plan-piece"]').find((r) => words(r).includes('Compress old snapshots'))!;
    expect(words(row)).toContain('Merge queue stands still, 3 h');
    expect(words(row)).toContain('Not moving');
    expect(row.querySelector('[data-mark="still"]')).not.toBeNull();
    expect(row.querySelector('[data-mark="now"]')).toBeNull();
    expect(row.querySelectorAll('.lane [data-kind]')).toHaveLength(0);
  });

  it('keeps what was read while GitHub is held back, and says when it is read again', async () => {
    await show('heldBack');
    expect(all('[data-testid="plan-caution"]').map(words).at(-1)).toContain('it is read again from 16:10, last read 3 h ago');
    expect(all(`[data-project="${ORCHARD}"] .title`)).toHaveLength(4);
  });

  it('shows many projects: what runs as rows, the rest by name', async () => {
    await show('many');
    expect(all('[data-testid="plan-project"]').length).toBeLessThan(8);
    expect(all('.rest button').length + all('[data-testid="plan-project"]').length).toBe(25);
  });

  it('says where work was left on branches, and opens that list', async () => {
    const hosts = vi.spyOn(backlogStore, 'hosts', 'get').mockReturnValue([
      { hostKey: LOCAL, items: {}, branches: [{ project: ORCHARD, name: 'orchard-api', notOnMain: 5, leftovers: 3 }, { project: PAPERKITE, name: 'paperkite', notOnMain: 1, leftovers: 0 }] },
      { hostKey: 'old', items: {} }
    ] as unknown as typeof backlogStore.hosts);
    await show('normal');
    expect(words(one('[data-testid="plan-left-over"]'))).toContain('orchard-api (3)');
    expect(words(one('[data-testid="plan-left-over"]'))).not.toContain('paperkite');
    press(button('orchard-api (3)'));
    expect([planView.page, planView.projectKey]).toEqual(['project', windowKeyOf(ORCHARD, LOCAL)]);
    hosts.mockRestore();
  });

  it.each(Object.keys(scenes) as SceneName[])('has no fault a screen reader would meet: %s', async (name) => {
    await show(name);
    const row = one('[data-testid="plan-piece"]');
    if (row) { press(row); await settle(); }
    const r = await axe.run(host, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false }, 'heading-order': { enabled: false } } });
    expect(r.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.html).join(' | ')}`)).toEqual([]);
  });
});
