// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL header; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

type Facts = { state: string; agent?: string; name?: string; nameSource?: string; commandLine?: string; project?: string };
const { activity } = vi.hoisted(() => ({ activity: new Map<string, Facts>() }));
vi.mock('$lib/stores/process-activity.svelte', () => ({ processActivity: {
  get: (id?: string) => (id ? activity.get(id) : undefined),
  nameOf: (id?: string) => { const a = id ? activity.get(id) : undefined; return a?.name ? a : undefined; },
  placeOf: (id?: string) => { const p = id ? activity.get(id)?.project : undefined; return p ? { project: { name: p } } : undefined; }
} }));
vi.mock('$lib/stores/activity-clock.svelte', () => ({ activityClock: { now: 1_000_000, acquire: () => () => {} } }));
const link = vi.hoisted(() => ({ bridgeStatus: 'connected' }));
vi.mock('$lib/stores/connection.svelte', () => ({ connectionStore: link }));
vi.mock('$lib/stores/console-moves.svelte', () => ({ consoleMoves: { undoOffer: null, undoLast: vi.fn() } }));

import { flushSync, mount, tick, unmount } from 'svelte';
import ConsoleHeader from './ConsoleHeader.svelte';
import type { Execution } from '$lib/types/terminal';

// happy-dom's observer never fires: this one lets a test say the row changed width.
let resized: (entries: { target: Element }[]) => void = () => {};
globalThis.ResizeObserver = class {
  constructor(cb: (entries: { target: Element }[]) => void) { resized = cb; }
  observe(): void {}
  unobserve(): void {}
  disconnect(): void {}
} as unknown as typeof ResizeObserver;
async function resizeTo(px: number): Promise<void> {
  rowWidth = px;
  resized([{ target: document.querySelector('[data-testid="console-header"]')! }]);
  flushSync();
  await tick();
  await Promise.resolve();
}

let mounted: ReturnType<typeof mount> | null = null;

// happy-dom lays nothing out: the row's width is what a test says it is.
let rowWidth = 1000;
beforeEach(() => {
  rowWidth = 1000;
  vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockImplementation(() => rowWidth);
});

afterEach(() => {
  vi.restoreAllMocks();
  if (mounted) void unmount(mounted);
  mounted = null;
  activity.clear();
  link.bridgeStatus = 'connected';
  document.body.innerHTML = '';
});

const exec = (id: string, command: string) => ({ id, command, startTime: new Date(0), outputs: [] }) as unknown as Execution;
const chips = () => [...document.querySelectorAll<HTMLButtonElement>('[data-testid="console-needs-you"]')];
const key = (el: Element, name: string) => el.dispatchEvent(new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true }));

function show(live: Execution[], more: Record<string, unknown> = {}, props: Record<string, unknown> = {}) {
  const onGoTo = vi.fn();
  const onOpenLiveList = vi.fn();
  const onLeave = vi.fn();
  const base = {
    machines: [], target: undefined, liveOnly: false, finishedHidden: 0, olderDaemon: false,
    onToggleFilter: () => {}, onOpenLiveList, onStopAll: () => {}, onLeave,
    cli: { live, moved: [], machines: [], liveSessionOf: (id: string) => `s-${id}`, onGoTo, ...more }
  };
  // Not a spread: a getter in `props` stays one, so a test can change what the header is given.
  mounted = mount(ConsoleHeader, { target: document.body, props: Object.defineProperties(base, Object.getOwnPropertyDescriptors(props)) });
  flushSync();
  return { api: mounted as unknown as { focusNeedsYou(): boolean }, onGoTo, onOpenLiveList, onLeave };
}

