// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Force Svelte's client build and its client reactivity (the server build's SvelteMap/SvelteSet
// notify nobody, so the graph and the tree would never update).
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

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));

import { mount, unmount, tick, flushSync } from 'svelte';
import { watchSlides } from '../../../test-setup/row-slides';
import DesktopTree from './DesktopTree.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { railStore } from '$lib/stores/rail.svelte';

/**
 * The list of desktops is a new array with every change to any of them. One that gains or loses a row
 * shifts those under it: they are laid out anew, they did not move.
 */
const proc = (id: string, i: number) => ({
  id, name: id, state: 'running', isForeground: false, sourceKind: 'local',
  ...(i === 0 ? { type: 'powershell' } : { type: 'pty', command: id, args: [], daemonProcessId: `dp-${id}`, daemonInstanceId: 'i1' })
});
const desktop = (id: string, sortOrder: number, processes: string[]) => ({
  id, name: id, sortOrder, isActive: id === 'dA', foregroundProcessId: processes[0], processes: processes.map(proc), attachments: []
});

let host: HTMLElement;
let mounted: Record<string, unknown>;
let slides: ReturnType<typeof watchSlides>;

const block = (id: string) => host.querySelector<HTMLElement>(`[data-desktop-block="${id}"]`)!;
const rowsIn = (el: HTMLElement) => el.querySelectorAll('[data-row-key]').length;
const drawn = () => [...host.querySelectorAll<HTMLElement>('[data-desktop-block]')].map((el) => el.dataset.desktopBlock);

async function settle() {
  for (let i = 0; i < 3; i++) {
    flushSync();
    await tick();
    await Promise.resolve();
  }
}

beforeEach(async () => {
  desktopStore.cleanup();
  desktopStore.initialize();
  railStore.reset();
  const desktops = [desktop('dA', 0, ['a1', 'a2']), desktop('dB', 1, ['b1']), desktop('dC', 2, ['c1'])];
  for (const h of [...(handlers.get('desktop:restored') ?? [])]) h({ desktops });
  railStore.setExpanded('dA', true);
  host = document.createElement('div');
  document.body.appendChild(host);
  slides = watchSlides('[data-desktop-block]', (el) => el.dataset.desktopBlock!, (el) => 20 * rowsIn(el));
  mounted = mount(DesktopTree, {
    target: host,
    props: { collapsed: false, renamingDesktopId: null, onRenameRequest: vi.fn(), onDesktopMenu: vi.fn(), onFocusWork: vi.fn() }
  } as never) as Record<string, unknown>;
  await settle();
  slides.clear();
});

afterEach(() => {
  void unmount(mounted);
  host.remove();
  slides.restore();
  railStore.reset();
  desktopStore.cleanup();
  mockSend.mockReset();
});

describe('DesktopTree: what slides', () => {
  it('nothing, when a desktop lost a row and the order is the same', async () => {
    const before = rowsIn(block('dA'));
    desktopStore.removeProcess('dA', 'a2');
    await settle();
    expect(rowsIn(block('dA'))).toBe(before - 1);
    expect(drawn()).toEqual(['dA', 'dB', 'dC']);
    expect(slides.slid).toEqual({});
  });

  it('every desktop whose place changed with the order, at its own size', async () => {
    desktopStore.reorderDesktops(2, 0);
    await settle();
    expect(drawn()).toEqual(['dC', 'dA', 'dB']);
    expect(Object.keys(slides.slid).sort()).toEqual(['dA', 'dB', 'dC']);
    for (const frames of Object.values(slides.slid)) expect(frames).not.toContain('scale');
  });

  it('the others, while one is dragged past them', async () => {
    const pointer = (type: string, y: number) =>
      new PointerEvent(type, { bubbles: true, cancelable: true, pointerId: 1, button: 0, clientX: 10, clientY: y });
    host.querySelector('[data-row-key="desktop:dC"]')!.dispatchEvent(pointer('pointerdown', 90));
    // happy-dom's offsets are all 0, so any way up or down lands it elsewhere than last or first.
    for (const y of [70, 40, 5, -40]) window.dispatchEvent(pointer('pointermove', y));
    await settle();
    expect(drawn()).not.toEqual(['dA', 'dB', 'dC']);
    expect(Object.keys(slides.slid)).toContain('dB');
    for (const frames of Object.values(slides.slid)) expect(frames).not.toContain('scale');
    window.dispatchEvent(pointer('pointercancel', -40));
  });
});
