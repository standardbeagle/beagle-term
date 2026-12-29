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
import { processActivity } from '$lib/stores/process-activity.svelte';
import { dockStore } from '$lib/stores/dock.svelte';
import { railSources } from '$lib/stores/rail-sources';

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
const terminal = (id: string, name: string) => ({
  ...proc(id, name), type: 'pty', command: name, args: [], daemonProcessId: `dp-${id}`, daemonInstanceId: 'i1'
});

/** Two attached desktops: A (active) and B, a console and a terminal each. */
function restore() {
  emit('desktop:restored', {
    desktops: [
      { id: 'dA', name: 'Alpha', sortOrder: 0, isActive: true, foregroundProcessId: 'pA1',
        processes: [proc('pA1', 'build'), terminal('pA2', 'logs')], attachments: [] },
      { id: 'dB', name: 'Beta', sortOrder: 1, isActive: false, foregroundProcessId: 'pB1',
        processes: [proc('pB1', 'server'), terminal('pB2', 'worker')], attachments: [] }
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

describe('processes are managed from their rows (no process taskbar)', () => {
  const procRow = (id: string) => host!.querySelector<HTMLElement>(`[data-testid="process-row"][data-process-id="${id}"]`)!;

  it('marks each process row with its process and the one in front', async () => {
    railStore.setExpanded('dA', true);
    await render();
    expect(procRow('pA1').dataset.processType).toBe('powershell');
    expect(procRow('pA1').hasAttribute('data-foreground')).toBe(true);
    expect(procRow('pA2').hasAttribute('data-foreground')).toBe(false);
    expect(host!.querySelector('.children[data-active]')?.getAttribute('data-desktop-id')).toBe('dA');
  });

  it('right-click opens the process menu; Rename edits the title in place', async () => {
    railStore.setExpanded('dA', true);
    const onMenu = vi.fn();
    await render({ onMenu });
    procRow('pA2').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 5, clientY: 6 }));
    await settle();
    expect(onMenu).toHaveBeenCalledTimes(1);
    const [x, y, items] = onMenu.mock.calls[0] as [number, number, { label: string; action: () => void }[]];
    expect([x, y]).toEqual([5, 6]);
    // Location… opens the place card at the row (Decision 2), as ⋯ → Location… does on the tile.
    expect(items.map((i) => i.label)).toEqual(['Rename', 'Location…', 'Dock to right rail', 'Close']);
    items[1].action();
    await settle();
    expect(document.querySelector('[data-testid="place-card"]')).not.toBeNull();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await settle();
    expect(document.querySelector('[data-testid="place-card"]')).toBeNull();

    items[0].action();
    await settle();
    const input = procRow('pA2').querySelector<HTMLInputElement>('input.rename-input')!;
    expect(input).toBeTruthy();
    input.value = 'tail';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    await settle();
    expect(desktopStore.desktops.find((d) => d.id === 'dA')?.processes.find((p) => p.id === 'pA2')?.name).toBe('tail');
    expect(procRow('pA2').querySelector('input.rename-input')).toBeNull();
  });

  it('middle-click closes the process, as a tab\'s did', async () => {
    railStore.setExpanded('dA', true);
    const kill = vi.spyOn(desktopStore, 'killProcess').mockImplementation(() => {});
    try {
      await render();
      procRow('pA1').dispatchEvent(new MouseEvent('auxclick', { bubbles: true, cancelable: true, button: 1 }));
      await settle();
      expect(kill).toHaveBeenCalledWith('dA', 'pA1');
    } finally {
      kill.mockRestore();
    }
  });
});

/**
 * An exited terminal tile's row: it reads as "ended" (the tile's own word), and it carries the tile's own Dismiss and
 * Resume (EndedTileActions) — a dead tile used to sit in the rail with nothing to do about it.
 */
describe('an exited tile\'s row', () => {
  const RESUME_ID = '19498993-bda9-47f9-9b6b-f9fba940e230';

  async function renderWithExitedTile() {
    desktopStore.createPtyProcess('dA', 'claude', ['--resume', RESUME_ID], 'sm-tile', { cwd: '/work/theme-child' }, 'pT', 'pT');
    const block = desktopStore.executionsForDesktop('dA').find((e) => e.outputs.some((o) => o.type === 'pty'))!;
    desktopStore.registerInlineSpawn(block.id, 'corr-pT');
    emit('process:spawned', { correlationId: 'corr-pT', processId: 'process:pT', pid: 1, sessionManagerId: 'sm-tile' });
    emit('process:exited', { processId: 'process:pT', exitCode: -1 });
    flushSync();
    expect(desktopStore.desktops[0].processes.find((p) => p.id === 'pT')?.state).toBe('exited');
    await render();
    railStore.setExpanded('dA', true);
    await settle();
  }

  const tileRow = () => host!.querySelector<HTMLElement>('[data-testid="process-row"][data-process-id="pT"]');

  it('says ended and dismisses the tile without stopping anything', async () => {
    await renderWithExitedTile();
    expect(tileRow()).not.toBeNull();
    expect(tileRow()!.dataset.status).toBe('exited');
    expect(tileRow()!.textContent).toContain('ended');
    expect(tileRow()!.textContent).not.toContain('exited');
    expect(host!.querySelector('[data-testid="process-row"][data-process-id="pA1"] [data-testid="ended-tile-actions"]')).toBeNull();
    mockSend.mockClear();

    tileRow()!.querySelector<HTMLButtonElement>('[data-testid="ended-tile-dismiss"]')!.click();
    await settle();

    expect(desktopStore.desktops[0].processes.map((p) => p.id)).toEqual(['pA1', 'pA2']);
    expect(tileRow()).toBeNull();
    expect(sent('desktop:removeProcess')).toEqual([expect.objectContaining({ processId: 'pT' })]);
    expect(sent('process:kill')).toEqual([]);
  });

  it('resumes the conversation in the same tile, which then offers neither', async () => {
    await renderWithExitedTile();
    const resume = tileRow()!.querySelector<HTMLButtonElement>('[data-testid="ended-tile-resume"]')!;
    expect(resume.title).toContain(`claude --resume ${RESUME_ID}`);
    expect(resume.title).toContain('/work/theme-child');

    resume.click();
    await settle();

    const tile = desktopStore.desktops[0].processes.find((p) => p.id === 'pT')!;
    expect(tile.state).toBe('running');
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('pT');
    const ptys = desktopStore.executionsForDesktop('dA').flatMap((e) => e.outputs).filter((o) => o.type === 'pty');
    expect(ptys).toHaveLength(2);
    const pty = ptys[1];
    expect(pty).toEqual(expect.objectContaining({ command: 'claude', args: ['--resume', RESUME_ID], cwd: '/work/theme-child' }));
    expect(tileRow()!.querySelector('[data-testid="ended-tile-actions"]')).toBeNull();
  });
});

/** "When I click on some of the items they reorder in the list": a click shows an item, it never moves one. */
describe('the order of the rows', () => {
  const pty = (id: string) => terminal(id, id);
  const chats = [{ id: 'chat-1', kind: 'acp', processId: 'chat', session: { sessionId: 's1', isConnected: true, isProcessing: false, blockedOnUser: false, lastActivityAt: 0, init: {} } }];
  let forgetChats = () => {};
  const keys = () => visibleKeys().filter((k) => !k!.startsWith('desktop:'));
  const say = async (id: string, state: string, agent: string | null = 'claude') => {
    processActivity.apply({ processId: id, state, agent } as never);
    await settle();
  };

  beforeEach(() => {
    desktopStore.cleanup();
    desktopStore.initialize();
    emit('desktop:restored', {
      desktops: [
        { id: 'dA', name: 'Alpha', sortOrder: 0, isActive: true, foregroundProcessId: 'con',
          processes: [
            { ...proc('con', 'PowerShell'), role: 'cli' }, pty('idle'), pty('docked'),
            { ...proc('chat', 'Chat'), type: 'agent', command: 'acp', sessionKey: 'chat-1' }, pty('working'), pty('asks'), pty('shell')
          ], attachments: [] },
        { id: 'dB', name: 'Beta', sortOrder: 1, isActive: false, foregroundProcessId: 'pB1', processes: [proc('pB1', 'server')], attachments: [] }
      ]
    });
    dockStore.dock('dA', 'docked');
    forgetChats = railSources.registerChats('dA', () => chats as never);
    flushSync();
    railStore.setExpanded('dA', true);
  });
  afterEach(() => { forgetChats(); dockStore.cleanup(); });

  // A chat no terminal here started is under the terminals.
  const stored = ['con', 'idle', 'docked', 'working', 'asks', 'shell', 'chat'];
  const shown = () => [...host!.querySelectorAll<HTMLElement>('[data-testid="process-row"]')].map((e) => e.dataset.processId);

  for (const id of stored) {
    it(`a click on "${id}" moves nothing`, async () => {
      await render();
      await say('dp-idle', 'idle');
      await say('dp-working', 'working');
      await say('dp-asks', 'needs-input');
      expect(shown()).toEqual(stored);
      host!.querySelector<HTMLElement>(`[data-testid="process-row"][data-process-id="${id}"]`)!.click();
      await settle();
      expect(shown()).toEqual(stored);
      expect(desktopStore.desktops[0].processes.map((p) => p.id)).toEqual(['con', 'idle', 'docked', 'chat', 'working', 'asks', 'shell']);
    });
  }

  it('one that starts and stops needing the user is marked in its place', async () => {
    await render();
    for (const state of ['needs-input', 'working', 'idle', 'needs-input']) {
      await say('dp-working', state);
      expect(shown(), state).toEqual(stored);
    }
    expect(host!.querySelector<HTMLElement>('[data-process-id="working"]')!.classList).toContain('needs-you');
  });

  describe('past the tenth row', () => {
    /** Twelve terminals inside the console: rows that are no process of the desktop, so they fold behind "+ n more". */
    async function many() {
      for (let i = 1; i <= 12; i++) {
        const block = desktopStore.createPtyExecution(`run${i}`, { args: [] })!;
        desktopStore.registerInlineSpawn(block, `corr-${i}`);
        emit('process:spawned', { correlationId: `corr-${i}`, processId: `in-${i}`, pid: i, sessionManagerId: 'sm' });
      }
      await render();
      await settle();
    }
    const last = () => keys().includes('terminal:pty:in-12');
    const enter = () => tree().dispatchEvent(new PointerEvent('pointerenter'));
    const leave = () => tree().dispatchEvent(new PointerEvent('pointerleave'));

    it('one shown because it needs the user stays until the user leaves the desktop', async () => {
      await many();
      expect(last()).toBe(false);
      await say('in-12', 'needs-input');
      expect(last()).toBe(true);
      const before = keys();
      await say('in-12', 'working');
      expect(keys()).toEqual(before);
      desktopStore.setActiveDesktop('dB');
      await settle();
      expect(last()).toBe(false);
    });

    it('it stays under the pointer when the desktop is left from the list itself', async () => {
      await many();
      await say('in-12', 'needs-input');
      enter();
      await say('in-12', 'idle');
      desktopStore.setActiveDesktop('dB');
      await settle();
      expect(last()).toBe(true);
      leave();
      await settle();
      expect(last()).toBe(false);
    });

    it('it stays while it has the keyboard', async () => {
      await many();
      await say('in-12', 'needs-input');
      row('terminal:pty:in-12').focus();
      await say('in-12', 'idle');
      desktopStore.setActiveDesktop('dB');
      await settle();
      expect(last()).toBe(true);
      (document.activeElement as HTMLElement).blur();
      await settle();
      expect(last()).toBe(false);
    });
  });
});

describe('dragging in the tree (the SortableList gesture, utils/pointer-drag.ts)', () => {
  const procRow = (id: string) => host!.querySelector<HTMLElement>(`[data-testid="process-row"][data-process-id="${id}"]`)!;
  const block = (id: string) => host!.querySelector<HTMLElement>(`[data-desktop-block="${id}"]`)!;
  const down = (el: HTMLElement, y: number, init: PointerEventInit = {}) =>
    el.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, cancelable: true, pointerId: 1, button: 0, clientX: 10, clientY: y, ...init }));
  const move = (y: number) =>
    window.dispatchEvent(new PointerEvent('pointermove', { bubbles: true, cancelable: true, pointerId: 1, clientX: 10, clientY: y }));
  const up = (y: number) => window.dispatchEvent(new PointerEvent('pointerup', { bubbles: true, pointerId: 1, clientX: 10, clientY: y }));
  const desktopKeys = () => visibleKeys().filter((k) => k!.startsWith('desktop:'));
  const processIds = (d: string) => desktopStore.desktops.find((x) => x.id === d)!.processes.map((p) => p.id);

  /** happy-dom lays nothing out: give each desktop's block a band 100px tall, A above B. */
  function layOut() {
    const rect = (top: number, bottom: number) =>
      ({ top, bottom, left: 0, right: 300, width: 300, height: bottom - top, x: 0, y: top, toJSON: () => ({}) }) as DOMRect;
    tree().getBoundingClientRect = () => rect(0, 200);
    block('dA').getBoundingClientRect = () => rect(0, 100);
    block('dB').getBoundingClientRect = () => rect(100, 200);
  }

  it("each desktop is one block holding its row and its children, outside the tree's ARIA", async () => {
    railStore.setExpanded('dA', true);
    await render();
    expect(block('dA').getAttribute('role')).toBe('none');
    expect(block('dA').contains(row('desktop:dA'))).toBe(true);
    expect(block('dA').querySelector('[role="group"]')).toBeTruthy();
    // No HTML5 drag is left: it never worked on touch.
    expect(row('desktop:dA').hasAttribute('draggable')).toBe(false);
  });

  it('dragging a desktop past another lifts it, and release sends ONE desktop:reorder', async () => {
    await render();
    down(row('desktop:dA'), 10);
    move(12); // under the slop: still a press
    await settle();
    expect(row('desktop:dA').classList).not.toContain('dragging');
    move(40);
    move(60);
    move(80);
    await settle();
    expect(row('desktop:dA').classList).toContain('dragging');
    // It slid below B while in hand; nothing is sent until release.
    expect(desktopKeys()).toEqual(['desktop:dB', 'desktop:dA']);
    expect(sent('desktop:reorder')).toHaveLength(0);
    up(80);
    await settle();
    expect(sent('desktop:reorder')).toEqual([expect.objectContaining({ fromIndex: 0, toIndex: 1 })]);
    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['dB', 'dA']);
    expect(host!.querySelector('.card.dragging')).toBeNull();
  });

  it('the click that ends a drag does not open the desktop; a press that never moves does', async () => {
    await render();
    down(row('desktop:dB'), 110);
    move(60);
    up(60);
    row('desktop:dB').click();
    await settle();
    expect(desktopStore.activeDesktopId).toBe('dA');

    await new Promise((r) => setTimeout(r, 0)); // the swallow lasts one tick
    down(row('desktop:dB'), 110);
    up(110);
    row('desktop:dB').click();
    await settle();
    expect(desktopStore.activeDesktopId).toBe('dB');
  });

  it("a press on a row control (the chevron) is the control's, never a drag", async () => {
    railStore.setExpanded('dA', true);
    await render();
    down(row('desktop:dA').querySelector<HTMLElement>('.chev')!, 10);
    move(80);
    await settle();
    expect(host!.querySelector('.card.dragging')).toBeNull();
    up(80);
    await settle();
    expect(sent('desktop:reorder')).toHaveLength(0);
  });

  it('a touch drags only after a hold; a quick swipe is left to scroll', async () => {
    await render();
    down(row('desktop:dA'), 10, { pointerType: 'touch' });
    move(40); // moved before the hold: a swipe
    await settle();
    expect(host!.querySelector('.card.dragging')).toBeNull();
    up(40);

    down(row('desktop:dA'), 10, { pointerType: 'touch' });
    await new Promise((r) => setTimeout(r, 320));
    await settle();
    expect(row('desktop:dA').classList).toContain('dragging');
    move(80);
    up(80);
    await settle();
    expect(sent('desktop:reorder')).toHaveLength(1);
  });

  it('a process dragged onto another desktop moves there, and that desktop is marked while over it', async () => {
    railStore.setExpanded('dA', true);
    await render();
    layOut();
    down(procRow('pA2'), 40);
    move(60);
    await settle();
    expect(procRow('pA2').classList).toContain('dragging');
    expect(row('desktop:dB').hasAttribute('data-drop-target')).toBe(false); // still over its own desktop
    move(150);
    await settle();
    expect(row('desktop:dB').hasAttribute('data-drop-target')).toBe(true);
    up(150);
    await settle();
    expect(processIds('dA')).toEqual(['pA1']);
    expect(processIds('dB')).toEqual(['pB1', 'pB2', 'pA2']);
    expect(sent('desktop:addProcess')).toEqual([expect.objectContaining({ desktopId: 'dB' })]);
    expect(railStore.isExpanded('dB')).toBe(true);
  });

  it('a process released over its own desktop goes back, and nothing is sent', async () => {
    railStore.setExpanded('dA', true);
    await render();
    layOut();
    down(procRow('pA2'), 40);
    move(90);
    up(90);
    await settle();
    expect(sent('desktop:addProcess')).toHaveLength(0);
    expect(processIds('dA')).toEqual(['pA1', 'pA2']);
  });

  it('a cancelled drag (pointercancel) changes nothing', async () => {
    await render();
    down(row('desktop:dA'), 10);
    move(80);
    window.dispatchEvent(new PointerEvent('pointercancel', { pointerId: 1 }));
    await settle();
    expect(sent('desktop:reorder')).toHaveLength(0);
    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['dA', 'dB']);
  });
});
