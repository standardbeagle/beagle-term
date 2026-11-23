// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * The "Open desktops" tree mounted over the REAL stores and the real rail graph, fed the way the
 * app is fed (`desktop:restored`): the roles and names (§5.3), the keys (§5.1) and an axe pass
 * with children on screen.
 */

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
import axe from 'axe-core';
import DesktopTree from './DesktopTree.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { railStore } from '$lib/stores/rail.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
let onFocusWork: ReturnType<typeof vi.fn>;
let onRenameRequest: ReturnType<typeof vi.fn>;

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function sent(type: string): Record<string, unknown>[] {
  return mockSend.mock.calls.filter(([t]) => t === type).map(([, p]) => p as Record<string, unknown>);
}

const proc = (id: string, name: string) => ({
  id, name, type: 'powershell', state: 'running', isForeground: false, sourceKind: 'local'
});

/** Two attached desktops: A (active) and B, two shells each. */
function restore() {
  emit('desktop:restored', {
    desktops: [
      { id: 'dA', name: 'Alpha', sortOrder: 0, isActive: true, foregroundProcessId: 'pA1',
        processes: [proc('pA1', 'build'), proc('pA2', 'logs')], attachments: [] },
      { id: 'dB', name: 'Beta', sortOrder: 1, isActive: false, foregroundProcessId: 'pB1',
        processes: [proc('pB1', 'server'), proc('pB2', 'worker')], attachments: [] }
    ]
  });
  flushSync();
}

async function render(props: Record<string, unknown> = {}) {
  host = document.createElement('div');
  document.body.appendChild(host);
  onFocusWork = vi.fn();
  onRenameRequest = vi.fn();
  mounted = mount(DesktopTree, {
    target: host,
    props: {
      collapsed: false,
      renamingDesktopId: null,
      onRenameRequest,
      onDesktopMenu: vi.fn(),
      onFocusWork,
      ...props
    }
  } as never) as Record<string, unknown>;
  await settle();
  return host;
}

async function settle() {
  for (let i = 0; i < 3; i++) {
    flushSync();
    await tick();
    await Promise.resolve();
  }
}

const tree = () => host!.querySelector<HTMLElement>('[role="tree"]')!;
const row = (key: string) => host!.querySelector<HTMLElement>(`[data-row-key="${key}"]`)!;
const visibleKeys = () => [...host!.querySelectorAll<HTMLElement>('[data-row-key]')].map((e) => e.dataset.rowKey);

async function press(key: string, init: KeyboardEventInit = {}, target?: HTMLElement) {
  const el = target ?? (document.activeElement as HTMLElement);
  el.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...init }));
  await settle();
}

beforeEach(() => {
  desktopStore.cleanup();
  desktopStore.initialize();
  restore();
  railStore.reset();
  mockSend.mockClear();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  railStore.reset();
  mockSend.mockReset();
});

