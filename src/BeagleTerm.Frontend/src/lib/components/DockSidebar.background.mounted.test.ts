// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL dock rail and cards; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

// "When a process goes back to the cli flow the background column drops back in": a terminal put back into the main
// panel read as background work for a moment, and the dock reflowed for it. Background work is now items among the docked
// terminals, drawn once it has stayed; none of it changes which columns the user has, or how wide.
const bus = vi.hoisted(() => ({ handlers: new Map<string, Set<(p: unknown) => void>>() }));
vi.mock('$lib/stores/messages', async (importOriginal) => ({
  ...(await importOriginal<typeof import('$lib/stores/messages')>()),
  on: (type: string, h: (p: unknown) => void) => {
    if (!bus.handlers.has(type)) bus.handlers.set(type, new Set());
    bus.handlers.get(type)!.add(h);
    return () => bus.handlers.get(type)?.delete(h);
  },
  send: vi.fn(),
  onConnectionChange: () => () => {},
  discardQueued: vi.fn()
}));
// The host's answer about what kind of work a command is; until a test gives one, none comes.
const described = vi.hoisted(() => ({ kind: null as Record<string, unknown> | null }));
vi.mock('$lib/stores/rpc', async (importOriginal) => ({
  ...(await importOriginal<typeof import('$lib/stores/rpc')>()),
  request: () => new Promise(() => {}),
  tryRequest: (_type: string, payload: { items?: { key: string }[] }) => described.kind && payload.items
    ? Promise.resolve({ ok: true, value: { result: { kinds: Object.fromEntries(payload.items.map((i) => [i.key, described.kind])) } } })
    : new Promise(() => {})
}));
vi.mock('$lib/stores/overlay-manager.svelte', () => ({ getOverlayManager: () => undefined }));
const activity = vi.hoisted(() => ({ of: new Map<string, unknown>() }));
vi.mock('$lib/stores/process-activity.svelte', () => ({
  processActivity: { get: (id: string) => activity.of.get(id), notification: () => undefined, nameOf: () => undefined, placeOf: () => undefined, statusCell: () => undefined }
}));
vi.mock('$lib/stores/process-preview.svelte', () => ({
  processPreview: { get: () => undefined, watch: () => () => {} }
}));
vi.mock('$lib/stores/attention.svelte', () => ({ attentionStore: { request: vi.fn(), clear: vi.fn() } }));
vi.mock('$lib/stores/process-close', () => ({ endProcess: vi.fn(() => false) }));
vi.mock('$lib/stores/interruptions.svelte', () => ({
  interruptions: { forOwner: () => undefined, setLostSessionSettler: () => {}, reasonFor: () => undefined, restartCasualtiesFor: () => [] }
}));

import { mount, unmount, flushSync, tick } from 'svelte';
import DockSidebar from './DockSidebar.svelte';
import { dockStore } from '$lib/stores/dock.svelte';
import { dockWork, WORK_SETTLE_MS } from '$lib/stores/dock-work.svelte';
import { backgroundCommands } from '$lib/stores/background-commands.svelte';
import { workKinds } from '$lib/stores/work-kinds.svelte';
import { unplacedStore } from '$lib/stores/unplaced.svelte';
import type { Desktop, DesktopProcess } from '$lib/types/desktop';

const desktop: Desktop = {
  id: 'd1', name: 'Desktop 1',
  processes: [{ id: 'a', type: 'pty', name: 'a', command: 'a', state: 'backgrounded', startedAt: '2026-01-01T00:00:00Z' } as DesktopProcess],
  foregroundProcessId: null, outputStream: [], createdAt: '2026-01-01T00:00:00Z'
};

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

async function settle() {
  for (let i = 0; i < 4; i++) {
    await tick();
    await Promise.resolve();
  }
  flushSync();
}

function emit(type: string, payload: unknown) {
  for (const h of bus.handlers.get(type) ?? []) h(payload);
}

const running = (id: string) => ({
  id, executionId: `e-${id}`, command: 'htop', sessionId: 's1', startTime: '2026-01-01T00:00:00Z',
  isRunning: true, wasCancelled: false, outputCount: 0
});

