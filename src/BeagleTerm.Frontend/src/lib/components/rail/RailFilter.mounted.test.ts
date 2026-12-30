// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * The rail filter mounted in the real sidebar over the real stores (spec v11 §5.2, §4.4): the
 * pinned button, the field and its keys (Rule 2: only Esc, Enter and ↓ are the rail's), the
 * results and the no-match state.
 */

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
import DesktopSidebar from '../DesktopSidebar.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { railStore } from '$lib/stores/rail.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
let onFocusWork: ReturnType<typeof vi.fn>;
let onLeaveRail: ReturnType<typeof vi.fn>;
let onGoto: ReturnType<typeof vi.fn>;

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

const proc = (id: string, name: string) => ({
  id, name, type: 'powershell', state: 'running', isForeground: false, sourceKind: 'local'
});
const terminal = (id: string, name: string) => ({
  ...proc(id, name), type: 'pty', command: name, args: [], daemonProcessId: `dp-${id}`, daemonInstanceId: 'i1'
});

function restore() {
  emit('desktop:restored', {
    desktops: [
      { id: 'dA', name: 'Alpha', sortOrder: 0, isActive: true, foregroundProcessId: 'pA1',
        processes: [proc('pA1', 'build'), terminal('pA2', 'logs')], attachments: [] },
      { id: 'dB', name: 'Beta', sortOrder: 1, isActive: false, foregroundProcessId: 'pB1',
        processes: [proc('pB1', 'server'), terminal('pB2', 'build-watch')], attachments: [] }
    ]
  });
  flushSync();
}

async function settle() {
  for (let i = 0; i < 3; i++) {
    flushSync();
    await tick();
    await Promise.resolve();
  }
}

async function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  onFocusWork = vi.fn();
  onLeaveRail = vi.fn();
  onGoto = vi.fn();
  mounted = mount(DesktopSidebar, { target: host, props: { onFocusWork, onLeaveRail, onGoto } } as never) as Record<string, unknown>;
  await settle();
}

const $ = <T extends HTMLElement = HTMLElement>(sel: string) => host!.querySelector<T>(sel);
const field = () => $<HTMLInputElement>('[data-testid="rail-filter-input"]');
const resultKeys = () =>
  [...host!.querySelectorAll<HTMLElement>('[data-testid="rail-filter-results"] [data-row-key]')].map((e) => e.dataset.rowKey);

async function press(key: string, init: KeyboardEventInit = {}, target?: HTMLElement) {
  const el = target ?? (document.activeElement as HTMLElement);
  el.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...init }));
  await settle();
}

async function type(text: string) {
  const input = field()!;
  input.value = text;
  input.dispatchEvent(new Event('input', { bubbles: true }));
  await settle();
}