describe('the Open desktops tree (spec §5.3)', () => {
  it('is a tree of level-1 desktop rows, one tab stop on the open desktop, and .tab only on desktops', async () => {
    await render();
    expect(tree().getAttribute('aria-label')).toBe('Open desktops');
    expect(tree().classList).toContain('tab-bar');
    const tabs = host!.querySelectorAll('.tab-bar .tab');
    expect(tabs.length).toBe(2);
    expect(row('desktop:dA').getAttribute('aria-level')).toBe('1');
    expect(row('desktop:dA').getAttribute('aria-selected')).toBe('true');
    expect(row('desktop:dA').getAttribute('tabindex')).toBe('0');
    expect(row('desktop:dB').getAttribute('tabindex')).toBe('-1');
    expect(row('desktop:dA').getAttribute('aria-expanded')).toBe('false');
  });

  it('expanding shows level-2 children in a group the desktop owns, never as .tab', async () => {
    await render();
    railStore.setExpanded('dA', true);
    await settle();
    expect(visibleKeys()).toEqual(['desktop:dA', 'process:pA1', 'process:pA2', 'desktop:dB']);
    const group = host!.querySelector<HTMLElement>('[role="group"]')!;
    expect(row('desktop:dA').getAttribute('aria-owns')).toBe(group.id);
    expect(row('process:pA1').getAttribute('aria-level')).toBe('2');
    expect(row('process:pA1').getAttribute('aria-label')).toMatch(/^build, shell.*Enter to open\.$/);
    expect(host!.querySelectorAll('.tab-bar .tab').length).toBe(2);
  });

  it('a collapsed rail shows no children even for an expanded desktop', async () => {
    railStore.setExpanded('dA', true);
    await render({ collapsed: true });
    expect(visibleKeys()).toEqual(['desktop:dA', 'desktop:dB']);
    expect(row('desktop:dA').hasAttribute('aria-expanded')).toBe(false);
  });

  it('passes axe with children on screen', async () => {
    railStore.setExpanded('dA', true);
    railStore.setExpanded('dB', true);
    await render();
    const result = await axe.run(host!, {
      rules: { 'color-contrast': { enabled: false }, region: { enabled: false } }
    });
    expect(result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(' ')}`)).toEqual([]);
  });
});

describe('the rail keys (spec §5.1)', () => {
  it('arrows walk the visible rows; Right expands then enters, Left returns to the desktop', async () => {
    await render();
    row('desktop:dA').focus();
    await press('ArrowRight');
    expect(railStore.isExpanded('dA')).toBe(true);
    await press('ArrowRight');
    expect(document.activeElement).toBe(row('process:pA1'));
    expect(row('process:pA1').getAttribute('tabindex')).toBe('0');
    await press('ArrowDown');
    expect(document.activeElement).toBe(row('process:pA2'));
    await press('ArrowDown');
    expect(document.activeElement).toBe(row('desktop:dB'));
    await press('ArrowUp');
    await press('ArrowLeft');
    expect(document.activeElement).toBe(row('desktop:dA'));
    await press('ArrowLeft');
    expect(railStore.isExpanded('dA')).toBe(false);
    await press('End');
    expect(document.activeElement).toBe(row('desktop:dB'));
    await press('Home');
    expect(document.activeElement).toBe(row('desktop:dA'));
  });

  it('Enter opens a desktop and sends focus to the work surface; Ctrl+Enter opens and stays', async () => {
    await render();
    row('desktop:dB').focus();
    await press('Enter', { ctrlKey: true });
    expect(desktopStore.activeDesktopId).toBe('dB');
    expect(onFocusWork).not.toHaveBeenCalled();
    row('desktop:dA').focus();
    await press('Enter');
    expect(desktopStore.activeDesktopId).toBe('dA');
    expect(onFocusWork).toHaveBeenCalledTimes(1);
  });

  it('Enter on a child opens its desktop and foregrounds that process', async () => {
    railStore.setExpanded('dB', true);
    await render();
    row('process:pB2').focus();
    await press('Enter');
    expect(desktopStore.activeDesktopId).toBe('dB');
    expect(desktopStore.desktops.find((d) => d.id === 'dB')?.foregroundProcessId).toBe('pB2');
    expect(onFocusWork).toHaveBeenCalledTimes(1);
  });

  it('Rule 1: Ctrl+W on a child closes nothing, and says so once', async () => {
    railStore.setExpanded('dA', true);
    await render();
    row('process:pA2').focus();
    await press('w', { ctrlKey: true });
    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['dA', 'dB']);
    expect(sent('desktop:close')).toEqual([]);
    expect(railStore.toast?.kind).toBe('notice');
    expect(railStore.toast?.text).toMatch(/^Ctrl\+W closes a desktop/);
    railStore.dismissToast();
    await press('w', { ctrlKey: true });
    expect(railStore.toast).toBeNull();
  });

  it('Rule 1: Ctrl+W on a background desktop row closes that desktop, not the active one', async () => {
    await render();
    row('desktop:dB').focus();
    await press('w', { ctrlKey: true });
    expect(sent('desktop:close').map((p) => p.id)).toEqual(['dB']);
    expect(desktopStore.activeDesktopId).toBe('dA');
    // Focus recovery: the closed row's focus lands on the surviving desktop.
    await settle();
    expect(railStore.focusedKey).toBe('desktop:dA');
    // The close toast names it and offers Undo (§4.3).
    expect(railStore.toast?.kind).toBe('close');
    expect(railStore.toast?.text).toMatch(/^Closed "Beta"/);
  });

  it('Ctrl+arrows on a row are consumed and do nothing', async () => {
    await render();
    row('desktop:dA').focus();
    const e = new KeyboardEvent('keydown', { key: 'ArrowDown', ctrlKey: true, bubbles: true, cancelable: true });
    row('desktop:dA').dispatchEvent(e);
    await settle();
    expect(e.defaultPrevented).toBe(true);
    expect(desktopStore.activeDesktopId).toBe('dA');
    expect(document.activeElement).toBe(row('desktop:dA'));
  });

  it('F2 asks to rename the focused desktop; F2 on a child does nothing', async () => {
    railStore.setExpanded('dA', true);
    await render();
    row('process:pA1').focus();
    await press('F2');
    expect(onRenameRequest).not.toHaveBeenCalled();
    row('desktop:dB').focus();
    await press('F2');
    expect(onRenameRequest).toHaveBeenCalledWith('dB');
  });

  it('Rule 2: keys inside the rename field edit text and never reach the rail', async () => {
    await render({ renamingDesktopId: 'dB' });
    const input = host!.querySelector<HTMLInputElement>('.tab-rename-input')!;
    expect(input).toBeTruthy();
    const e = new KeyboardEvent('keydown', { key: 'Delete', bubbles: true, cancelable: true });
    input.dispatchEvent(e);
    await settle();
    expect(e.defaultPrevented).toBe(false);
    expect(sent('desktop:close')).toEqual([]);
    // Esc ends the rename and puts the keyboard back on the row, not on <body>.
    input.focus();
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    await settle();
    expect(host!.querySelector('.tab-rename-input')).toBeNull();
    expect(document.activeElement).toBe(row('desktop:dB'));
  });
});
