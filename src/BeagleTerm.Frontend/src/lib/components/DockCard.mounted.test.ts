// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL card; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({
  activity: new Map<string, Record<string, unknown>>(),
  notices: new Map<string, { seq: number; title: string; body: string }>(),
  preview: new Map<string, { lines: string[]; screen?: { cols: number; rows: number; lines: string[] } }>(),
  watch: vi.fn(),
  release: vi.fn(),
  request: vi.fn(),
  clear: vi.fn()
}));

vi.mock('$lib/stores/process-activity.svelte', () => ({
  processActivity: {
    placeOf: () => undefined,
    statusCell: () => undefined,
    get: (id: string) => h.activity.get(id),
    notification: (id: string) => h.notices.get(id),
    nameOf: () => undefined
  }
}));
vi.mock('$lib/stores/process-preview.svelte', () => ({
  processPreview: {
    get: (id: string) => h.preview.get(id),
    watch: (...a: unknown[]) => {
      h.watch(...a);
      return h.release;
    }
  }
}));
vi.mock('$lib/stores/attention.svelte', () => ({
  attentionStore: { request: (...a: unknown[]) => h.request(...a), clear: (...a: unknown[]) => h.clear(...a) }
}));
vi.mock('$lib/stores/interruptions.svelte', () => ({ interruptions: { forOwner: () => undefined, setLostSessionSettler: () => {} } }));

import { mount, unmount, tick } from 'svelte';
import DockCard from './DockCard.svelte';
import { surfaces } from '$lib/stores/surfaces.svelte';
import { noticeColumn, surfaceItemKey } from '$lib/stores/notice-column.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

const proc = { id: 'p1', name: 'claude', state: 'running', sessionManagerId: 'sm-1' };

function render(over: Record<string, unknown> = {}) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(DockCard, {
    target: host,
    props: {
      process: proc,
      isForeground: false,
      executing: false,
      collapsed: false,
      onUndock: () => {},
      ...over
    }
  } as never) as Record<string, unknown>;
}

async function settle() {
  for (let i = 0; i < 4; i++) {
    await tick();
    await Promise.resolve();
  }
}

function teardown() {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
}

