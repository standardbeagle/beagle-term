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

vi.mock('$lib/stores/messages', async (importOriginal) => ({
  ...(await importOriginal<typeof import('$lib/stores/messages')>()),
  on: () => () => {},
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
const activity = vi.hoisted(() => ({ of: new Map<string, unknown>() }));
vi.mock('$lib/stores/process-activity.svelte', () => ({
  processActivity: { get: (id: string) => activity.of.get(id), notification: () => undefined, nameOf: () => undefined, placeOf: () => undefined, statusCell: () => undefined }
}));
vi.mock('$lib/stores/process-preview.svelte', () => ({
  processPreview: { get: () => undefined, watch: () => () => {} }
}));
vi.mock('$lib/stores/attention.svelte', () => ({ attentionStore: { request: vi.fn(), clear: vi.fn() } }));
// The one Close (process-close.ts, its own tests) — here only that Delete asks it, and what a "no" leaves.
const endProcess = vi.hoisted(() => vi.fn((..._a: unknown[]) => false));
vi.mock('$lib/stores/process-close', () => ({ endProcess }));
vi.mock('$lib/stores/interruptions.svelte', () => ({
  interruptions: { forOwner: () => undefined, setLostSessionSettler: () => {}, reasonFor: () => undefined, restartCasualtiesFor: () => [] }
}));
// What the terminal asks comes forward with it (terminal-marks.test.ts); here only that the press asks for it.
const revealAskOf = vi.hoisted(() => vi.fn());
vi.mock('$lib/stores/terminal-marks', async (importOriginal) => ({
  ...(await importOriginal<typeof import('$lib/stores/terminal-marks')>()), revealAskOf
}));

import { mount, unmount, flushSync, tick } from 'svelte';
import DockSidebar from './DockSidebar.svelte';
import { dockStore } from '$lib/stores/dock.svelte';
import type { Desktop, DesktopProcess } from '$lib/types/desktop';

const proc = (id: string): DesktopProcess => ({
  id, daemonProcessId: `dp-${id}`, type: 'pty', name: id, command: id, state: 'backgrounded', startedAt: '2026-01-01T00:00:00Z'
} as DesktopProcess);

const desktop: Desktop = {
  id: 'd1', name: 'Desktop 1', processes: [proc('a'), proc('b'), proc('c')], foregroundProcessId: null,
  outputStream: [], createdAt: '2026-01-01T00:00:00Z'
};

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
const onForeground = vi.fn();
const onLeave = vi.fn();

function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(DockSidebar, { target: host, props: { desktop, onForeground, onLeave } });
  flushSync();
  return host;
}

async function settle() {
  for (let i = 0; i < 4; i++) {
    await tick();
    await Promise.resolve();
  }
}

/** A card's own button: what holds the keyboard. */
const card = (id: string) => host!.querySelector<HTMLElement>(`.dock-card[data-process-id="${id}"] > .dock-open`)!;
function press(key: string) {
  (document.activeElement as HTMLElement).dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
}

beforeEach(() => {
  dockStore.cleanup();
  activity.of.clear();
  for (const p of desktop.processes) dockStore.dock('d1', p.id);
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  dockStore.cleanup();
  onForeground.mockClear();
  onLeave.mockClear();
  vi.unstubAllGlobals();
});

describe('DockSidebar — the dock key context', () => {
  it('Ctrl+Shift+F\'s request focuses the asked card, and only it is the tab stop', async () => {
    render();
    expect(dockStore.requestFocus('d1', 'c')).toBe(true);
    await settle();
    expect(document.activeElement).toBe(card('c'));
    expect(card('c').tabIndex).toBe(0);
    expect(card('a').tabIndex).toBe(-1);
    expect(card('b').tabIndex).toBe(-1);
    // Screen readers are told the keys.
    expect(card('c').getAttribute('aria-describedby')).toContain('dock-keys-d1');
  });

  it('a press on a card gives its button the keyboard', async () => {
    render();
    await settle();
    // What the browser focuses for a press on the card's words: the nearest element that can take it.
    card('b').closest<HTMLElement>('.dock-card')!.focus();
    await settle();
    expect(document.activeElement).toBe(card('b'));
    expect(card('b').tabIndex).toBe(0);
    press('ArrowDown');
    await settle();
    expect(document.activeElement).toBe(card('c'));
  });

  it('arrows, Home and End walk the cards', async () => {
    render();
    dockStore.requestFocus('d1', 'c');
    await settle();
    press('ArrowUp');
    await settle();
    expect(document.activeElement).toBe(card('b'));
    press('Home');
    await settle();
    expect(document.activeElement).toBe(card('a'));
    press('ArrowLeft');
    await settle();
    expect(document.activeElement).toBe(card('a'));
    press('End');
    await settle();
    expect(document.activeElement).toBe(card('c'));
    press('ArrowRight');
    await settle();
    expect(document.activeElement).toBe(card('c'));
    expect(card('c').tabIndex).toBe(0);
  });

  it('Enter undocks the selected card through the click path', async () => {
    render();
    dockStore.requestFocus('d1', 'a');
    await settle();
    press('ArrowDown');
    await settle();
    press('Enter');
    await settle();
    expect(onForeground).toHaveBeenCalledWith('b');
    expect(dockStore.isDocked('d1', 'b')).toBe(false);
    expect(dockStore.dockedFor('d1')).toEqual(['a', 'c']);
    // And what that terminal asks opens beside it.
    expect(revealAskOf).toHaveBeenCalledWith(['dp-b']);
  });

  it('Delete closes through the one Close, and a declined one keeps the keyboard on the card', async () => {
    render();
    dockStore.requestFocus('d1', 'b');
    await settle();
    press('Delete');
    await settle();
    expect(endProcess).toHaveBeenCalledWith('d1', 'b');
    expect(dockStore.isDocked('d1', 'b')).toBe(true);
    expect(document.activeElement).toBe(card('b'));
  });

  it('Esc hands the keyboard back', async () => {
    render();
    dockStore.requestFocus('d1', 'a');
    await settle();
    press('Escape');
    expect(onLeave).toHaveBeenCalledTimes(1);
  });

  it('ignores a request for another desktop\'s dock', async () => {
    render();
    const before = document.activeElement;
    dockStore.dock('d2', 'x');
    dockStore.requestFocus('d2', 'x');
    await settle();
    expect(document.activeElement).toBe(before);
  });
});

/** "When I click on some of the items they reorder in the list": a card leaves by a click, and nothing else moves. */
describe('DockSidebar — the order of the cards', () => {
  const cards = () => [...host!.querySelectorAll<HTMLElement>('.dock-card')].map((e) => e.dataset.processId);

  it('is the stored one, whatever a terminal is doing', () => {
    activity.of.set('dp-b', { state: 'working', agent: 'claude' });
    activity.of.set('dp-c', { state: 'needs-input', agent: 'claude' });
    render();
    expect(cards()).toEqual(['a', 'b', 'c']);
    // Marked where it is.
    expect(host!.querySelector<HTMLElement>('.dock-card[data-process-id="c"] .state-ring')!.dataset.state).toBe('needs-input');
  });

  for (const [id, state] of [['a', 'idle'], ['b', 'working'], ['c', 'needs-input']] as const) {
    it(`a click on the one that is ${state} takes its card and moves no other`, async () => {
      activity.of.set(`dp-${id}`, { state, agent: 'claude' });
      render();
      const before = cards();
      card(id).click();
      await settle();
      expect(cards()).toEqual(before.filter((x) => x !== id));
      expect(cards()).toEqual(['a', 'b', 'c'].filter((x) => x !== id));
    });
  }
});
