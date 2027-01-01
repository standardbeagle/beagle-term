import { describe, it, expect, vi } from 'vitest';
import { createPaneActions, newTerminalPlaceFor, type PaneActionDeps } from './pane-actions';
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
      split: true, docked: false, zoomed: false, targets: [{ id: 'd2', name: 'Two' }, { id: 'd3', name: 'Three' }]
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

describe('split from a pane header', () => {
  it('Split right / Split down open a terminal by splitting THAT pane, beside or below', () => {
    const openTerminalSplit = vi.fn();
    const { actions } = setup({ openTerminalSplit });
    actions.splitNew('d1', 'shell', 'right');
    expect(openTerminalSplit).toHaveBeenLastCalledWith('d1', 'shell', { dir: 'h' }, undefined);
    actions.splitNew('d1', 'shell', 'down');
    expect(openTerminalSplit).toHaveBeenLastCalledWith('d1', 'shell', { dir: 'v' }, undefined);
  });

  it('starts the chosen program in the new half', () => {
    const openTerminalSplit = vi.fn();
    const { actions } = setup({ openTerminalSplit });
    actions.splitNew('d1', 'shell', 'down', 'codex');
    expect(openTerminalSplit).toHaveBeenLastCalledWith('d1', 'shell', { dir: 'v' }, 'codex');
  });

  it('the new terminal opens on the pane\'s host, in its directory', () => {
    const cwdOf = (id: string) => (id === 'sm-wsl' ? '/home/me/src' : undefined);
    expect(newTerminalPlaceFor({ sessionManagerId: 'sm-wsl' },
      { connectionKind: 'wsl', connectionUri: 'wsl://Ubuntu' }, cwdOf))
      .toEqual({ source: { kind: 'wsl', uri: 'wsl://Ubuntu' }, cwd: '/home/me/src' });
    // A local pane names no host; a tile with no live directory uses the one it started in.
    expect(newTerminalPlaceFor({ sessionManagerId: 'sm-local', startCwd: 'C:\\work' },
      { connectionKind: 'local', connectionUri: null }, cwdOf)).toEqual({ cwd: 'C:\\work' });
    // A page has no session: a local shell in the default directory.
    expect(newTerminalPlaceFor({}, undefined, cwdOf)).toEqual({});
    expect(newTerminalPlaceFor(undefined, undefined, cwdOf)).toEqual({});
  });

  it('a terminal tile names itself, so the daemon opens the split where that terminal is now', () => {
    // A shell that has cd'd (or come through a live upgrade) is somewhere its session and its start directory are
    // not: only the daemon can read it, so the tile's daemon id goes along and the page's directory is the fallback.
    const cwdOf = () => '/home/me';
    expect(newTerminalPlaceFor({ sessionManagerId: 'sm-tile', startCwd: '/work/start', type: 'pty', daemonProcessId: 'p-1' },
      { connectionKind: 'local', connectionUri: null }, cwdOf)).toEqual({ cwd: '/home/me', cwdOf: 'p-1' });
    // A PowerShell tab is its own session: its runspace's directory is where it is.
    expect(newTerminalPlaceFor({ sessionManagerId: 'sm-tab', type: 'powershell', daemonProcessId: 'p-2' },
      { connectionKind: 'local', connectionUri: null }, cwdOf)).toEqual({ cwd: '/home/me' });
    // A tile not yet bound to a daemon process has nothing to name.
    expect(newTerminalPlaceFor({ sessionManagerId: 'sm-tile', startCwd: '/work/start', type: 'pty' },
      { connectionKind: 'local', connectionUri: null }, () => undefined)).toEqual({ cwd: '/work/start' });
  });
});

describe('zoom from a pane header', () => {
  it('says which pane the layout is zoomed to, and toggles it there', () => {
    const zoom = vi.fn();
    const { actions } = setup({ visiblePanes: () => ['a', 'b'], zoomedPane: () => 'b', zoom });
    expect(actions.state('d1', 'b').zoomed).toBe(true);
    expect(actions.state('d1', 'a').zoomed).toBe(false);
    actions.toggleZoom('d1', 'a');
    expect(zoom).toHaveBeenCalledWith('d1', 'a');
  });
});