/** Every column drawn, in order: which, how wide, and how much background work is in it. */
function layout() {
  const aside = host!.querySelector<HTMLElement>('[data-testid="dock-sidebar"]')!;
  return {
    dockShown: !aside.classList.contains('hidden'),
    columns: [...host!.querySelectorAll<HTMLElement>('.dock-column')].map((c) => ({
      id: c.dataset.columnId ?? c.dataset.testid,
      width: c.style.width,
      items: c.querySelectorAll('[data-testid="dock-work-item"]').length
    }))
  };
}

beforeEach(() => {
  dockStore.cleanup();
  dockWork.reset();
  backgroundCommands.reset();
  workKinds.reset();
  described.kind = null;
  bus.handlers.clear();
  activity.of.clear();
  dockStore.dock('d1', 'a');
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  dockStore.cleanup();
});

function render(shown: Desktop = desktop) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(DockSidebar, { target: host, props: { desktop: shown, onForeground: () => {}, onLeave: () => {} } });
  flushSync();
}

describe('DockSidebar — background work among the docked terminals', () => {
  const items = () => [...host!.querySelectorAll<HTMLElement>('[data-testid="dock-work-item"]')];
  const work = async (...processes: ReturnType<typeof running>[]) => {
    emit('background:list', { processes });
    await settle();
  };
  const pass = async (ms: number) => {
    await vi.advanceTimersByTimeAsync(ms);
    await settle();
  };
  beforeEach(() => void vi.useFakeTimers());
  afterEach(() => void vi.useRealTimers());

  it('a command that is background work for a moment never moves the dock', async () => {
    render();
    await settle();
    const before = layout();
    expect(before.dockShown).toBe(true);
    for (let i = 0; i < 4; i++) {
      await work(running('bg1'));
      await pass(WORK_SETTLE_MS - 500);
      expect(layout()).toEqual(before);
      await work();
      await pass(200);
      expect(layout()).toEqual(before);
    }
  });

  it('work that stays is an item, the docked terminal keeps its column, and it goes when it is over', async () => {
    render();
    await settle();
    const main = layout().columns[0];
    await work(running('bg1'), running('bg2'));
    await pass(WORK_SETTLE_MS);
    expect(items().map((e) => e.dataset.processId)).toEqual(['command:bg1', 'command:bg2']);
    expect(layout().columns[0]).toMatchObject({ id: main.id, width: main.width });
    expect(host!.querySelector('[data-testid="dock-background"]')).toBeNull();
    await work();
    expect(items()).toEqual([]);
    expect(layout().columns).toEqual([main]);
  });

  it('a failed command stays, before what runs, and says how it ended', async () => {
    render();
    await work(running('bg1'), running('bg2'));
    await pass(WORK_SETTLE_MS);
    emit('background:completed', { processId: 'bg2', exitCode: 1, cancelled: false });
    await settle();
    expect(items().map((e) => [e.dataset.processId, e.dataset.state])).toEqual([['command:bg2', 'failed'], ['command:bg1', 'running']]);
  });

  it('an agent that needs the user is first, the failed run right after it, then the rest', async () => {
    // A mini, so it shares the terminals' column: icons have their own.
    described.kind = { kind: 'monitor', view: 'mini', commandKey: 'htop' };
    activity.of.set('dp-asks', { state: 'needs-input', agent: 'claude' });
    dockStore.dock('d1', 'asks');
    render({ ...desktop, processes: [...desktop.processes, { ...desktop.processes[0], id: 'asks', daemonProcessId: 'dp-asks' }] });
    await work(running('bg1'), running('bg2'));
    await pass(WORK_SETTLE_MS);
    emit('background:completed', { processId: 'bg2', exitCode: 1, cancelled: false });
    await settle();
    const cards = () => [...host!.querySelectorAll<HTMLElement>('.dock-card')].map((e) => e.dataset.processId);
    expect(cards()).toEqual(['asks', 'command:bg2', 'a', 'command:bg1']);
  });

  it('a waiting terminal shown nowhere says what it asks when pointed at', async () => {
    const hosts = vi.spyOn(unplacedStore, 'hosts', 'get').mockReturnValue([{ key: 'local', uri: null, label: null, processes: [{
      processId: 'dp-asks', sessionManagerId: 'sm1', command: 'claude', name: 'claude', usePty: true, agent: 'claude',
      state: 'needs-input', evidence: 'Trust this folder?', startedAt: '2026-01-01T00:00:00Z'
    }] }]);
    try {
      render();
      await pass(WORK_SETTLE_MS);
      items()[0].dispatchEvent(new PointerEvent('pointerenter'));
      await pass(1000);
      const card = document.querySelector('[data-testid="dock-hover"]')?.textContent;
      expect(card).toContain('needs you');
      expect(card).toContain('Trust this folder?');
    } finally {
      hosts.mockRestore();
    }
  });

  it('pressing one opens its output beside the dock, and one press on the X closes it', async () => {
    render();
    await work(running('bg1'));
    await pass(WORK_SETTLE_MS);
    items()[0].click();
    await settle();
    const panel = document.querySelector<HTMLElement>('[data-testid="work-output"]');
    expect(panel).not.toBeNull();
    panel!.querySelector<HTMLElement>('[data-testid="work-output-close"]')!.click();
    await settle();
    expect(document.querySelector('[data-testid="work-output"]')).toBeNull();
    expect(items()).toHaveLength(1);
  });

  it('hidden, it is counted with what is hidden in the dock, and comes back with it', async () => {
    render();
    await work(running('bg1'), running('bg2'));
    await pass(WORK_SETTLE_MS);
    dockStore.setWorkHidden(true);
    await settle();
    expect(items()).toEqual([]);
    expect(dockStore.hiddenDocked.count).toBe(2);
    dockStore.showHidden('d1');
    await settle();
    expect(items()).toHaveLength(2);
    expect(dockStore.hiddenDocked.count).toBe(0);
  });
});

