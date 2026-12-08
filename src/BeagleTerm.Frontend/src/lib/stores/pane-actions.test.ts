import { describe, it, expect, vi } from 'vitest';
import { createPaneActions, type PaneActionDeps } from './pane-actions';
import type { Desktop } from '$lib/types/desktop';

function desktop(id: string, name: string): Desktop {
  return { id, name, processes: [], foregroundProcessId: null, outputStream: [], createdAt: '' };
}

function setup(over: Partial<PaneActionDeps> = {}) {
  const deps: PaneActionDeps = {
    desktops: () => [desktop('d1', 'One'), desktop('d2', 'Two'), desktop('d3', 'Three')],
    visiblePanes: () => [],
    isDocked: () => false,
    tile: vi.fn(),
    closeSplit: vi.fn(),
    foreground: vi.fn(),
    dock: vi.fn(),
    undock: vi.fn(),
    move: vi.fn(() => true),
    ...over
  };
  return { deps, actions: createPaneActions(deps) };
}

describe('pane actions', () => {
  it('says whether the process is split or docked, and lists the other desktops to move to', () => {
    const { actions } = setup({ visiblePanes: () => ['shell', 'page'], isDocked: (_d, p) => p === 'docked' });
    expect(actions.state('d1', 'page')).toEqual({
      split: true, docked: false, targets: [{ id: 'd2', name: 'Two' }, { id: 'd3', name: 'Three' }]
    });
    expect(actions.state('d1', 'other').split).toBe(false);
    expect(actions.state('d1', 'docked').docked).toBe(true);
  });

  it('split tiles a process beside the front; split again leaves it on its own, in front', () => {
    let panes: string[] = [];
    const { deps, actions } = setup({ visiblePanes: () => panes });
    actions.toggleSplit('d1', 'page');
    expect(deps.tile).toHaveBeenCalledWith('d1', 'page');
    panes = ['shell', 'page'];
    actions.toggleSplit('d1', 'page');
    expect(deps.closeSplit).toHaveBeenCalledWith('d1');
    expect(deps.foreground).toHaveBeenCalledWith('d1', 'page');
  });

  it('dock puts it in the drawer; docked, it comes back out and in front', () => {
    let docked = false;
    const { deps, actions } = setup({ isDocked: () => docked });
    actions.toggleDock('d1', 'page');
    expect(deps.dock).toHaveBeenCalledWith('d1', 'page');
    docked = true;
    actions.toggleDock('d1', 'page');
    expect(deps.undock).toHaveBeenCalledWith('d1', 'page');
    expect(deps.foreground).toHaveBeenCalledWith('d1', 'page');
  });

  it('a docked terminal that can go back into the main panel does, instead of coming out on its own', () => {
    const merge = vi.fn(() => true);
    const { deps, actions } = setup({ isDocked: () => true, merge });
    actions.toggleDock('d1', 'term');
    expect(merge).toHaveBeenCalledWith('d1', 'term');
    expect(deps.undock).not.toHaveBeenCalled();
    expect(deps.foreground).not.toHaveBeenCalled();
  });

  it('move goes through the layout move, and says whether it happened', () => {
    const { deps, actions } = setup({ move: vi.fn(() => false) });
    expect(actions.moveTo('page', 'd2')).toBe(false);
    expect(deps.move).toHaveBeenCalledWith('page', 'd2');
  });
});
