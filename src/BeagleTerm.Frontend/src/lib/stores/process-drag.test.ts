// @vitest-environment happy-dom
import { describe, it, expect, vi } from 'vitest';
import { createProcessDrag, type ProcessDragDeps, type DockDropZone } from './process-drag.svelte';

/** A dock with `docked` cards, its rect x >= 800, and a card every 40px from y = 0. */
function setup(docked: string[] = ['c1', 'c2']) {
  const state = { docked: [...docked] };
  const deps: ProcessDragDeps = {
    dockProcess: vi.fn((_d: string, p: string) => { state.docked.push(p); }),
    isDocked: (_d, p) => state.docked.includes(p),
    dockedFor: () => state.docked.slice(),
    reorder: vi.fn((_d: string, ids: string[]) => { state.docked = ids; })
  };
  const drag = createProcessDrag(deps);
  const zone: DockDropZone = {
    desktopId: 'd1',
    contains: (x) => x >= 800,
    indexAt: (y, except) => {
      const others = state.docked.filter((id) => id !== except);
      return Math.min(others.length, Math.max(0, Math.round(y / 40)));
    }
  };
  const unregister = drag.registerDock(zone);
  return { deps, drag, state, unregister };
}

describe('dragging a process onto the dock', () => {
  it('a drop on the dock docks through dockProcess, at the place it was dropped', () => {
    const { deps, drag, state } = setup();
    drag.begin('d1', 'p', 100, 100);
    expect(drag.current?.overDock).toBe(false);
    drag.move(900, 40); // between c1 and c2
    expect(drag.current).toMatchObject({ overDock: true, index: 1 });
    expect(drag.end(true)).toBe('dock');
    expect(deps.dockProcess).toHaveBeenCalledWith('d1', 'p');
    expect(state.docked).toEqual(['c1', 'p', 'c2']);
    expect(drag.current).toBeNull();
  });

  it('a drop past the last card docks at the end, which needs no reorder', () => {
    const { deps, drag, state } = setup();
    drag.begin('d1', 'p', 900, 400);
    expect(drag.current?.index).toBe(2);
    drag.end(true);
    expect(deps.dockProcess).toHaveBeenCalledTimes(1);
    expect(deps.reorder).not.toHaveBeenCalled();
    expect(state.docked).toEqual(['c1', 'c2', 'p']);
  });

  it('released anywhere else, or cancelled over the dock, nothing moves', () => {
    const { deps, drag } = setup();
    drag.begin('d1', 'p', 100, 100);
    drag.move(500, 40);
    expect(drag.end(true)).toBeNull();

    drag.begin('d1', 'p', 100, 100);
    drag.move(900, 40);
    expect(drag.current?.overDock).toBe(true);
    expect(drag.end(false)).toBeNull(); // Esc / pointercancel

    expect(deps.dockProcess).not.toHaveBeenCalled();
    expect(deps.reorder).not.toHaveBeenCalled();
  });

  it('only the active desktop\'s dock takes a drop: another desktop\'s process is never over it', () => {
    const { deps, drag } = setup();
    drag.begin('d2', 'p', 900, 40);
    expect(drag.current?.overDock).toBe(false);
    expect(drag.end(true)).toBeNull();
    expect(deps.dockProcess).not.toHaveBeenCalled();
  });

  it('a process already docked (its rail row) only moves to the new place', () => {
    const { deps, drag, state } = setup(['c1', 'c2', 'c3']);
    drag.begin('d1', 'c3', 900, 0, false);
    expect(drag.current).toMatchObject({ overDock: true, index: 0, ghost: false });
    drag.end(true);
    expect(deps.dockProcess).not.toHaveBeenCalled();
    expect(state.docked).toEqual(['c3', 'c1', 'c2']);
  });

  it('with no dock registered nothing is a drop target', () => {
    const { drag, unregister } = setup();
    unregister();
    drag.begin('d1', 'p', 900, 40);
    expect(drag.current?.overDock).toBe(false);
  });

  it('a handle press picks the process up; Esc cancels without docking', () => {
    const { deps, drag } = setup();
    const el = document.createElement('span');
    document.body.appendChild(el);
    const down = () => el.dispatchEvent(new PointerEvent('pointerdown',
      { bubbles: true, cancelable: true, pointerId: 1, button: 0, clientX: 100, clientY: 100 }));
    el.addEventListener('pointerdown', (e) => drag.press(e, 'd1', 'p', { el, immediate: true }));

    down();
    expect(drag.current).toMatchObject({ processId: 'p', ghost: true });
    window.dispatchEvent(new PointerEvent('pointermove', { pointerId: 1, clientX: 900, clientY: 40, cancelable: true }));
    expect(drag.current?.overDock).toBe(true);
    const esc = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true });
    window.dispatchEvent(esc);
    expect(esc.defaultPrevented).toBe(true);
    expect(drag.current).toBeNull();
    // The release after Esc belongs to no drag.
    window.dispatchEvent(new PointerEvent('pointerup', { pointerId: 1, clientX: 900, clientY: 40 }));
    expect(deps.dockProcess).not.toHaveBeenCalled();
    el.remove();
  });

  it('a handle released over the dock runs beforeDock (the panel leaves its modal), then docks', () => {
    const { deps, drag } = setup();
    const beforeDock = vi.fn();
    const el2 = document.createElement('span');
    document.body.appendChild(el2);
    el2.addEventListener('pointerdown', (e) => drag.press(e, 'd1', 'p', { el: el2, immediate: true, beforeDock }));
    el2.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, cancelable: true, pointerId: 2, button: 0, clientX: 100, clientY: 100 }));
    window.dispatchEvent(new PointerEvent('pointermove', { pointerId: 2, clientX: 900, clientY: 400, cancelable: true }));
    window.dispatchEvent(new PointerEvent('pointerup', { pointerId: 2, clientX: 900, clientY: 400 }));
    expect(beforeDock).toHaveBeenCalledTimes(1);
    expect(deps.dockProcess).toHaveBeenCalledWith('d1', 'p');
  });

  it('a terminal block is carried under a stand-in and becomes a process only at a release on a target', () => {
    const { deps, drag } = setup();
    const lift = vi.fn(() => 'tile-1');
    const el = document.createElement('span');
    document.body.appendChild(el);
    el.addEventListener('pointerdown', (e) => drag.press(e, 'd1', 'block:e1', { el, immediate: true, label: 'claude', resolve: lift }));
    const press = (id: number, x: number, y: number) => {
      el.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, cancelable: true, pointerId: id, button: 0, clientX: 100, clientY: 100 }));
      window.dispatchEvent(new PointerEvent('pointermove', { pointerId: id, clientX: x, clientY: y, cancelable: true }));
      window.dispatchEvent(new PointerEvent('pointerup', { pointerId: id, clientX: x, clientY: y }));
    };

    // Released on nothing: no tile is made.
    press(3, 500, 40);
    expect(lift).not.toHaveBeenCalled();

    // Its chip names the block while it is carried.
    el.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, cancelable: true, pointerId: 4, button: 0, clientX: 100, clientY: 100 }));
    expect(drag.current).toMatchObject({ processId: 'block:e1', label: 'claude' });
    window.dispatchEvent(new PointerEvent('pointermove', { pointerId: 4, clientX: 900, clientY: 400, cancelable: true }));
    window.dispatchEvent(new PointerEvent('pointerup', { pointerId: 4, clientX: 900, clientY: 400 }));
    expect(lift).toHaveBeenCalledTimes(1);
    expect(deps.dockProcess).toHaveBeenCalledWith('d1', 'tile-1');

    // A lift that fails places nothing.
    lift.mockReturnValueOnce(null as unknown as string);
    press(5, 900, 400);
    expect(deps.dockProcess).toHaveBeenCalledTimes(1);
    el.remove();
  });
});

