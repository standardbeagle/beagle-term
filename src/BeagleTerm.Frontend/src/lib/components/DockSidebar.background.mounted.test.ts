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

// "When a process goes back to the cli flow the background column drops back in": the Background
// column was drawn only while it held something, and a terminal put back into the main panel read as
// Unplaced for a moment, so the column (and with it the whole dock) appeared and went, reflowing the
// desktop. Now what any column holds never changes which columns are drawn or how wide.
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
vi.mock('$lib/stores/rpc', async (importOriginal) => ({
  ...(await importOriginal<typeof import('$lib/stores/rpc')>()),
  request: () => new Promise(() => {}),
  tryRequest: () => new Promise(() => {})
}));
vi.mock('$lib/stores/overlay-manager.svelte', () => ({ getOverlayManager: () => undefined }));
vi.mock('$lib/stores/process-activity.svelte', () => ({
  processActivity: { get: () => undefined, notification: () => undefined }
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

/** Every column drawn, in order: which, how wide, and whether it is drawn at all. */
function layout() {
  const aside = host!.querySelector<HTMLElement>('[data-testid="dock-sidebar"]')!;
  return {
    dockShown: !aside.classList.contains('hidden'),
    columns: [...host!.querySelectorAll<HTMLElement>('.dock-column')].map((c) => ({
      id: c.dataset.columnId ?? c.dataset.testid,
      width: c.style.width,
      drawn: !c.classList.contains('hidden-section'),
      mode: c.dataset.mode ?? null
    }))
  };
}

beforeEach(() => {
  dockStore.cleanup();
  bus.handlers.clear();
  dockStore.dock('d1', 'a');
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  dockStore.cleanup();
});

function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(DockSidebar, { target: host, props: { desktop, onForeground: () => {}, onLeave: () => {} } });
  flushSync();
}

describe('DockSidebar — the Background column is the user\'s, not the work\'s', () => {
  it('a terminal flipping between the CLI flow and full screen leaves the columns and their widths alone', async () => {
    render();
    await settle();
    const before = layout();
    expect(before.dockShown).toBe(true);
    expect(before.columns.at(-1)).toMatchObject({ id: 'dock-background', drawn: true, mode: 'collapsed', width: '40px' });

    // Background work appearing and going, as a terminal leaves full screen for the CLI flow and back.
    for (const processes of [[running('bg1')], [], [running('bg1'), running('bg2')], []]) {
      emit('background:list', { processes });
      await settle();
      expect(layout()).toEqual(before);
    }
  });

  it('the strip counts what it holds; expanded it keeps one fixed width whatever arrives', async () => {
    render();
    emit('background:list', { processes: [running('bg1'), running('bg2')] });
    await settle();
    expect(host!.querySelector('[data-testid="dock-background-badge"]')?.textContent).toBe('2');

    (host!.querySelector('[data-testid="dock-background-expand"]') as HTMLElement).click();
    await settle();
    const shown = layout();
    expect(shown.columns.at(-1)).toMatchObject({ mode: 'shown', drawn: true, width: `${dockStore.width}px` });
    for (const processes of [[], [running('bg3')], []]) {
      emit('background:list', { processes });
      await settle();
      expect(layout()).toEqual(shown);
    }

    (host!.querySelector('[data-testid="dock-background-hide"]') as HTMLElement).click();
    await settle();
    const hidden = layout();
    expect(hidden.columns.at(-1)).toMatchObject({ mode: 'hidden', drawn: false });
    emit('background:list', { processes: [running('bg4')] });
    await settle();
    expect(layout()).toEqual(hidden);
    expect(dockStore.backgroundItems).toBe(1);
  });
});
