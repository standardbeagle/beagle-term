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
    expect(drag.end(true)).toBe(true);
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
    expect(drag.end(true)).toBe(false);

    drag.begin('d1', 'p', 100, 100);
    drag.move(900, 40);
    expect(drag.current?.overDock).toBe(true);
    expect(drag.end(false)).toBe(false); // Esc / pointercancel

    expect(deps.dockProcess).not.toHaveBeenCalled();
    expect(deps.reorder).not.toHaveBeenCalled();
  });

  it('only the active desktop\'s dock takes a drop: another desktop\'s process is never over it', () => {
    const { deps, drag } = setup();
    drag.begin('d2', 'p', 900, 40);
    expect(drag.current?.overDock).toBe(false);
    expect(drag.end(true)).toBe(false);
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
});
