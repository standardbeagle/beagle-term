// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const actions = vi.hoisted(() => ({
  state: vi.fn(() => ({ split: false, docked: false, zoomed: false, targets: [{ id: 'd2', name: 'Two' }] })),
  toggleSplit: vi.fn(),
  toggleDock: vi.fn(),
  moveTo: vi.fn(() => true),
  splitNew: vi.fn(),
  toggleZoom: vi.fn()
}));
vi.mock('$lib/stores/pane-actions-live', () => ({ paneActions: actions }));
vi.mock('$lib/stores/process-drag-live', () => ({ processDrag: { press: vi.fn() } }));
const closeRun = vi.hoisted(() => vi.fn());
vi.mock('$lib/stores/process-close', () => ({
  closeActFor: vi.fn(() => ({ label: 'Close (ends the agent)', title: 'Close: ends the agent', run: closeRun }))
}));

import { flushSync, mount, tick, unmount } from 'svelte';
import PaneControls from './PaneControls.svelte';
import PaneCloseButton from './PaneCloseButton.svelte';

/**
 * The placement controls a pane header carries: Split right / Split down (a new terminal in the new
 * half) and Dock on the header, the rarer acts — Move to another desktop, Show beside, Into the main
 * panel, Modal — under ⋯. A terminal inline in a shell's transcript never splits, and its Dock / Move
 * are done TO the block, never to the shell that holds it.
 */

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render(props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(PaneControls, { target: host, props: { desktopId: 'd1', processId: 'shell', ...props } } as never) as Record<string, unknown>;
  flushSync();
}
const q = (sel: string) => host?.querySelector(sel) as HTMLElement | null;
/** Menu items are portalled to the body. */
const item = (testId: string) => document.querySelector(`[data-testid="pane-menu"] [data-testid="${testId}"]`) as HTMLElement | null;
const items = (testId: string) => Array.from(document.querySelectorAll(`[data-testid="pane-menu"] [data-testid="${testId}"]`)) as HTMLElement[];

function openMenu() {
  q('[data-testid="pane-more"]')!.click();
  flushSync();
}

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  document.querySelectorAll('[data-testid="pane-menu"]').forEach((n) => n.remove());
  vi.clearAllMocks();
});