describe('DockSidebar — one column, one bar', () => {
  it('folds the column’s head into the dock’s bar, and gives each its own with two', async () => {
    render();
    await settle();
    const heads = () => host!.querySelectorAll('[data-testid="dock-column"] .dock-column-head').length;
    const bar = () => host!.querySelector<HTMLElement>('[data-testid="dock-bar"]')!;
    expect(heads()).toBe(0);
    expect(bar().textContent).toContain('Preview');
    (bar().querySelector('[data-testid="dock-view-menu"]') as HTMLElement).click();
    await settle();
    // Both menus' lines, in the one.
    for (const id of ['dock-view-icons', 'dock-column-add-compact', 'dock-column-menu-hide'])
      expect(document.querySelector(`[data-testid="${id}"]`), id).not.toBeNull();
    dockStore.addColumn('d1', 'compact');
    await settle();
    expect(heads()).toBe(2);
    expect(bar().textContent).toContain('Dock');
  });
});

// A docked terminal wore the first letters of its command where the same command in the background wears a drawing.
describe('DockSidebar — the kind of a docked terminal', () => {
  const pty = (id: string, command: string, args: string[] = []): DesktopProcess =>
    ({ id, daemonProcessId: `dp-${id}`, type: 'pty', name: command, command, args, state: 'backgrounded', startedAt: '2026-01-01T00:00:00Z' }) as DesktopProcess;
  const card = (id: string) => host!.querySelector<HTMLElement>(`[data-testid="dock-card"][data-process-id="${id}"]`)!;
  const glyph = (id: string) => card(id).querySelector<SVGElement>('[data-glyph]')?.dataset.glyph ?? null;

  for (const column of ['main', 'icons']) {
    it(`is drawn as its host says, in the ${column} column; an agent keeps its own mark`, async () => {
      described.kind = { kind: 'server', view: 'icon', commandKey: 'pnpm dev' };
      activity.of.set('dp-cc', { state: 'idle', agent: 'claude' });
      const processes = [pty('dev', 'pnpm', ['dev']), pty('cc', 'claude')];
      dockStore.applyDockColumns('d1', [{ id: 'main', type: 'preview' }, { id: 'icons', type: 'compact' }]);
      for (const p of processes) dockStore.dock('d1', p.id, { column });
      render({ ...desktop, processes });
      await settle();
      expect(card('dev').dataset.view === 'compact').toBe(column === 'icons');
      expect(glyph('dev')).toBe('server');
      expect(glyph('cc')).toBeNull();
      expect(card('cc').querySelector<HTMLElement>('[data-testid="dock-mark"]')!.dataset.agent).toBe('claude');
    });
  }

  it('is a plain command until the host has said', async () => {
    dockStore.dock('d1', 'dev');
    render({ ...desktop, processes: [pty('dev', 'pnpm', ['dev'])] });
    await settle();
    expect(glyph('dev')).toBe('command');
  });
});