async function openWithButton() {
  $<HTMLButtonElement>('[data-testid="rail-filter-button"]')!.click();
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

describe('the filter button and field (§5.2)', () => {
  it('the pinned button is named with its key, and the field replaces it, focused', async () => {
    await render();
    const btn = $('[data-testid="rail-filter-button"]')!;
    expect(btn.getAttribute('aria-label')).toBe('Filter this list ( / )');
    expect(btn.getAttribute('title')).toBe('Filter this list ( / )');
    expect(field()).toBeNull();
    await openWithButton();
    expect($('[data-testid="rail-filter-button"]')).toBeNull();
    expect(document.activeElement).toBe(field());
    expect(field()!.getAttribute('role')).toBe('searchbox');
    expect(field()!.getAttribute('aria-label')).toBe('Filter this list');
  });

  it('`/` on a row opens the field', async () => {
    await render();
    $<HTMLElement>('[data-row-key="desktop:dA"]')!.focus();
    await press('/');
    expect(document.activeElement).toBe(field());
  });

  it('typing shows the results in place of the lens, the matched spans underlined', async () => {
    await render();
    await openWithButton();
    await type('bet');
    expect(resultKeys()).toEqual(['filter:desktop:dB']);
    expect($('[data-testid="rail-filter-results"] u')!.textContent).toBe('Bet');
    expect($('[data-testid="rail-lens-body"]')!.hidden).toBe(true);
    expect($('[data-testid="rail-filter-results"] .sec')!.textContent).toMatch(/Matching “bet”\s*1/);
  });

  it('matches children across every desktop with their desktop as a breadcrumb', async () => {
    await render();
    await openWithButton();
    await type('build');
    expect(resultKeys()).toEqual(['filter:process:pA1', 'filter:process:pB2']);
    expect($('[data-row-key="filter:process:pB2"]')!.getAttribute('aria-label')).toMatch(/in Beta\. Enter to open\.$/);
  });

  it('↓ enters the list, ↑ on the first row returns to the field', async () => {
    await render();
    await openWithButton();
    await type('a');
    await press('ArrowDown');
    expect(document.activeElement?.getAttribute('data-row-key')).toBe(resultKeys()[0]);
    await press('ArrowDown');
    expect(document.activeElement?.getAttribute('data-row-key')).toBe(resultKeys()[1]);
    await press('ArrowUp');
    await press('ArrowUp');
    expect(document.activeElement).toBe(field());
  });

  it('Enter opens the first result and goes to the work; the filter is done', async () => {
    await render();
    await openWithButton();
    await type('beta');
    await press('Enter');
    expect(desktopStore.activeDesktopId).toBe('dB');
    expect(onFocusWork).toHaveBeenCalledTimes(1);
    expect(railStore.filterOpen).toBe(false);
    expect(field()).toBeNull();
  });

  it('Ctrl+Enter opens and stays in the rail with the results', async () => {
    await render();
    await openWithButton();
    await type('beta');
    await press('Enter', { ctrlKey: true });
    expect(desktopStore.activeDesktopId).toBe('dB');
    expect(onFocusWork).not.toHaveBeenCalled();
    expect(resultKeys()).toEqual(['filter:desktop:dB']);
  });

  it('Esc clears, then leaves', async () => {
    await render();
    await openWithButton();
    await type('beta');
    await press('Escape');
    expect(field()!.value).toBe('');
    expect(railStore.filterOpen).toBe(true);
    expect(onLeaveRail).not.toHaveBeenCalled();
    await press('Escape');
    expect(railStore.filterOpen).toBe(false);
    expect(onLeaveRail).toHaveBeenCalledTimes(1);
  });

  it('Esc on a result clears the filter and lands on the lens', async () => {
    await render();
    await openWithButton();
    await type('beta');
    await press('ArrowDown');
    await press('Escape');
    expect(railStore.filterOpen).toBe(false);
    expect(document.activeElement?.getAttribute('data-row-key')).toBe('desktop:dA');
    expect($('[data-testid="rail-lens-body"]')!.hidden).toBe(false);
  });

  it('`/` on a result goes back to the field', async () => {
    await render();
    await openWithButton();
    await type('a');
    await press('ArrowDown');
    await press('/');
    expect(document.activeElement).toBe(field());
  });

  it('Ctrl+W on a child result closes nothing and says what it would do', async () => {
    await render();
    await openWithButton();
    await type('logs');
    await press('ArrowDown');
    await press('w', { ctrlKey: true });
    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['dA', 'dB']);
    expect(railStore.toast?.text).toMatch(/^Ctrl\+W closes a desktop/);
  });

  it('a result that a keystroke filters out hands focus to its neighbour', async () => {
    await render();
    await openWithButton();
    await type('l');
    expect(resultKeys()).toEqual(['filter:desktop:dA', 'filter:process:pA1', 'filter:process:pA2', 'filter:process:pB2']);
    await press('ArrowDown');
    await press('ArrowDown');
    expect(document.activeElement?.getAttribute('data-row-key')).toBe('filter:process:pA1');
    await type('log');
    expect(resultKeys()).toEqual(['filter:process:pA2']);
    expect(document.activeElement?.getAttribute('data-row-key')).toBe('filter:process:pA2');
  });
});

describe('the live region (§5.3)', () => {
  it('says the count once the query settles, the latest count replacing one still waiting', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
    try {
      await render();
      await openWithButton();
      const live = () => $('[data-testid="rail-live"]')!.textContent;
      await type('bet');
      expect(live()).toBe('1 match for "bet".');
      await type('be');
      await type('zzz');
      expect(live()).toBe('1 match for "bet".');
      vi.advanceTimersByTime(2000);
      await settle();
      expect(live()).toBe('Nothing matches "zzz".');
    } finally {
      vi.useRealTimers();
    }
  });
});

describe('no match (§4.4)', () => {
  it('says what was searched and offers Go to with the query', async () => {
    await render();
    await openWithButton();
    await type('zzz');
    const empty = $('[data-testid="rail-filter-empty"]')!;
    expect(empty.textContent).toMatch(/Nothing matches “zzz”\.\s*Searched names, commands, hosts, branches and states\./);
    const link = [...empty.querySelectorAll('button')].find((b) => b.textContent === 'Search everything in Go to…')!;
    link.click();
    expect(onGoto).toHaveBeenCalledWith('zzz');
  });
});

describe('accessibility', () => {
  it('passes axe with results on screen', async () => {
    await render();
    await openWithButton();
    await type('b');
    const result = await axe.run(host!, {
      rules: { 'color-contrast': { enabled: false }, region: { enabled: false } }
    });
    expect(result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(' ')}`)).toEqual([]);
  });
});