/**
 * Two panes side by side on d1, each 400px wide and 400px tall: `a` at x 0-400, `b` at x 400-800
 * (the dock is x >= 800). `alone` lays out a single process shown alone over the same area instead.
 */
function setupPanes(opts: { alone?: boolean } = {}) {
  const env = setup();
  const placed: unknown[] = [];
  const moved: unknown[] = [];
  const deps = env.deps as ProcessDragDeps;
  deps.activeDesktopId = () => 'd1';
  deps.dropOnPane = vi.fn((...args: unknown[]) => { placed.push(args); return true; });
  deps.moveProcess = vi.fn((...args: unknown[]) => { moved.push(args); return true; });
  const drag = createProcessDrag(deps);
  drag.registerDock({ desktopId: 'd1', contains: (x) => x >= 800, indexAt: () => 0 });
  const panes = opts.alone ? ['a'] : ['a', 'b'];
  drag.registerPanes({
    desktopId: 'd1',
    paneAt: (x, y) => {
      if (y < 0 || y > 400 || x < 0 || x >= 800) return null;
      if (opts.alone) return { processId: 'a', box: { left: 0, top: 0, width: 800, height: 400 }, inLayout: false };
      const id = x < 400 ? 'a' : 'b';
      return { processId: id, box: { left: id === 'a' ? 0 : 400, top: 0, width: 400, height: 400 }, inLayout: true };
    },
    isPane: (id) => panes.includes(id)
  });
  drag.registerDesktops({ desktopAt: (x, y, except) => (x < 0 && y >= 0 && except !== 'd2' ? 'd2' : null) });
  return { ...env, drag, deps, placed, moved };
}

