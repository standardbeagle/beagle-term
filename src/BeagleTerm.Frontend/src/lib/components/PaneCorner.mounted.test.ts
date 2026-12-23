// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL corner; force Svelte's client build (see file-editor.test.ts).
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
vi.mock('$lib/stores/console-moves.svelte', () => ({
  consoleMoves: { undoOffer: null, undoLast: vi.fn(), dismissOffer: vi.fn() }
}));

import { flushSync, mount, tick, unmount } from 'svelte';
import PaneCorner from './PaneCorner.svelte';
import type { Execution } from '$lib/types/terminal';

let mounted: ReturnType<typeof mount> | null = null;

afterEach(() => {
  if (mounted) void unmount(mounted);
  mounted = null;
  activity.clear();
  document.body.innerHTML = '';
});

function exec(id: string, command: string): Execution {
  return { id, command, startTime: new Date(0), outputs: [] } as unknown as Execution;
}

function show(props: Record<string, unknown>) {
  mounted = mount(PaneCorner, { target: document.body, props });
  flushSync();
  return mounted as unknown as { focusCorner(): boolean; openLiveList(): void };
}

const corner = () => document.querySelector<HTMLElement>('[data-testid="pane-corner"]');

describe('the pane corner', () => {
  it('renders nothing when the pane is idle and nothing needs the user', () => {
    show({ cli: { live: [], moved: [], machines: [], liveSessionOf: () => undefined, onGoTo: () => {} } });
    expect(corner()).toBeNull();
  });

  it('keeps its zero-height anchor mounted when it shows nothing: the scroller reads a child coming and going as new output', () => {
    show({ cli: { live: [], moved: [], machines: [], liveSessionOf: () => undefined, onGoTo: () => {} } });
    const anchor = document.querySelector('.corner-anchor');
    expect(anchor).not.toBeNull();
    expect(anchor!.children).toHaveLength(0);
  });

  it('with the entry at the top, sits against the bottom edge of the view', () => {
    activity.set('s1', { state: 'needs-input' });
    show({ entryAtTop: true, viewHeight: 480, cli: { live: [exec('e1', 'claude')], moved: [], machines: [], liveSessionOf: () => 's1', onGoTo: () => {} } });
    const anchor = document.querySelector<HTMLElement>('.corner-anchor')!;
    expect(anchor.classList.contains('bottom')).toBe(true);
    expect(anchor.style.getPropertyValue('--corner-view-h')).toBe('480px');
  });

  it('draws nothing for an item that needs you: its button is in the console header, clear of the blocks', () => {
    activity.set('s1', { state: 'needs-input' });
    show({ cli: { live: [exec('e1', 'claude')], moved: [], machines: [], liveSessionOf: () => 's1', onGoTo: () => {} } });
    expect(corner()).toBeNull();
  });

  it('opens the live list from the header, and Ctrl+Alt+L opens it when nothing else shows', async () => {
    activity.set('s2', { state: 'working' });
    const cli = { live: [exec('e2', 'cargo build')], moved: [], machines: [], liveSessionOf: () => 's2', onGoTo: vi.fn() };
    const api = show({ cli });
    expect(corner()).toBeNull();
    expect(api.focusCorner()).toBe(true);
    flushSync();
    await tick();
    expect(document.querySelector('[data-testid="live-list"]')!.textContent).toContain('cargo build');
    expect(document.activeElement?.closest('[data-testid="pane-corner"]')).not.toBeNull();
    document.querySelector<HTMLButtonElement>('[data-testid="live-go"]')!.click();
    flushSync();
    await tick();
    expect(cli.onGoTo).toHaveBeenCalledWith({ executionId: 'e2' });
    expect(corner()).toBeNull();
  });

  const FLAGS = '--dangerously-skip-permissions';
  const moved = (id: string, kind: string, extra: Record<string, unknown> = {}) => ({
    stub: { daemonProcessId: id, consoleId: 'cli', name: `claude ${FLAGS}`, place: { kind } }, place: { kind, ...extra }, here: kind !== 'desktop'
  });

  it('groups what runs by where it is, each by its title and project, never by the line that started it', () => {
    activity.set('d1', { state: 'working', agent: 'claude', name: 'Fix the login test', nameSource: 'title', commandLine: `claude ${FLAGS}`, project: 'storefront' });
    activity.set('d2', { state: 'needs-input', agent: 'claude', name: 'Claude Code · ledger', nameSource: 'agent', commandLine: `claude ${FLAGS}`, project: 'ledger' });
    const onBringBack = vi.fn();
    const api = show({ cli: {
      live: [exec('e1', 'cargo build')], moved: [moved('d1', 'dock'), moved('d2', 'desktop', { desktopName: 'Desktop 4' }), moved('d3', 'dock')],
      machines: [], liveSessionOf: () => undefined, onGoTo: () => {}, onBringBack
    } });
    api.openLiveList();
    flushSync();
    const rows = (g: string) => [...document.querySelectorAll<HTMLElement>(`[data-group="${g}"] [data-testid="live-row"]`)];
    expect(rows('here').map((r) => r.querySelector('.name')!.textContent)).toEqual(['cargo build']);
    // One the daemon has said nothing about yet still goes by its agent, not its options.
    expect(rows('docked').map((r) => r.querySelector('.name')!.textContent)).toEqual(['Fix the login test', 'Claude Code']);
    expect(rows('docked')[0].querySelector('.project')!.textContent).toBe('storefront');
    expect(rows('docked')[0].querySelector('.who')!.getAttribute('title')).toBe(`claude ${FLAGS}`);
    expect(rows('moved')[0].textContent).toContain('ledger');
    expect(rows('moved')[0].textContent).toContain('Desktop 4');
    expect(document.querySelector('[data-testid="live-list"]')!.textContent).not.toContain(FLAGS);

    const back = (r: HTMLElement) => r.querySelector<HTMLButtonElement>('[data-testid="live-bring-back"]')!;
    expect(back(rows('moved')[0]).disabled).toBe(true);
    back(rows('docked')[0]).click();
    expect(onBringBack).toHaveBeenCalledWith(expect.objectContaining({ daemonProcessId: 'd1' }));
  });

  it('takes the keyboard when it opens: arrows walk its rows', async () => {
    const api = show({ cli: { live: [], moved: [moved('d1', 'dock'), moved('d2', 'dock')], machines: [], liveSessionOf: () => undefined, onGoTo: () => {} } }) as unknown as
      { focusLiveList(): boolean };
    expect(api.focusLiveList()).toBe(true);
    flushSync();
    await tick();
    const rows = [...document.querySelectorAll('[data-testid="live-row"]')];
    expect(rows[0].contains(document.activeElement)).toBe(true);
    document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true, cancelable: true }));
    expect(rows[1].contains(document.activeElement)).toBe(true);
  });

  it('floats a command waiting for its machine, which is no running item', () => {
    const run = vi.fn();
    const api = show({ cli: { live: [], moved: [], waiting: [
      { machine: 'buildbox', command: 'make test', since: 1 },
      { machine: 'buildbox', command: 'make deploy', since: 2, question: 'Still run?', actions: [{ label: 'Run', run }] }
    ], machines: [], liveSessionOf: () => undefined, onGoTo: () => {} } }) as unknown as { focusLiveList(): boolean };
    const rows = [...document.querySelectorAll('[data-testid="waiting-row"]')];
    expect(rows[0].textContent).toContain('make test · waiting for buildbox');
    rows[1].querySelector('button')!.click();
    expect(run).toHaveBeenCalledOnce();
    expect(api.focusLiveList()).toBe(false);
  });

  it('Ctrl+Alt+L opens the list when all the corner shows is a command waiting for its machine', async () => {
    activity.set('s1', { state: 'working' });
    const waiting = [{ machine: 'buildbox', command: 'make test', since: 1 }];
    const api = show({ cli: { live: [exec('e1', 'cargo build')], moved: [], waiting, machines: [], liveSessionOf: () => 's1', onGoTo: () => {} } });
    expect(api.focusCorner()).toBe(true);
    flushSync();
    await tick();
    expect(document.activeElement?.closest('[data-testid="live-list"]')).not.toBeNull();
  });

  it('Ctrl+Alt+L finds nothing to focus when a command waits and nothing runs', () => {
    const api = show({ cli: { live: [], moved: [], waiting: [{ machine: 'buildbox', command: 'make test', since: 1 }], machines: [], liveSessionOf: () => undefined, onGoTo: () => {} } });
    expect(api.focusCorner()).toBe(false);
  });

  it('Ctrl+Alt+L finds nothing in a pane with nothing live', () => {
    const api = show({ cli: { live: [], moved: [], machines: [], liveSessionOf: () => undefined, onGoTo: () => {} } });
    expect(api.focusCorner()).toBe(false);
  });

  it('Esc hands the keyboard back to the entry', () => {
    const onLeave = vi.fn();
    const api = show({ onLeave, cli: { live: [exec('e1', 'cargo build')], moved: [], machines: [], liveSessionOf: () => undefined, onGoTo: () => {} } });
    api.openLiveList();
    flushSync();
    corner()!.querySelector<HTMLButtonElement>('[data-testid="live-go"]')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    expect(onLeave).toHaveBeenCalledOnce();
  });

  it('fades while the output under it scrolls', async () => {
    activity.set('s2', { state: 'working' });
    vi.useFakeTimers();
    try {
      const scroller = document.createElement('div');
      document.body.appendChild(scroller);
      const api = show({ scroller: () => scroller, cli: {
        live: [exec('e2', 'cargo build')], moved: [], machines: [], liveSessionOf: () => 's2', onGoTo: () => {}
      } });
      api.openLiveList();
      flushSync();
      scroller.dispatchEvent(new Event('scroll'));
      flushSync();
      expect(corner()!.classList.contains('faded')).toBe(true);
      vi.advanceTimersByTime(1000);
      flushSync();
      expect(corner()!.classList.contains('faded')).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });
});
