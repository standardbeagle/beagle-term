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
const world = vi.hoisted(() => ({ answer: null as null | (() => unknown) }));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async () => { try { return { ok: true, value: world.answer!() }; } catch (error) { return { ok: false, error }; } }
}));

import axe from 'axe-core';
import { flushSync, mount, tick, unmount } from 'svelte';
import TaskList from './TaskList.svelte';
import TaskPicture from './TaskPicture.svelte';
import TaskView from './TaskView.svelte';
import { taskGraph } from '../graph-fixtures';
import { NOW, asSent, host as answered } from '../plan-fixtures';
import { taskGraphStore } from '$lib/stores/task-graph.svelte';
import { taskView } from '$lib/stores/task-view.svelte';
import { groupTasks, pictureOf } from '$lib/utils/task-graph';
import { place } from '$lib/utils/task-graph-layout';
import { resolveFormats, useFormats } from '$lib/utils/formats.svelte';
import type { TaskGraphResult } from '$lib/types/task-graph';

let host: HTMLElement;
let page: Record<string, unknown> | null = null;
let graph: TaskGraphResult;
const picks: string[] = [];
const all = (q: string) => [...host.querySelectorAll<HTMLElement>(q)];
const one = <T extends HTMLElement = HTMLElement>(q: string) => host.querySelector<T>(q);
const words = (e: Element | null) => e?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
async function settle() { for (let i = 0; i < 6; i++) { await new Promise((r) => setTimeout(r)); flushSync(); await tick(); } }
async function show(project: string | null = null) {
  page = mount(TaskView, { target: host, props: { project, now: NOW, picked: null, onPick: (t) => { picks.push(t.id); } } });
  await settle();
}

beforeEach(() => {
  useFormats({ locale: 'en-GB', timeZone: 'UTC', hourCycle: 'h23', firstDay: 1 });
  host = document.body.appendChild(document.createElement('div'));
  graph = taskGraph();
  picks.length = 0;
  world.answer = () => asSent({ hosts: [answered(graph)] });
});
afterEach(async () => {
  if (page) await unmount(page);
  page = null;
  taskGraphStore.reset();
  taskView.reset();
  host.remove();
  useFormats(resolveFormats());
});

describe('the tasks', () => {
  it('say what holds up the most, and lead to it', async () => {
    await show();
    expect(words(one('[data-testid="tasks-hold"]'))).toBe('Holds up the most: One session store for every region 4 tasks wait for it, 2 steps deep');
    one('[data-testid="tasks-hold"] button')!.click();
    expect(picks).toEqual(['b-store']);
  });

  it('are a list with the same groups, each saying what it waits for', async () => {
    taskView.look = 'list';
    await show();
    expect(all('[data-testid="task-group"]').map((g) => g.dataset.group)).toEqual(['orchard-api', 'tidepool']);
    expect(words(one('[data-task="b-load"] small'))).toBe('Needs the result of “Passkey sign-in”');
    expect(words(one('[data-task="b-links"] small'))).toBe('Changes the same files as “Passkey sign-in”');
    expect(words(one('[data-testid="plan-project-name"]'))).toBe('orchard-api');
    const by = one<HTMLSelectElement>('[data-testid="task-group-by"]')!;
    by.value = 'state';
    by.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    expect(all('[data-testid="task-group"]').map((g) => g.dataset.group)).toEqual(['Needs you', 'Running', 'Ready to start', 'Being merged', 'Waits', 'Finished']);
  });

  it('fold the finished ones away, and a search finds them all the same', async () => {
    taskView.look = 'list';
    await show();
    expect(one('[data-task="b-done"]')).toBeNull();
    const fold = one('[data-testid="tasks-finished"]')!;
    expect([words(fold), fold.getAttribute('aria-expanded')]).toEqual(['Show 2 finished', 'false']);
    fold.click();
    await settle();
    expect(one('[data-task="b-done"]')).not.toBeNull();
    one('[data-testid="tasks-finished"]')!.click();
    const search = one<HTMLInputElement>('[data-testid="task-search"]')!;
    search.value = 'shorter links';
    search.dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    expect(all('[data-testid="task-row"]').map((r) => r.dataset.task)).toEqual(['b-done']);
  });

  it('show a change of state when they are read again, and say why they could not be', async () => {
    taskView.look = 'list';
    await show();
    graph.tasks.find((t) => t.id === 'b-prices')!.state = 'running';
    await taskGraphStore.refresh();
    await settle();
    expect(one('[data-task="b-prices"]')!.dataset.state).toBe('running');
    world.answer = () => { throw new Error('The backend is not there'); };
    await taskGraphStore.refresh();
    await settle();
    expect(words(one('[role="status"]'))).toContain('The backend is not there');
    expect(all('[data-testid="task-row"]').length).toBeGreaterThan(0);
  });

  it('say that there are none', async () => {
    graph = { at: NOW, tasks: [], waits: [], chains: [] };
    await show();
    expect(words(one('[data-testid="tasks-none"]'))).toBe('No task is in the backlog.');
  });
});

describe('the picture', () => {
  const given = () => {
    const picture = pictureOf([answered(taskGraph())]);
    const placement = place(null, picture.tasks, picture.links);
    return { picture, placement, groups: groupTasks(picture.tasks, 'project'), ofProjects: true, now: NOW, picked: null, isHit: () => true, finishedOf: () => [], isUnfolded: () => false, onFold: () => {}, onPick: () => {} };
  };
  const sized = (w: number, h: number) => {
    vi.spyOn(HTMLElement.prototype, 'offsetWidth', 'get').mockReturnValue(w);
    vi.spyOn(HTMLElement.prototype, 'offsetHeight', 'get').mockReturnValue(h);
  };
  afterEach(() => { vi.restoreAllMocks(); });

  it('draws a line for each wait, tells its kind apart, and marks the chain that holds up the most', async () => {
    sized(1200, 700);
    page = mount(TaskPicture, { target: host, props: given() });
    await settle();
    const lines = [...host.querySelectorAll<SVGPathElement>('[data-testid="task-line"]')];
    expect(lines).toHaveLength(5);
    expect(lines.filter((l) => l.dataset.kind === 'files').map((l) => l.dataset.to)).toEqual(['local b-links']);
    expect(lines.filter((l) => l.classList.contains('holds')).map((l) => l.dataset.to).sort()).toEqual(['local b-load', 'local b-passkeys']);
    expect(all('[data-testid="task-box"]')).toHaveLength(10);
  });

  it('is one stop for Tab, and the arrow keys go from box to box', async () => {
    sized(1200, 700);
    page = mount(TaskPicture, { target: host, props: given() });
    await settle();
    expect(all('[data-testid="task-box"][tabindex="0"]')).toHaveLength(1);
    one('[data-task="b-store"]')!.focus();
    one('[data-task="b-store"]')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true, cancelable: true }));
    await settle();
    expect((document.activeElement as HTMLElement).dataset.task).toBe('b-passkeys');
    expect(document.activeElement!.getAttribute('aria-label')).toContain('It needs the result of “One session store for every region”');
  });

  it.each([['picture', TaskPicture], ['list', TaskList]] as const)('has no fault a screen reader would meet, as a %s', async (_name, Part) => {
    sized(1200, 700);
    page = mount(Part as typeof TaskPicture, { target: host, props: given() });
    await settle();
    const r = await axe.run(host, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false }, 'heading-order': { enabled: false } } });
    expect(r.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.html).join(' | ')}`)).toEqual([]);
  });
});