describe('dragging a pane onto a pane: snap zones', () => {
  it('the edge band under the pointer lights with the half the pane will take, and a release splits there', () => {
    const { drag, deps } = setupPanes();
    drag.begin('d1', 'a', 200, 200);
    // Over a itself: nothing.
    expect(drag.current?.pane).toBeNull();
    drag.move(780, 200); // b's right edge band
    expect(drag.current?.pane).toEqual({
      desktopId: 'd1', targetId: 'b', zone: 'right', preview: { left: 600, top: 0, width: 200, height: 400 }
    });
    drag.move(600, 390); // b's bottom band
    expect(drag.current?.pane?.zone).toBe('bottom');
    expect(drag.end(true)).toBe('pane');
    expect(deps.dropOnPane).toHaveBeenCalledWith('d1', 'a', 'd1', 'b', { dir: 'v' });
  });

  it('left and top put the dragged pane before the target (tmux -b)', () => {
    const { drag, deps } = setupPanes();
    drag.begin('d1', 'a', 200, 200);
    drag.move(410, 200);
    expect(drag.end(true)).toBe('pane');
    expect(deps.dropOnPane).toHaveBeenLastCalledWith('d1', 'a', 'd1', 'b', { dir: 'h', before: true });
  });

  it('the middle swaps two panes of one layout (tmux swap-pane)', () => {
    const { drag, deps } = setupPanes();
    drag.begin('d1', 'a', 200, 200);
    drag.move(600, 200);
    expect(drag.current?.pane).toMatchObject({ zone: 'center', preview: { left: 400, top: 0, width: 400, height: 400 } });
    drag.end(true);
    expect(deps.dropOnPane).toHaveBeenCalledWith('d1', 'a', 'd1', 'b', null);
  });

  it('a process from elsewhere (a rail row of another desktop) splits the edges, never swaps', () => {
    const { drag, deps } = setupPanes({ alone: true });
    drag.begin('d2', 'x', 400, 200, false);
    expect(drag.current?.pane).toBeNull(); // the middle of a process shown alone
    drag.move(790, 200);
    expect(drag.current?.pane?.zone).toBe('right');
    expect(drag.end(true)).toBe('pane');
    expect(deps.dropOnPane).toHaveBeenCalledWith('d2', 'x', 'd1', 'a', { dir: 'h' });
  });

  it('the dock wins over the panes, and Esc places nothing', () => {
    const { drag, deps } = setupPanes();
    drag.begin('d1', 'a', 200, 200);
    drag.move(900, 200);
    expect(drag.current).toMatchObject({ overDock: true, pane: null });
    drag.move(780, 200);
    expect(drag.end(false)).toBeNull();
    expect(deps.dropOnPane).not.toHaveBeenCalled();
  });

  it('a header drag released on another desktop\'s row moves it there; a rail row\'s own drag does not', () => {
    const { drag, deps } = setupPanes();
    drag.begin('d1', 'a', -10, 50);
    expect(drag.current?.desktop).toBe('d2');
    expect(drag.end(true)).toBe('desktop');
    expect(deps.moveProcess).toHaveBeenCalledWith('a', 'd2');

    drag.begin('d1', 'a', -10, 50, false);
    expect(drag.current?.desktop).toBeNull();
    expect(drag.end(true)).toBeNull();
    expect(deps.moveProcess).toHaveBeenCalledTimes(1);
  });

  it('a desktop whose Terminal is gone takes no drop', () => {
    const env = setup();
    env.deps.activeDesktopId = () => 'd1';
    env.deps.dropOnPane = vi.fn(() => true);
    const drag = createProcessDrag(env.deps);
    const off = drag.registerPanes({ desktopId: 'd1', paneAt: () => ({ processId: 'b', box: { left: 0, top: 0, width: 100, height: 100 }, inLayout: true }), isPane: () => true });
    off();
    drag.begin('d1', 'a', 99, 50);
    expect(drag.current?.pane).toBeNull();
  });
});

