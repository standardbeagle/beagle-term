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
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(), on: () => () => {}, getConnectionStatus: () => 'connected', onConnectionChange: () => () => {}, discardQueued: () => {}
}));
vi.mock('$lib/stores/rpc', () => ({ tryRequest: async () => ({ ok: true, value: {} }) }));
const { asked } = vi.hoisted(() => ({ asked: [] as unknown[] }));
vi.mock('$lib/stores/center-focus.svelte', () => ({ centerFocus: { request: (id: unknown) => asked.push(id) } }));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: { activeDesktopId: 'd1' } }));

import { createRawSnippet, flushSync, mount, tick, unmount, type Component } from 'svelte';
import PlanFrame from './PlanFrame.svelte';
import PlanDetail from './PlanDetail.svelte';
import PlanHost from './PlanHost.svelte';
import PlanSwitch from './PlanSwitch.svelte';
import ProjectTile from './ProjectTile.svelte';
import StageSquares from './StageSquares.svelte';
import TimeAxis from './TimeAxis.svelte';
import TimeLane from './TimeLane.svelte';
import TimeLegend from './TimeLegend.svelte';
import WhenDone from './WhenDone.svelte';
import { HOUR, NOW } from './plan-fixtures';
import { PLAN_PAGES, type PlanPageProps } from './pages';
import '$lib/stores/host-links.svelte';
import '$lib/stores/plan-shell-window';
import { PLAN_PAGES_HERE, planView } from '$lib/stores/plan-view.svelte';
import type { WorkStage } from '$lib/types/project-plan';

const { overview: overviewPage, days: daysPage } = PLAN_PAGES;
let host: HTMLElement;
let mounted: Array<Record<string, unknown>> = [];
const text = (html: string) => createRawSnippet(() => ({ render: () => html }));
// eslint-disable-next-line @typescript-eslint/no-explicit-any
function show(component: Component<any>, props: Record<string, unknown>) {
  mounted.push(mount(component, { target: host, props }));
  flushSync();
  return host;
}
const escape = (on: EventTarget = document.activeElement!) => on.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
const one = <T extends HTMLElement>(q: string) => document.querySelector<T>(q);

beforeEach(() => { host = document.body.appendChild(document.createElement('div')); asked.length = 0; });
afterEach(async () => {
  for (const m of mounted) await unmount(m);
  mounted = [];
  planView.close();
  PLAN_PAGES.overview = overviewPage;
  PLAN_PAGES.days = daysPage;
  host.remove();
});

describe('the frame', () => {
  it('puts the keyboard on its title and closes with X and Escape', () => {
    const onClose = vi.fn();
    show(PlanFrame, { title: 'Projects', onClose, children: text('<p>page</p>') });
    expect(document.activeElement?.textContent).toBe('Projects');
    escape();
    one('[aria-label="Close"]')!.click();
    expect(onClose).toHaveBeenCalledTimes(2);
  });

  it('leaves an Escape that something in it used, and one of another part of the window', () => {
    const onClose = vi.fn();
    show(PlanFrame, { title: 'Projects', onClose, children: text('<input id="field">') });
    one('#field')!.addEventListener('keydown', (e) => e.preventDefault());
    escape(one('#field')!);
    const other = document.body.appendChild(document.createElement('button'));
    escape(other);
    other.remove();
    expect(onClose).not.toHaveBeenCalled();
  });

  it('keeps the keyboard on "Read again" while it reads, and reads once', async () => {
    let done!: () => void;
    const onRefresh = vi.fn(() => new Promise<void>((r) => { done = r; }));
    show(PlanFrame, { title: 'Projects', onRefresh, children: text('<p>page</p>'), sources: [{ id: 'a', label: 'GitHub', state: 'ok', text: 'read 2 min ago' }] });
    const again = one<HTMLButtonElement>('.sources button')!;
    again.focus();
    again.click();
    flushSync();
    expect(again.textContent).toBe('Reading');
    expect(again.getAttribute('aria-disabled')).toBe('true');
    expect(document.activeElement).toBe(again);
    again.click();
    expect(onRefresh).toHaveBeenCalledOnce();
    done();
    await tick();
    await tick();
    flushSync();
    expect(again.textContent).toBe('Read again');
  });

  it('says where its data is from, with a state that is not only a colour', () => {
    show(PlanFrame, { title: 'Projects', children: text('<p>page</p>'), sources: [
      { id: 'a', label: 'GitHub', state: 'ok', text: 'read 2 min ago' }, { id: 'b', label: 'bench', state: 'error', text: 'did not answer' },
      { id: 'c', label: 'Tasks', state: 'off', text: 'No task tracker is connected on this host' }] });
    expect([...host.querySelectorAll('.sources li')].map((l) => l.textContent)).toEqual(['GitHub read 2 min ago', 'Problem: bench did not answer', expect.stringMatching(/Tasks: No task tracker is connected on this host$/)]);
  });
});

describe('a detail', () => {
  it('takes the keyboard, gives it back, and is what Escape closes first', async () => {
    const opener = document.body.appendChild(document.createElement('button'));
    opener.focus();
    const onClose = vi.fn(() => { void unmount(mounted.pop()!); });
    show(PlanDetail, { title: 'Import pears', onClose, children: text('<p>detail</p>') });
    expect(document.activeElement?.textContent).toBe('Import pears');
    escape();
    await vi.waitFor(() => expect(document.activeElement).toBe(opener));
    expect(onClose).toHaveBeenCalledOnce();
    opener.remove();
  });

  it('keeps the page under it open', () => {
    const onClose = vi.fn();
    show(PlanFrame, { title: 'Projects', onClose, children: text('<p>page</p>'), detail: text('<aside>detail</aside>') });
    escape();
    expect(onClose).not.toHaveBeenCalled();
  });
});