describe('PaneControls header', () => {
  it('Split right and Split down open a new terminal beside / below the pane', () => {
    render({ processId: 'tile', noSplit: true });
    q('[data-testid="pane-split-right"]')!.click();
    expect(actions.splitNew).toHaveBeenLastCalledWith('d1', 'tile', 'right');
    q('[data-testid="pane-split-down"]')!.click();
    expect(actions.splitNew).toHaveBeenLastCalledWith('d1', 'tile', 'down');
  });

  describe('the menu beside the splits', () => {
    const startItems = () => Array.from(document.querySelectorAll<HTMLElement>('[data-testid="pane-start-items"] [role="menuitem"]'));
    const open = () => { q('[data-testid="pane-start-menu"]')!.click(); flushSync(); };

    it('offers a terminal, Claude and Codex, to the right and below', () => {
      render({ processId: 'tile', noSplit: true });
      expect(startItems()).toEqual([]);
      open();
      expect(q('[data-testid="pane-start-menu"]')!.getAttribute('aria-expanded')).toBe('true');
      expect(startItems().map((b) => b.textContent?.trim())).toEqual([
        'Terminal to the right', 'Claude to the right', 'Codex to the right', 'Terminal below', 'Claude below', 'Codex below'
      ]);
    });

    it.each([
      ['terminal', 'right', undefined], ['claude', 'right', 'claude'], ['codex', 'right', 'codex'],
      ['terminal', 'down', undefined], ['claude', 'down', 'claude'], ['codex', 'down', 'codex']
    ])('%s %s starts it there and closes the menu', (id, side, program) => {
      const modal = { active: true, set: vi.fn() };
      render({ processId: 'page', modal });
      open();
      document.querySelector<HTMLElement>(`[data-testid="pane-start-${id}-${side}"]`)!.click();
      flushSync();
      expect(modal.set).toHaveBeenCalledWith(false);
      expect(actions.splitNew.mock.calls).toEqual([['d1', 'page', side, program]]);
      expect(startItems()).toEqual([]);
    });

    it('Escape closes it, starts nothing and puts the focus back on its button', () => {
      render({ processId: 'tile', noSplit: true });
      open();
      startItems()[0].dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      flushSync();
      expect(startItems()).toEqual([]);
      expect(actions.splitNew).not.toHaveBeenCalled();
      expect(document.activeElement).toBe(q('[data-testid="pane-start-menu"]'));
    });
  });

  it('herdr\'s order: Split right, Split down, then Zoom only while it is one of a layout\'s panes', () => {
    render({ processId: 'page' });
    expect(q('[data-testid="pane-zoom"]')).toBeNull();
    unmount(mounted!);
    host?.remove();
    const usual = actions.state.getMockImplementation()!;
    actions.state.mockImplementation(() => ({ split: true, docked: false, zoomed: false, targets: [] }));
    try {
      render({ processId: 'page' });
      const order = Array.from(host!.querySelectorAll('[data-testid^="pane-split-"], [data-testid="pane-zoom"]'))
        .map((b) => b.getAttribute('data-testid'));
      expect(order).toEqual(['pane-split-right', 'pane-split-down', 'pane-zoom']);
      q('[data-testid="pane-zoom"]')!.click();
      expect(actions.toggleZoom).toHaveBeenCalledWith('d1', 'page');
    } finally {
      actions.state.mockImplementation(usual);
    }
  });

  it('a tile header has the splits under ⋯ too, for a tile too narrow to show their buttons', () => {
    render({ processId: 'tile', noSplit: true, recede: true });
    openMenu();
    item('pane-menu-split-right')!.click();
    expect(actions.splitNew).toHaveBeenLastCalledWith('d1', 'tile', 'right');
    openMenu();
    item('pane-menu-split-down')!.click();
    expect(actions.splitNew).toHaveBeenLastCalledWith('d1', 'tile', 'down');
  });

  it('a split from a modal leaves the modal first', () => {
    const modal = { active: true, set: vi.fn() };
    render({ processId: 'page', modal });
    q('[data-testid="pane-split-right"]')!.click();
    expect(modal.set).toHaveBeenCalledWith(false);
    expect(actions.splitNew).toHaveBeenCalledWith('d1', 'page', 'right');
  });

  it('Move is not on the header: it is under ⋯, one item per other desktop', () => {
    render({ processId: 'page' });
    expect(q('[data-testid="pane-move"]')).toBeNull();
    expect(item('pane-move-to')).toBeNull();
    const more = q('[data-testid="pane-more"]')!;
    expect(more.getAttribute('aria-haspopup')).toBe('menu');
    expect(more.getAttribute('aria-expanded')).toBe('false');

    openMenu();
    expect(more.getAttribute('aria-expanded')).toBe('true');
    expect(document.querySelector('[data-testid="pane-menu"] [role="menu"]')).not.toBeNull();
    const moves = items('pane-move-to');
    expect(moves.map((b) => b.textContent?.trim())).toEqual(['Move to Two']);
    expect(moves[0].getAttribute('role')).toBe('menuitem');
    moves[0].click();
    flushSync();
    expect(actions.moveTo).toHaveBeenCalledWith('page', 'd2');
    expect(item('pane-move-to')).toBeNull();
  });

  it('opening ⋯ puts the focus on the menu\'s first item, so Escape reaches the menu', async () => {
    render({ processId: 'page' });
    q('[data-testid="pane-more"]')!.focus();
    openMenu();
    await tick();
    const first = document.querySelector('[data-testid="pane-menu"] [role="menuitem"]') as HTMLElement;
    expect(document.activeElement).toBe(first);
    first.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    flushSync();
    expect(document.querySelector('[data-testid="pane-menu"]')).toBeNull();
  });

  it('Escape closes the menu and puts the focus back on ⋯', () => {
    render({ processId: 'page' });
    openMenu();
    // ContextMenu owns the keys inside the menu (first item focused, arrows, Home / End).
    const menu = document.querySelector('[data-testid="pane-menu"] [role="menu"]') as HTMLElement;
    menu.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    flushSync();
    expect(document.querySelector('[data-testid="pane-menu"]')).toBeNull();
    expect(document.activeElement).toBe(q('[data-testid="pane-more"]'));
    expect(q('[data-testid="pane-more"]')!.getAttribute('aria-expanded')).toBe('false');
  });

  it('a panel that is not a terminal has Show beside and Modal under ⋯', () => {
    const modal = { active: false, set: vi.fn() };
    render({ processId: 'page', modal });
    openMenu();
    item('pane-split')!.click();
    expect(actions.toggleSplit).toHaveBeenCalledWith('d1', 'page');
    openMenu();
    item('pane-modal')!.click();
    expect(modal.set).toHaveBeenCalledWith(true);
  });
});