describe('the console header', () => {
  it('has a button for the item that needs you, not for the working one, and goes to it', () => {
    activity.set('s-e1', { state: 'needs-input', agent: 'claude', project: 'ledger' });
    activity.set('s-e2', { state: 'working' });
    const { onGoTo } = show([exec('e1', 'claude'), exec('e2', 'cargo build')]);
    expect(document.querySelector('[data-testid="console-header-count"]')!.textContent!.trim()).toBe('2 live · 1 needs you');
    expect(chips().map((c) => c.textContent!.replace(/\s+/g, ' ').trim())).toEqual(['! Claude Code ledger']);
    chips()[0].click();
    expect(onGoTo).toHaveBeenCalledWith({ executionId: 'e1' });
  });

  it('names two machines that share a label', () => {
    const machine = (hostKey: string, number: number, label: string) => ({ hostKey, number, label, home: number === 1 });
    const machines = [machine('local', 1, 'desk'), machine('me@box:22', 2, 'me@box'), machine('me@box:2222', 3, 'me@box')];
    show([], {}, { machines, target: machines[2] });
    expect([...document.querySelectorAll('.machine')].map((m) => m.textContent)).toEqual(['me@box', 'desk', 'me@box']);
  });

  it('goes to one that moved to another desktop, and says where it is', () => {
    activity.set('d2', { state: 'needs-input', agent: 'claude' });
    const place = { kind: 'desktop', desktopName: 'Desktop 4' };
    const { onGoTo } = show([], { moved: [{ stub: { daemonProcessId: 'd2', consoleId: 'cli', name: 'claude', place }, place, here: false }] });
    expect(chips()[0].textContent).toContain('(Desktop 4)');
    chips()[0].click();
    expect(onGoTo).toHaveBeenCalledWith({ daemonProcessId: 'd2' });
  });

  it('has a button for each of three in a wide row', () => {
    for (const id of ['s-e1', 's-e2', 's-e3']) activity.set(id, { state: 'needs-input' });
    show([exec('e1', 'one'), exec('e2', 'two'), exec('e3', 'three')]);
    expect(chips()).toHaveLength(3);
    expect(document.querySelector('.more-needs')).toBeNull();
  });

  it('in a narrow row the count and the filter say less, and Show all stays', () => {
    rowWidth = 400;
    activity.set('s-e1', { state: 'needs-input' });
    show([exec('e1', 'claude'), exec('e2', 'cargo build')], {}, { liveOnly: true, finishedHidden: 9 });
    expect(document.querySelector('[data-testid="console-header-count"]')!.textContent!.trim()).toBe('2 live');
    expect(chips()).toHaveLength(1);
    expect(document.querySelector('.filtered')!.textContent!.trim()).toBe('Show all');
  });

  it('with more than fit, shows the first and +N, which says what it counts and opens the list', () => {
    rowWidth = 500;
    for (const id of ['s-e1', 's-e2', 's-e3']) activity.set(id, { state: 'needs-input' });
    const { onOpenLiveList } = show([exec('e1', 'one'), exec('e2', 'two'), exec('e3', 'three')]);
    expect(chips()).toHaveLength(1);
    const more = document.querySelector<HTMLButtonElement>('.more-needs')!;
    expect(more.textContent!.trim()).toBe('+2');
    expect(more.getAttribute('aria-label')).toMatch(/^2 more need you/);
    more.click();
    expect(onOpenLiveList).toHaveBeenCalledOnce();
  });

  it('takes the keyboard on its first button: arrows move, Esc goes back to the entry', () => {
    rowWidth = 500;
    for (const id of ['s-e1', 's-e2']) activity.set(id, { state: 'needs-input' });
    const { api, onLeave } = show([exec('e1', 'one'), exec('e2', 'two')]);
    expect(api.focusNeedsYou()).toBe(true);
    expect(document.activeElement).toBe(chips()[0]);
    key(chips()[0], 'ArrowRight');
    expect(document.activeElement).toBe(document.querySelector('.more-needs'));
    key(document.activeElement!, 'Escape');
    expect(onLeave).toHaveBeenCalledOnce();
  });

  it('in the narrowest row leaves out the machine name and still has every control', () => {
    rowWidth = 212;
    for (const id of ['s-e1', 's-e2', 's-e3']) activity.set(id, { state: 'needs-input' });
    const here = { hostKey: 'local', label: 'buildbox' };
    show([exec('e1', 'one'), exec('e2', 'two'), exec('e3', 'three')], {}, { machines: [here], target: here, liveOnly: true, finishedHidden: 9 });
    expect(document.querySelector('.machine')).toBeNull();
    expect([...document.querySelectorAll('.console-header button')].map((b) => b.getAttribute('aria-label') ?? b.textContent!.replace(/\s+/g, ' ').trim()))
      .toEqual(['3 live', '! one', expect.stringMatching(/^2 more need you/), 'Show all', 'Console actions']);
  });

  it('keeps the keyboard when a resize swaps the focused button for +N, and back', async () => {
    for (const id of ['s-e1', 's-e2', 's-e3']) activity.set(id, { state: 'needs-input' });
    show([exec('e1', 'one'), exec('e2', 'two'), exec('e3', 'three')]);
    chips()[2].focus();
    await resizeTo(500);
    expect(document.activeElement).toBe(document.querySelector('.more-needs'));
    await resizeTo(1000);
    expect(document.activeElement).toBe(chips()[1]);
  });

  it('gives the keyboard to the entry when the last question is answered elsewhere', async () => {
    activity.set('s-e1', { state: 'needs-input' });
    const cli = (live: Execution[]) => ({ live, moved: [], machines: [], liveSessionOf: (id: string) => `s-${id}`, onGoTo: () => {} });
    let now = $state.raw(cli([exec('e1', 'one')]));
    const { api, onLeave } = show([], {}, { get cli() { return now; } });
    expect(api.focusNeedsYou()).toBe(true);
    activity.set('s-e1', { state: 'working' });
    now = cli([exec('e1', 'one')]);
    flushSync();
    await tick();
    await Promise.resolve();
    expect(chips()).toHaveLength(0);
    expect(onLeave).toHaveBeenCalledOnce();
  });

  it('says the count is old news while the link to the daemon is down, in words where they fit', async () => {
    link.bridgeStatus = 'disconnected';
    activity.set('s-e1', { state: 'needs-input' });
    show([exec('e1', 'claude')]);
    const count = document.querySelector<HTMLElement>('[data-testid="console-header-count"]')!;
    expect(count.textContent!.trim()).toBe('1 live · 1 needs you, last known');
    expect(document.querySelector('.console-header')!.classList).toContain('stale');
    await resizeTo(300);
    expect(count.textContent!.trim()).toBe('1 live');
    expect(count.title).toMatch(/lost its link/);
  });

  it('leaves the keyboard alone when nothing needs you', () => {
    activity.set('s-e1', { state: 'working' });
    expect(show([exec('e1', 'one')]).api.focusNeedsYou()).toBe(false);
  });
});
