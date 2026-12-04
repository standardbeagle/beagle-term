// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL shelf; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({
  hidden: new Set<string>(),
  // The REAL visibility store behind a hand-driven observer, for tests that need a block to come
  // back into view while the shelf is mounted (plain props are not reactive here).
  report: null as null | IntersectionObserverCallback,
  real: null as null | { observe(el: Element, id: string): () => void; isHidden(id: string): boolean },
  releases: [] as Array<() => void>,
  activity: new Map<string, Record<string, unknown>>(),
  preview: new Map<string, { lines: string[]; lastOutputAt?: string }>(),
  watch: vi.fn(),
  release: vi.fn()
}));

vi.mock('$lib/stores/live-shelf.svelte', async () => {
  const actual = await vi.importActual<typeof import('$lib/stores/live-shelf.svelte')>('$lib/stores/live-shelf.svelte');
  h.real = actual.createLiveShelfVisibility((cb) => {
    h.report = cb;
    return { observe() {}, unobserve() {}, disconnect() {} } as unknown as IntersectionObserver;
  });
  return { liveShelfVisibility: { isHidden: (id: string) => h.hidden.has(id) || h.real!.isHidden(id) } };
});
vi.mock('$lib/stores/process-activity.svelte', () => ({
  processActivity: { get: (id: string | undefined) => (id ? h.activity.get(id) : undefined) }
}));
vi.mock('$lib/stores/process-preview.svelte', () => ({
  processPreview: {
    get: (id: string | undefined) => (id ? h.preview.get(id) : undefined),
    watch: (...a: unknown[]) => {
      h.watch(...a);
      return h.release;
    }
  }
}));

import { mount, unmount, tick } from 'svelte';
import LiveShelf from './LiveShelf.svelte';
import { activityClock } from '$lib/stores/activity-clock.svelte';
import type { Execution } from '$lib/types/terminal';

const observed = new Map<string, Element>();
/** Drive the real visibility store: the block `id` is in view or scrolled away. */
function setInView(id: string, inView: boolean) {
  let el = observed.get(id);
  if (!el) {
    el = document.createElement('div');
    observed.set(id, el);
    h.releases.push(h.real!.observe(el, id));
  }
  h.report!(
    [{ target: el, isIntersecting: inView, boundingClientRect: { width: 100, height: 40 } } as unknown as IntersectionObserverEntry],
    null as unknown as IntersectionObserver
  );
}

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function exec(id: string, over: Partial<Execution> = {}): Execution {
  return { id, command: `cmd-${id}`, sessionId: 's', sessionManagerId: 'sm-1', startTime: new Date(Date.now() - 65_000), outputs: [], ...over };
}

function render(props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(LiveShelf, {
    target: host,
    props: {
      pane: 'main',
      paneProcessId: 'p1',
      foregroundProcessId: 'p1',
      scroller: () => host ?? undefined,
      liveSessionOf: () => undefined,
      ...props
    }
  } as never) as Record<string, unknown>;
}

async function settle() {
  for (let i = 0; i < 4; i++) {
    await tick();
    await Promise.resolve();
  }
}

const stubs = () => Array.from(host!.querySelectorAll<HTMLButtonElement>('[data-testid="live-shelf-stub"]'));

beforeEach(() => {
  h.hidden.clear();
  h.activity.clear();
  h.preview.clear();
  h.watch.mockClear();
  h.release.mockClear();
});