describe('the host', () => {
  it('has every page that is offered, and offers every page it has', () => {
    expect([...PLAN_PAGES_HERE].sort()).toEqual(Object.keys(PLAN_PAGES).sort());
  });

  const settle = async () => { await tick(); await Promise.resolve(); await tick(); };

  it('draws the page that is open and gives the keyboard back when the user leaves it', async () => {
    PLAN_PAGES.overview = ((anchor: Node, props: PlanPageProps) => PlanFrame(anchor as never, { title: `at ${props.now > 0}`, children: text('<p>page</p>') } as never)) as unknown as Component<PlanPageProps>;
    const opener = document.body.appendChild(document.createElement('button'));
    opener.focus();
    show(PlanHost, {});
    planView.open('overview');
    flushSync();
    expect(document.activeElement?.textContent).toBe('at true');
    escape();
    await settle();
    expect(one('[data-testid="plan-frame"]')).toBeNull();
    expect(document.activeElement).toBe(opener);
    expect(asked).toEqual([]);
    opener.remove();
  });

  it('gives it to the desktop when what had it is gone', async () => {
    delete PLAN_PAGES.days;
    const opener = document.body.appendChild(document.createElement('button'));
    opener.focus();
    show(PlanHost, {});
    planView.open('days');
    flushSync();
    opener.remove();
    one('[aria-label="Close"]')!.click();
    await settle();
    expect(asked).toEqual(['d1']);
  });
});

describe('the marks', () => {
  const axis = { now: NOW, spanMs: 12 * HOUR };
  const stage = (over: Partial<WorkStage>): WorkStage => ({ at: 'checks', state: 'checks-failed', done: ['task', 'branch', 'pull-request'], since: null, unattended: false, ...over }) as WorkStage;

  it('says every step of a piece', () => {
    show(StageSquares, { stage: stage({}), now: NOW });
    expect(one('[role="img"]')!.getAttribute('aria-label')).toBe('Task: done, Branch: done, Pull request: done, Checks: stopped, Merge: to do');
    expect([...host.querySelectorAll('i')].map((i) => i.dataset.mark)).toEqual(['done', 'done', 'done', 'stopped', 'todo']);
    expect(one('.words')!.dataset.tone).toBe('trouble');
  });

  it('has a mark of its own for what stands still', () => {
    show(StageSquares, { stage: stage({ state: 'stalled', since: NOW - 3 * HOUR }), now: NOW });
    expect([...host.querySelectorAll('i')].map((i) => i.dataset.mark)).toEqual(['done', 'done', 'done', 'still', 'todo']);
    expect(one('.words')!.textContent).toBe('Checks stand still, 3 h');
  });

  it('draws bars where they are, marks one that goes on, and says them', () => {
    show(TimeLane, { axis, lane: { bars: [
      { kind: 'running', from: NOW, to: NOW + 3 * HOUR, label: 'Import pears: likely done' },
      { kind: 'could', from: NOW + 3 * HOUR, to: NOW + 20 * HOUR, label: 'Import pears: likely done' }], note: null } });
    const [a, b] = host.querySelectorAll<HTMLElement>('.hit');
    expect([a.style.left, a.style.width, b.style.left, b.style.width]).toEqual(['0%', '25%', '25%', '75%']);
    expect(b.querySelector('.goes-on')).not.toBeNull();
    expect(one('.lane')!.getAttribute('aria-label')).toBe('Import pears: likely done');
  });

  it('says in the lane what it does not know', () => {
    show(TimeLane, { axis, lane: { bars: [], note: { text: 'running, end not known', at: NOW } } });
    expect(one('.lane')!.textContent!.trim()).toBe('running, end not known');
  });

  it('labels the axis from now, and only the kinds a page draws', () => {
    show(TimeAxis, { axis });
    expect(one('.at-now')!.textContent).toMatch(/^Now /);
    expect(host.querySelectorAll('.mark:not(.sample)').length).toBeGreaterThan(2);
    show(TimeLegend, { kinds: ['running', 'before'] });
    expect([...host.querySelectorAll('li')].map((l) => l.textContent)).toEqual(['Running', 'Before the change']);
  });

  it('gives a time with what it rests on, a tile its state, and a switch its choice', () => {
    show(WhenDone, { words: { main: '16:00 to 18:00', basis: 'from 14 merged pull requests', tone: 'plain' } });
    expect(one('.when small')!.textContent).toBe('from 14 merged pull requests');
    show(ProjectTile, { name: 'orchard-app', state: 'needs' });
    expect(one('.tile')!.getAttribute('aria-label')).toBe('Needs you');
    const onPick = vi.fn();
    show(PlanSwitch, { label: 'Period', options: [{ id: 8, name: '8 hours' }, { id: 24, name: '24 hours' }], value: 8, onPick });
    expect(one('[aria-pressed="true"]')!.textContent).toBe('8 hours');
    host.querySelectorAll<HTMLElement>('.plan-switch button')[1].click();
    expect(onPick).toHaveBeenCalledWith(24);
  });
});