describe('dragging a process onto a dock column', () => {
  it('a drop over a column docks it there, before the card it was dropped on', () => {
    const state = { docked: ['c1'] };
    const moveToColumn = vi.fn();
    const drag = createProcessDrag({
      dockProcess: vi.fn((_d: string, p: string) => { state.docked.push(p); }),
      isDocked: (_d, p) => state.docked.includes(p),
      dockedFor: () => state.docked.slice(),
      reorder: vi.fn(),
      moveToColumn
    });
    drag.registerDock({
      desktopId: 'd1',
      contains: (x) => x >= 800,
      indexAt: () => 0,
      columnAt: (x) => (x >= 900 ? { column: 'icons', before: 'c1' } : { column: 'main', before: null })
    });
    drag.begin('d1', 'p', 100, 100);
    drag.move(950, 10);
    expect(drag.current?.column).toEqual({ column: 'icons', before: 'c1' });
    drag.end(true);
    expect(moveToColumn).toHaveBeenCalledWith('d1', 'p', 'icons', 'c1');
  });
});

describe('extra drop zones (the console drop bar, the console list)', () => {
  function zone(id: string, priority: number, xs: [number, number], opts: { refuse?: string; applies?: boolean; ok?: boolean } = {}) {
    return {
      id, priority, result: 'pane' as const,
      contains: (x: number) => x >= xs[0] && x < xs[1],
      applies: () => opts.applies ?? true,
      refusal: () => opts.refuse ?? null,
      drop: vi.fn(() => opts.ok ?? true)
    };
  }

  it('a zone is checked before the dock, and only it is lit; a release drops through it', () => {
    const { deps, drag } = setup();
    const bar = zone('bar:pane-right', 2, [850, 900]);
    drag.registerZone(bar);
    drag.begin('d1', 'p', 860, 10); // over the bar AND inside the dock's rect
    expect(drag.current).toMatchObject({ zone: { id: 'bar:pane-right', refused: null }, overDock: false, pane: null });
    expect(drag.end(true)).toBe('pane');
    expect(bar.drop).toHaveBeenCalledWith('d1', 'p');
    expect(deps.dockProcess).not.toHaveBeenCalled();
  });

  it('the higher priority wins where zones overlap; a zone that does not apply is not a target', () => {
    const { drag } = setup();
    const list = zone('console-list', 1, [0, 700]);
    const bar = zone('bar:dock', 2, [100, 200]);
    const off = zone('bar:off', 3, [100, 200], { applies: false });
    drag.registerZone(list);
    drag.registerZone(bar);
    drag.registerZone(off);
    drag.begin('d1', 'p', 150, 10);
    expect(drag.current?.zone?.id).toBe('bar:dock');
    drag.move(400, 10);
    expect(drag.current?.zone?.id).toBe('console-list');
  });

  it('a refusing zone is lit with its reason and a release there moves nothing', () => {
    const { drag } = setup();
    const list = zone('console-list', 1, [0, 700], { refuse: 'Started by another shell' });
    drag.registerZone(list);
    drag.begin('d1', 'p', 100, 10);
    expect(drag.current?.zone).toEqual({ id: 'console-list', refused: 'Started by another shell' });
    expect(drag.end(true)).toBeNull();
    expect(list.drop).not.toHaveBeenCalled();
  });

  it('unregistered, a zone is no target', () => {
    const { drag } = setup();
    const unregister = drag.registerZone(zone('bar:dock', 2, [0, 700]));
    unregister();
    drag.begin('d1', 'p', 100, 10);
    expect(drag.current?.zone).toBeNull();
  });
});