afterEach(() => {
  vi.useRealTimers();
  for (const release of h.releases.splice(0)) release();
  observed.clear();
  vi.unstubAllGlobals();
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

describe('LiveShelf', () => {
  it('renders nothing at all when nothing live is out of view', async () => {
    render({ rendered: [{ execution: exec('a'), parked: false, pane: 'main' }] });
    await settle();
    expect(host!.querySelector('[data-testid="live-shelf"]')).toBeNull();
  });

  it('shows a stub with name, last line and elapsed time, named for a screen reader', async () => {
    // Only Date is frozen (timers stay real for settle): the stub's start is 65s back, and on the
    // real clock a one-second stall between building it and rendering read "1m 06s".
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(new Date('2026-11-30T10:00:00Z'));
    h.hidden.add('a');
    render({
      rendered: [{
        execution: exec('a', {
          outputs: [{ type: 'text', block: { content: 'step 1\n\u001b[32mstep 2\u001b[0m\n', stream: 'stdout', timestamp: new Date().toISOString() } }]
        }),
        parked: false,
        pane: 'main'
      }]
    });
    await settle();
    const [stub] = stubs();
    expect(stub.querySelector('.name')?.textContent).toBe('cmd-a');
    expect(stub.querySelector('.line')?.textContent).toBe('step 2');
    expect(stub.querySelector('.elapsed')?.textContent).toBe('1m 05s');
    // No elapsed time in the name: a focused stub would be re-announced every second.
    expect(stub.getAttribute('aria-label')).toBe('Jump to cmd-a, Working, step 2');
    expect(stub.querySelector('.state-ring')?.getAttribute('data-state')).toBe('working');
  });

  it('jumps by scrolling the block into view and focusing its header', async () => {
    h.hidden.add('a');
    render({ rendered: [{ execution: exec('a'), parked: false, pane: 'main' }] });
    const block = document.createElement('div');
    block.dataset.executionId = 'a';
    const header = document.createElement('div');
    header.tabIndex = 0;
    header.setAttribute('data-block-header', '');
    block.appendChild(header);
    const scrolled = vi.fn();
    block.scrollIntoView = scrolled;
    host!.appendChild(block);
    await settle();
    stubs()[0].click();
    expect(scrolled).toHaveBeenCalledWith({ block: 'nearest' });
    expect(document.activeElement).toBe(header);
  });

  it('collapses past the cap into +N', async () => {
    const rendered = ['a', 'b', 'c', 'd', 'e'].map((id) => {
      h.hidden.add(id);
      return { execution: exec(id), parked: false, pane: 'main' as const };
    });
    render({ rendered });
    await settle();
    expect(stubs()).toHaveLength(2);
    const more = host!.querySelector<HTMLButtonElement>('[data-testid="live-shelf-more"]')!;
    expect(more.textContent).toBe('+3');
    more.click();
    await settle();
    expect(stubs()).toHaveLength(5);
  });

  it('expands and collapses with ONE toggle, so focus stays on it', async () => {
    const rendered = ['a', 'b', 'c', 'd', 'e'].map((id) => {
      h.hidden.add(id);
      return { execution: exec(id), parked: false, pane: 'main' as const };
    });
    render({ rendered });
    await settle();
    const toggle = host!.querySelector<HTMLButtonElement>('[data-testid="live-shelf-more"]')!;
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    toggle.focus();
    toggle.click();
    await settle();
    const after = host!.querySelector<HTMLButtonElement>('[data-testid="live-shelf-more"]')!;
    expect(after).toBe(toggle);
    expect(after.textContent).toBe('Less');
    expect(after.getAttribute('aria-expanded')).toBe('true');
    expect(document.activeElement).toBe(toggle);
    toggle.click();
    await settle();
    expect(toggle.textContent).toBe('+3');
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(document.activeElement).toBe(toggle);
  });

  it('moves focus to the next stub when the focused one comes back into view', async () => {
    for (const id of ['a', 'b', 'c']) setInView(id, false);
    render({ rendered: ['a', 'b', 'c'].map((id) => ({ execution: exec(id), parked: false, pane: 'main' as const })) });
    await settle();
    expect(stubs()).toHaveLength(3);
    const focused = stubs()[1];
    const leaving = focused.querySelector('.name')!.textContent!.replace('cmd-', '');
    focused.focus();
    setInView(leaving, true);
    await settle();
    expect(stubs()).toHaveLength(2);
    expect(document.activeElement).toBe(stubs()[1]);
  });

  it('hands focus to the pane when the last stub leaves', async () => {
    const focusFallback = vi.fn();
    setInView('a', false);
    render({ rendered: [{ execution: exec('a'), parked: false, pane: 'main' }], focusFallback });
    await settle();
    stubs()[0].focus();
    setInView('a', true);
    await settle();
    expect(host!.querySelector('[data-testid="live-shelf"]')).toBeNull();
    expect(focusFallback).toHaveBeenCalledTimes(1);
  });

  it('reports every height change through a ResizeObserver it disconnects on destroy', async () => {
    const instances: Array<{ cb: () => void; disconnect: ReturnType<typeof vi.fn> }> = [];
    vi.stubGlobal('ResizeObserver', class {
      disconnect = vi.fn();
      constructor(readonly cb: () => void) { instances.push(this); }
      observe() {}
      unobserve() {}
    });
    const onHeightChange = vi.fn();
    h.hidden.add('a');
    render({ rendered: [{ execution: exec('a'), parked: false, pane: 'main' }], onHeightChange });
    await settle();
    const shelf = host!.querySelector<HTMLElement>('[data-testid="live-shelf"]')!;
    expect(instances).toHaveLength(1);
    // A re-wrap or an expand changes the height without changing the count.
    Object.defineProperty(shelf, 'offsetHeight', { value: 48, configurable: true });
    instances[0].cb();
    expect(onHeightChange).toHaveBeenLastCalledWith(48);
    unmount(mounted!);
    mounted = null;
    expect(instances[0].disconnect).toHaveBeenCalled();
    expect(onHeightChange).toHaveBeenLastCalledWith(0);
  });

  it('lists, polls and ticks nothing while its terminal is not on screen', async () => {
    const holdersBefore = activityClock.holders;
    h.hidden.add('t');
    render({
      active: false,
      rendered: [{ execution: exec('t', { outputs: [{ type: 'pty', args: [] }] }), parked: false, pane: 'main' }],
      liveSessionOf: () => 'd1'
    });
    await settle();
    expect(host!.querySelector('[data-testid="live-shelf"]')).toBeNull();
    expect(h.watch).not.toHaveBeenCalled();
    expect(activityClock.holders).toBe(holdersBefore);
    // Ctrl+Alt+L behind an editor or on a hidden desktop: nothing to jump to, so the caller says so.
    expect((mounted as { jumpFirst: () => boolean }).jumpFirst()).toBe(false);
  });

  it('reads an inline terminal from the daemon, and watches its preview only while shown', async () => {
    h.hidden.add('t');
    h.activity.set('d1', { state: 'needs-input', evidence: 'Overwrite? [y/N]' });
    render({
      rendered: [{ execution: exec('t', { outputs: [{ type: 'pty', args: [] }] }), parked: false, pane: 'main' }],
      liveSessionOf: (id: string) => (id === 't' ? 'd1' : undefined)
    });
    await settle();
    const [stub] = stubs();
    expect(stub.dataset.state).toBe('needs-input');
    expect(stub.querySelector('.line')?.textContent).toBe('Overwrite? [y/N]');
    expect(h.watch).toHaveBeenCalledWith('d1', 'sm-1');
    unmount(mounted!);
    mounted = null;
    expect(h.release).toHaveBeenCalled();
  });

  it('lists the pane process\'s busy chats that are not on screen, and opens one', async () => {
    const select = vi.fn();
    const session = {
      isConnected: true, isProcessing: true, blockedOnUser: false, lastActivityAt: Date.now(),
      lastResponse: 'Reading files…', status: 'Thinking', init: { initialPrompt: 'fix the build' }
    };
    const slots = [
      { id: 'c1', kind: 'claude', session, ownerProcessId: 'p1', restarting: false },
      { id: 'c2', kind: 'acp', session, ownerProcessId: 'p2', restarting: false }
    ];
    render({
      rendered: [],
      overlay: {
        allChats: () => slots,
        chatsOf: (kind: string) => slots.filter((s) => s.kind === kind),
        isChatShown: () => false,
        selectChat: select
      }
    });
    await settle();
    const all = stubs();
    expect(all).toHaveLength(1);
    expect(all[0].dataset.kind).toBe('chat');
    expect(all[0].querySelector('.name')?.textContent).toContain('Claude');
    expect(all[0].querySelector('.line')?.textContent).toBe('Reading files…');
    all[0].click();
    expect(select).toHaveBeenCalledWith('claude', 'c1');
  });
});