beforeEach(() => {
  h.activity.clear();
  h.notices.clear();
  h.preview.clear();
  h.watch.mockClear();
  h.release.mockClear();
  h.request.mockClear();
  h.clear.mockClear();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

describe('DockCard interview button', () => {
  const interview = {
    id: 'iv-1', ownerProcessId: 'd1', kind: 'frame', placement: 'panel', actions: [], state: 'fresh', seq: 1,
    data: { app: 'beagle-interview/1', html: '<p/>', title: 'Plan', status: 'asking', round: 1,
      questions: [{ id: 'name', title: 'Name?', kind: 'text' }] }
  };

  beforeEach(() => {
    surfaces.reset();
    noticeColumn.reset();
  });

  it("shows the docked agent's interview as a button in the card's row, outside the miniature, and opens the popup", async () => {
    h.preview.set('d1', { lines: ['$ claude'], screen: { cols: 80, rows: 24, lines: ['$ claude'] } });
    surfaces.changed({ sessionId: 'sm-1', surface: interview });
    const onUndock = vi.fn();
    render({ process: { ...proc, daemonProcessId: 'd1' }, onUndock });
    await settle();
    const chip = host!.querySelector<HTMLButtonElement>('[data-testid="interview-chip"]');
    expect(chip).not.toBeNull();
    expect(chip!.textContent).toContain('1 to answer');
    expect(chip!.closest('.dock-mini, .dock-preview')).toBeNull();
    expect(chip!.closest('[data-testid="dock-interviews"]')).not.toBeNull();
    chip!.click();
    chip!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    expect(noticeColumn.otherKey).toBe(surfaceItemKey({ ownerProcessId: 'd1', id: 'iv-1' }));
    expect(onUndock).not.toHaveBeenCalled();
  });

  it('has no button when collapsed, or for a card with no interview', async () => {
    surfaces.changed({ sessionId: 'sm-1', surface: interview });
    render({ process: { ...proc, daemonProcessId: 'd1' }, collapsed: true });
    await settle();
    expect(host!.querySelector('[data-testid="interview-chip"]')).toBeNull();
    unmount(mounted!);
    mounted = null;
    host!.remove();
    render({ process: { ...proc, daemonProcessId: 'other' } });
    await settle();
    expect(host!.querySelector('[data-testid="interview-chip"]')).toBeNull();
  });
});

describe('DockCard docked-app surface', () => {
  it('offers Shut down on a running card, and clicking it does not undock the card', async () => {
    const onShutdown = vi.fn();
    const onUndock = vi.fn();
    render({ onShutdown, onUndock });
    await tick();
    const btn = host!.querySelector<HTMLButtonElement>('[data-testid="dock-shutdown"]');
    expect(btn).not.toBeNull();
    btn!.click();
    expect(onShutdown).toHaveBeenCalledTimes(1);
    expect(onUndock).not.toHaveBeenCalled();
  });

  it('a click, Enter, Space or the ↗ each undock — once per act; there is no focus-without-undocking', async () => {
    const onUndock = vi.fn();
    render({ onUndock });
    await tick();
    const card = host!.querySelector<HTMLElement>('[data-testid="dock-card"]')!;
    card.click();
    expect(onUndock).toHaveBeenCalledTimes(1);
    // Enter and Space are the browser's own on a button: a click of it (dock.spec and dock-situations press the keys).
    const button = card.querySelector<HTMLButtonElement>('.dock-open')!;
    expect([button.tagName, button.type]).toEqual(['BUTTON', 'button']);
    button.click();
    expect(onUndock).toHaveBeenCalledTimes(2);
    // The ↗ does the card's act, and does not also bubble a second one.
    host!.querySelector<HTMLButtonElement>('.dock-restore')!.click();
    expect(onUndock).toHaveBeenCalledTimes(3);
  });

  it('shows Close instead of Shut down when there is something gone to clear', async () => {
    render({ onShutdown: vi.fn(), onClear: vi.fn() });
    await tick();
    expect(host!.querySelector('[data-testid="dock-clear"]')).not.toBeNull();
    expect(host!.querySelector('[data-testid="dock-shutdown"]')).toBeNull();
  });

  it('shows the program-supplied status in place of the cwd', async () => {
    h.activity.set('p1', { state: 'unknown', status: 'Running tests (3/12)' });
    render();
    await settle();
    expect(host!.querySelector('.dock-detail.status')?.textContent).toBe('Running tests (3/12)');
  });

  it("shows the root status record's title, message and progress, over the older status line", async () => {
    h.activity.set('p1', {
      state: 'working',
      status: 'legacy status',
      programStatus: [{ id: null, state: 'working', app: 'deploy', title: 'Deploy', msg: 'Pushing v2.4.1', progress: 40, at: 1 }]
    });
    render();
    await settle();
    expect(host!.querySelector('.dock-detail.status')?.textContent).toBe('Deploy — Pushing v2.4.1');
    const bar = host!.querySelector('[role="progressbar"]');
    expect(bar?.getAttribute('aria-valuenow')).toBe('40');
  });

  it('draws no bar for a working root record with no percentage (the ring says busy), and none for a done one', async () => {
    h.activity.set('p1', { state: 'working', programStatus: [{ id: null, state: 'working', msg: 'Syncing', at: 1 }] });
    render();
    await settle();
    expect(host!.querySelector('[role="progressbar"]')).toBeNull();
    teardown();
    // An error with no percentage is an alert: a full, static red bar.
    h.activity.set('p1', { state: 'working', progressState: 'error' });
    render();
    await settle();
    const bar = host!.querySelector('[role="progressbar"]');
    expect(bar?.classList.contains('error')).toBe(true);
    expect((bar!.querySelector('.dock-progress-fill') as HTMLElement).style.width).toBe('100%');
    teardown();
    h.activity.set('p1', { state: 'idle', progress: 50, progressState: 'normal', programStatus: [{ id: null, state: 'done', msg: 'Synced', at: 1 }] });
    render();
    await settle();
    expect(host!.querySelector('[role="progressbar"]')).toBeNull();
    expect(host!.querySelector('.dock-detail.status')?.textContent).toBe('Synced');
  });

  it('lists child status records as task lines, blocked first, as text', async () => {
    h.activity.set('p1', {
      state: 'needs-input',
      programStatus: [
        { id: null, state: 'working', app: 'deploy', at: 1 },
        { id: 'us-east', state: 'done', title: 'US East', msg: 'Healthy', app: 'deploy', at: 2 },
        { id: 'eu-west', state: 'blocked', kind: 'permission', title: 'EU West', msg: '<b>Approve</b>?', app: 'deploy', at: 3 },
        { id: 'us-east/push', state: 'working', progress: 70, at: 4 }
      ]
    });
    render();
    await settle();
    const lines = [...host!.querySelectorAll('[data-testid="dock-task"]')];
    expect(lines.map((l) => l.getAttribute('data-state'))).toEqual(['blocked', 'done', 'working']);
    expect(lines[0].querySelector('.dock-task-label')?.textContent).toBe('EU West');
    expect(lines[0].querySelector('.sr-only')?.textContent).toBe('needs permission');
    // Program text is text: the markup is shown, never rendered.
    expect(lines[0].querySelector('.dock-task-detail')?.textContent).toBe('<b>Approve</b>?');
    expect(lines[0].querySelector('b')).toBeNull();
    expect(lines[2].querySelector('.dock-task-label')?.textContent).toBe('push');
    expect(lines[2].querySelector('.dock-task-pct')?.textContent).toBe('70%');
  });

  it('shows no task lines when collapsed', async () => {
    h.activity.set('p1', { state: 'working', programStatus: [{ id: 'a', state: 'working', at: 1 }] });
    render({ collapsed: true });
    await settle();
    expect(host!.querySelector('[data-testid="dock-tasks"]')).toBeNull();
  });

  it('renders the preview lines, and watches only while expanded', async () => {
    h.preview.set('p1', { lines: ['$ tail -f log', 'line two'] });
    render();
    await settle();
    expect(host!.querySelector('[data-testid="dock-preview"]')?.textContent).toBe('$ tail -f log\nline two');
    expect(h.watch).toHaveBeenCalledWith('p1', 'sm-1');
  });

  it('draws the screen rows at a readable size, clipped to the card, never scaled to the terminal width', async () => {
    h.preview.set('p1', {
      lines: ['$ ls'],
      screen: { cols: 100, rows: 25, lines: ['$ ls', ...Array(24).fill('')] },
    });
    render();
    await settle();
    const mini = host!.querySelector<HTMLElement>('[data-testid="dock-mini"]');
    expect(mini).not.toBeNull();
    // No shrink-to-fit: no aspect-ratio box, and no font size derived from the terminal's column count.
    expect(mini!.style.aspectRatio).toBe('');
    expect(host!.querySelector<HTMLElement>('[data-testid="dock-preview"]')!.style.fontSize).toBe('');
    expect(mini!.dataset.cols).toBe('100');
    // Blank rows are kept: they are what makes the copy the same shape as the panel.
    expect(host!.querySelector('[data-testid="dock-preview"]')?.textContent?.split('\n')).toHaveLength(25);
  });

  it('colours the miniature from the daemon\'s styled runs', async () => {
    h.preview.set('p1', {
      lines: ['ok fail'],
      screen: {
        cols: 80,
        rows: 2,
        lines: ['ok fail', ''],
        runs: [[{ t: 'ok ', fg: 2 }, { t: 'fail', fg: 1, a: 1 }], []],
        bg: '#101820'
      } as never
    });
    render();
    await settle();
    const spans = host!.querySelectorAll<HTMLElement>('[data-testid="dock-preview"] span');
    expect(spans).toHaveLength(2);
    expect(spans[0].style.color).toBe('var(--ansi-green)');
    expect(spans[1].style.color).toBe('var(--ansi-red)');
    expect(spans[1].style.fontWeight).toBe('700');
    // Text is unchanged by colour, and the program's own background reaches the frame.
    expect(host!.querySelector('[data-testid="dock-preview"]')?.textContent).toBe('ok fail\n');
    // happy-dom may echo the hex or normalise it to rgb(); either is the program's colour.
    expect(host!.querySelector<HTMLElement>('[data-testid="dock-mini"]')!.style.backgroundColor).toMatch(
      /^(#101820|rgb\(16, 24, 32\))$/
    );
  });

  it('draws plain text when the runs do not describe every row', async () => {
    h.preview.set('p1', {
      lines: ['a'],
      screen: { cols: 80, rows: 2, lines: ['a', ''], runs: [[{ t: 'a', fg: 1 }]] } as never
    });
    render();
    await settle();
    expect(host!.querySelectorAll('[data-testid="dock-preview"] span')).toHaveLength(0);
    expect(host!.querySelector('[data-testid="dock-preview"]')?.textContent).toBe('a\n');
  });

  it('falls back to the plain tail when the screen does not match its own geometry', async () => {
    h.preview.set('p1', { lines: ['x'], screen: { cols: 80, rows: 24, lines: ['x'] } });
    render();
    await settle();
    expect(host!.querySelector('[data-testid="dock-mini"]')).toBeNull();
    expect(host!.querySelector('[data-testid="dock-preview"]')?.textContent).toBe('x');
  });

  it('collapsed rail shows no preview and does not poll', async () => {
    h.preview.set('p1', { lines: ['x'] });
    render({ collapsed: true });
    await settle();
    expect(host!.querySelector('[data-testid="dock-preview"]')).toBeNull();
    expect(h.watch).not.toHaveBeenCalled();
  });

  it('releases the watch when destroyed', async () => {
    render();
    await settle();
    unmount(mounted!);
    mounted = null;
    expect(h.release).toHaveBeenCalled();
  });

  it('draws a determinate progress bar', async () => {
    h.activity.set('p1', { state: 'working', progressState: 'normal', progress: 40 });
    render();
    await settle();
    const bar = host!.querySelector('[role="progressbar"]');
    expect(bar?.getAttribute('aria-valuenow')).toBe('40');
    expect((bar!.querySelector('.dock-progress-fill') as HTMLElement).style.width).toBe('40%');
  });

  // Attention (a question, a finished turn, a program's notification) is raised by
  // process-attention.ts for every terminal, docked or not — the card only renders.
  it('raises no attention itself', async () => {
    h.activity.set('p1', { state: 'needs-input', evidence: 'Do you want to proceed?' });
    h.notices.set('p1', { seq: 1, title: 'Build', body: 'Finished' });
    render();
    await settle();
    expect(h.request).not.toHaveBeenCalled();
  });
});

describe('DockCard identity and details', () => {
  const pty = {
    id: 'p2', name: 'claude', type: 'pty', state: 'running', daemonProcessId: 'd2',
    command: 'pwsh', startCwd: '/src/alpha/web',
    startRepo: { state: 'repo', root: '/src/alpha', mainRoot: '/src/alpha', branch: 'feat/alpha' }
  };

  afterEach(() => {
    vi.useRealTimers();
    document.querySelectorAll('[data-testid="dock-hover"]').forEach((n) => n.remove());
  });

  it('leads with the project, shows the branch, and marks the agent the daemon named', async () => {
    h.activity.set('d2', { state: 'working', agent: 'claude', title: '✳ Fix the dock' });
    render({ process: pty });
    await settle();
    const card = host!.querySelector('[data-testid="dock-card"]') as HTMLElement;
    expect(card.dataset.agent).toBe('claude');
    expect(card.dataset.leadKind).toBe('project');
    expect(host!.querySelector('.dock-name')?.textContent).toBe('alpha');
    expect(host!.querySelector('[data-testid="dock-branch"]')?.textContent).toBe('feat/alpha');
    expect(host!.querySelector('[data-testid="dock-mark"]')?.getAttribute('data-mark')).toBe('Cl');
    expect(card.querySelector<HTMLButtonElement>('.dock-open')!.getAttribute('aria-label')).toBe('Claude Code: alpha — working; claude, feat/alpha');
    // The native tooltip is gone; the hover card replaces it.
    expect(card.hasAttribute('title')).toBe(false);
  });

  it('is named by the words it shows, in the order it shows them', async () => {
    h.activity.set('d2', { state: 'working', agent: 'claude', title: '✳ Fix the dock' });
    render({ process: pty });
    await settle();
    const name = host!.querySelector('[aria-label^="Claude Code: "]')!.getAttribute('aria-label')!;
    let from = 0;
    for (const part of ['dock-lead', 'dock-state', 'dock-branch']) {
      const shown = host!.querySelector(`[data-testid="${part}"]`)!.textContent!.trim();
      const at = name.toLowerCase().indexOf(shown.toLowerCase(), from);
      expect(at, `"${shown}" is not in "${name}" after what is shown before it`).toBeGreaterThanOrEqual(0);
      from = at + shown.length;
    }
  });

  it('has its own controls beside the button that brings it back, never inside one', async () => {
    render({ process: pty, onShutdown: vi.fn(), menuItems: () => [] });
    await settle();
    const controls = [...host!.querySelectorAll('button')];
    expect(controls.length).toBeGreaterThan(1);
    expect(controls.filter((b) => b.parentElement!.closest('button, [role="button"]'))).toEqual([]);
  });

  it('opens the details after a short rest, keeps them while the pointer is on them, and never on a pass-over', async () => {
    vi.useFakeTimers();
    h.activity.set('d2', { state: 'needs-input', agent: 'claude', evidence: 'Allow edit?' });
    render({ process: pty, desktopName: 'Work' });
    await settle();
    const card = host!.querySelector('[data-testid="dock-card"]') as HTMLElement;
    const enter = (el: Element) => el.dispatchEvent(new PointerEvent('pointerenter', { pointerType: 'mouse' }));
    const leave = (el: Element) => el.dispatchEvent(new PointerEvent('pointerleave', { pointerType: 'mouse' }));

    enter(card);
    vi.advanceTimersByTime(100);
    leave(card);
    vi.advanceTimersByTime(1000);
    await settle();
    expect(document.querySelector('[data-testid="dock-hover"]')).toBeNull();

    enter(card);
    vi.advanceTimersByTime(500);
    await settle();
    const tip = document.querySelector('[data-testid="dock-hover"]') as HTMLElement;
    expect(tip).not.toBeNull();
    expect(tip.getAttribute('role')).toBe('tooltip');
    expect(card.querySelector<HTMLButtonElement>('.dock-open')!.getAttribute('aria-describedby')).toBe(tip.id);
    expect(tip.querySelector('[data-row="waiting"] .value')?.textContent).toBe('Allow edit?');
    expect(tip.querySelector('[data-row="desktop"] .value')?.textContent).toBe('Work');
    expect(tip.querySelector('[data-row="project"] .value')?.textContent).toBe('alpha · feat/alpha');
    // Nothing in it takes focus.
    expect(tip.querySelector('button, a, input, [tabindex]')).toBeNull();

    leave(card);
    vi.advanceTimersByTime(50);
    enter(tip);
    vi.advanceTimersByTime(1000);
    await settle();
    expect(document.querySelector('[data-testid="dock-hover"]')).not.toBeNull();

    // A press (the start of a drag) closes it at once.
    card.dispatchEvent(new PointerEvent('pointerdown', { pointerType: 'mouse', bubbles: true }));
    await settle();
    expect(document.querySelector('[data-testid="dock-hover"]')).toBeNull();
  });

  it('a card that appears under a still pointer opens nothing until the pointer moves on it', async () => {
    vi.useFakeTimers();
    const at = (type: string, x: number, y: number) => new PointerEvent(type, { pointerType: 'mouse', clientX: x, clientY: y, bubbles: type !== 'pointerenter' });
    const tip = () => document.querySelector('[data-testid="dock-hover"]');
    render({ process: pty, desktopName: 'Work' });
    await settle();
    const card = host!.querySelector('[data-testid="dock-card"]') as HTMLElement;

    // Docked by a press at 40,40; the card is drawn there and the browser reports an enter at the same place.
    window.dispatchEvent(at('pointermove', 40.4, 40.6));
    card.dispatchEvent(at('pointerenter', 40, 40));
    vi.advanceTimersByTime(2000);
    await settle();
    expect(tip()).toBeNull();

    card.dispatchEvent(at('pointermove', 44, 40));
    vi.advanceTimersByTime(500);
    await settle();
    expect(tip()).not.toBeNull();
  });
});
