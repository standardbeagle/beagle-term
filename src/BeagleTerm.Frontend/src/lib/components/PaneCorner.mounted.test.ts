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

const { activity } = vi.hoisted(() => ({ activity: new Map<string, { state: string }>() }));
vi.mock('$lib/stores/process-activity.svelte', () => ({ processActivity: { get: (id?: string) => (id ? activity.get(id) : undefined) } }));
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
    show({ cli: { live: [], stubs: [], machines: [], liveSessionOf: () => undefined, onGoTo: () => {} } });
    expect(corner()).toBeNull();
  });

  it('keeps its zero-height anchor mounted when it shows nothing: the scroller reads a child coming and going as new output', () => {
    show({ cli: { live: [], stubs: [], machines: [], liveSessionOf: () => undefined, onGoTo: () => {} } });
    const anchor = document.querySelector('.corner-anchor');
    expect(anchor).not.toBeNull();
    expect(anchor!.children).toHaveLength(0);
  });

  it('with the entry at the top, sits against the bottom edge of the view', () => {
    activity.set('s1', { state: 'needs-input' });
    show({ entryAtTop: true, viewHeight: 480, cli: { live: [exec('e1', 'claude')], stubs: [], machines: [], liveSessionOf: () => 's1', onGoTo: () => {} } });
    const anchor = document.querySelector<HTMLElement>('.corner-anchor')!;
    expect(anchor.classList.contains('bottom')).toBe(true);
    expect(anchor.style.getPropertyValue('--corner-view-h')).toBe('480px');
  });

  it('shows a needs-you item, not the working ones, and goes to it', () => {
    activity.set('s1', { state: 'needs-input' });
    activity.set('s2', { state: 'working' });
    const onGoTo = vi.fn();
    show({ cli: {
      live: [exec('e1', 'claude'), exec('e2', 'cargo build')], stubs: [], machines: [],
      liveSessionOf: (id: string) => (id === 'e1' ? 's1' : 's2'), onGoTo
    } });
    const chips = corner()!.querySelectorAll<HTMLButtonElement>('[data-testid="corner-needs-you"]');
    expect([...chips].map((c) => c.textContent?.trim())).toEqual(['! claude']);
    expect(corner()!.textContent).not.toContain('cargo build');
    chips[0].click();
    expect(onGoTo).toHaveBeenCalledWith({ executionId: 'e1' });
  });

  it('opens the live list from the header, and Ctrl+Alt+L opens it when nothing else shows', async () => {
    activity.set('s2', { state: 'working' });
    const cli = { live: [exec('e2', 'cargo build')], stubs: [], machines: [], liveSessionOf: () => 's2', onGoTo: vi.fn() };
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

  it('Ctrl+Alt+L finds nothing in a pane with nothing live', () => {
    const api = show({ cli: { live: [], stubs: [], machines: [], liveSessionOf: () => undefined, onGoTo: () => {} } });
    expect(api.focusCorner()).toBe(false);
  });

  it('Esc hands the keyboard back to the entry', () => {
    const onLeave = vi.fn();
    activity.set('s1', { state: 'needs-input' });
    show({ onLeave, cli: { live: [exec('e1', 'claude')], stubs: [], machines: [], liveSessionOf: () => 's1', onGoTo: () => {} } });
    corner()!.querySelector<HTMLButtonElement>('[data-testid="corner-needs-you"]')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    expect(onLeave).toHaveBeenCalledOnce();
  });

  it('fades while the output under it scrolls', async () => {
    activity.set('s2', { state: 'working' });
    vi.useFakeTimers();
    try {
      const scroller = document.createElement('div');
      document.body.appendChild(scroller);
      const api = show({ scroller: () => scroller, cli: {
        live: [exec('e2', 'cargo build')], stubs: [], machines: [], liveSessionOf: () => 's2', onGoTo: () => {}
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