describe('PaneControls on a terminal', () => {
  it('an inline terminal offers Dock and Move, done to the block, and no Split (nor a grip unless it can be carried)', () => {
    const inline = { dock: vi.fn(), move: vi.fn() };
    render({ inline });
    expect(q('[data-testid="pane-split-right"]')).toBeNull();
    expect(q('[data-testid="pane-split-down"]')).toBeNull();
    expect(q('[data-testid="pane-drag-handle"]')).toBeNull();

    q('[data-testid="pane-dock"]')!.click();
    expect(inline.dock).toHaveBeenCalledOnce();
    expect(actions.toggleDock).not.toHaveBeenCalled();

    openMenu();
    expect(item('pane-split')).toBeNull();
    item('pane-move-to')!.click();
    expect(inline.move).toHaveBeenCalledWith('d2');
    expect(actions.moveTo).not.toHaveBeenCalled();
  });

  it('an inline terminal with a grip carries the BLOCK (a stand-in, lifted into a tile at the drop)', async () => {
    const { processDrag } = await import('$lib/stores/process-drag-live');
    const lift = vi.fn(() => 'tile-1');
    render({ inline: { dock: vi.fn(), move: vi.fn(), drag: { id: 'block:e1', label: 'claude', lift } } });
    const grip = q('[data-testid="pane-drag-handle"]')!;
    expect(grip).not.toBeNull();
    grip.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, cancelable: true, pointerId: 1, button: 0 }));
    expect(processDrag.press).toHaveBeenCalledWith(expect.anything(), 'd1', 'block:e1',
      expect.objectContaining({ label: 'claude', resolve: lift }));
  });

  it('a terminal tile splits into a new terminal, has no Show beside, and offers the way back into the main panel', () => {
    const merge = vi.fn();
    render({ processId: 'tile', noSplit: true, merge });
    expect(q('[data-testid="pane-split-right"]')).not.toBeNull();
    openMenu();
    expect(item('pane-split')).toBeNull();
    item('pane-merge')!.click();
    expect(merge).toHaveBeenCalledOnce();
  });

  it('a tile nothing in the main panel can hold shows no merge item', () => {
    render({ processId: 'tile', noSplit: true });
    openMenu();
    expect(item('pane-merge')).toBeNull();
    expect(q('[data-testid="pane-dock"]')).not.toBeNull();
  });

  it('a docked process has no split: it is not drawn in a pane', () => {
    const usual = actions.state.getMockImplementation()!;
    actions.state.mockImplementation(() => ({ split: false, docked: true, zoomed: false, targets: [] }));
    try {
      render({ processId: 'tile', noSplit: true });
      expect(q('[data-testid="pane-split-right"]')).toBeNull();
      // Nothing to place under ⋯ but its Close.
      openMenu();
      expect(Array.from(document.querySelectorAll('[data-testid="pane-menu"] [role="menuitem"]'))
        .map((b) => b.getAttribute('data-testid'))).toEqual(['pane-menu-close']);
    } finally {
      actions.state.mockImplementation(usual);
    }
  });
});

describe('PaneControls Close', () => {
  it('ends the ⋯ menu with the rail\'s Close, named and done by the one close act', () => {
    render({ processId: 'agent-1' });
    openMenu();
    const all = Array.from(document.querySelectorAll('[data-testid="pane-menu"] [role="menuitem"]'));
    expect(all.at(-1)!.getAttribute('data-testid')).toBe('pane-menu-close');
    expect(all.at(-1)!.textContent?.trim()).toBe('Close (ends the agent)');
    item('pane-menu-close')!.click();
    expect(closeRun).toHaveBeenCalledOnce();
  });

  it('leaves a modal before it closes', () => {
    const modal = { active: true, set: vi.fn() };
    render({ processId: 'page', modal });
    openMenu();
    item('pane-menu-close')!.click();
    expect(modal.set).toHaveBeenCalledWith(false);
    expect(closeRun).toHaveBeenCalledOnce();
  });

  it('a terminal inline in a shell\'s transcript has no Close: it is not a process of its own', () => {
    render({ inline: { dock: vi.fn(), move: vi.fn() } });
    openMenu();
    expect(item('pane-menu-close')).toBeNull();
  });
});

describe('PaneCloseButton (a tile header\'s ×)', () => {
  it('is named for the close act and runs it', () => {
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(PaneCloseButton, { target: host, props: { desktopId: 'd1', processId: 'agent-1' } } as never) as Record<string, unknown>;
    flushSync();
    const x = q('[data-testid="pane-close"]')!;
    expect(x.getAttribute('aria-label')).toBe('Close (ends the agent)');
    expect(x.getAttribute('title')).toBe('Close: ends the agent');
    x.click();
    expect(closeRun).toHaveBeenCalledOnce();
  });

  it('runs the close it is given in place of the process\'s (a terminal block)', () => {
    host = document.createElement('div');
    document.body.appendChild(host);
    const run = vi.fn();
    mounted = mount(PaneCloseButton, { target: host, props: {
      desktopId: 'd1', processId: 'shell', close: { label: 'Close (ends the terminal)', title: 'Close: end this terminal', run }
    } } as never) as Record<string, unknown>;
    flushSync();
    const x = q('[data-testid="pane-close"]')!;
    expect(x.getAttribute('aria-label')).toBe('Close (ends the terminal)');
    x.click();
    expect(run).toHaveBeenCalledOnce();
    expect(closeRun).not.toHaveBeenCalled();
  });
});
