import { describe, it, expect, vi } from 'vitest';

/**
 * The fake tmux's window side: a pane an agent opens with `tmux split-window` appears as a tile on
 * the desktop of the terminal that opened it — bound to the running daemon process, the leader
 * keeping the focus — and is swapped, renamed and removed as the agent drives it.
 */

import { createTmuxPanes, paneName, splitOptions, type TmuxPanesDeps } from './tmux-panes';
import { createDesktopPanes } from './desktop-panes';
import { describeLayout, leaves, rects, type PaneLayout } from '$lib/utils/pane-layout';
import type { Desktop, DesktopProcess } from '$lib/types/desktop';

function proc(id: string, extra: Partial<DesktopProcess> = {}): DesktopProcess {
  return {
    id, type: 'powershell', name: id, command: '', args: [], sessionManagerId: 'sm-1', state: 'running',
    startedAt: new Date().toISOString(), ...extra
  } as DesktopProcess;
}

function desktop(id: string, processes: DesktopProcess[], extra: Partial<Desktop> = {}): Desktop {
  return { id, name: id, processes, foregroundProcessId: processes[0]?.id ?? null, ...extra } as Desktop;
}

function setup(initial: Desktop[], opts: { active?: string; detached?: string[]; focused?: boolean; docked?: string[] } = {}) {
  let desktops = initial;
  // The dock drawer (dock.svelte.ts): processes in it are pruned from the pane tree.
  const docked = new Set(opts.docked ?? []);
  const update = (id: string, fn: (d: Desktop) => Desktop) => { desktops = desktops.map((d) => (d.id === id ? fn(d) : d)); };
  const handlers = new Map<string, (p: unknown) => void>();
  let n = 0;
  const sent: Array<[string, Record<string, unknown>]> = [];
  // The real layout store over these desktops: what the user would see is what is asserted.
  const layouts = createDesktopPanes({
    getDesktops: () => desktops, updateDesktop: (id, fn) => update(id, fn), send: (t, p) => { sent.push([t, p]); }, storage: null,
    isDocked: (_d, id) => docked.has(id)
  });
  const ctx = {
    getDesktops: () => desktops,
    getActiveDesktopId: () => opts.active ?? desktops[0]?.id ?? null,
    ownerOf: vi.fn((processId: string) => {
      for (const d of desktops) {
        const process = d.processes.find((p) => p.id === processId);
        if (process) return { desktopId: d.id, detached: false, process };
      }
      return undefined;
    }),
    addProcess: vi.fn((desktopId: string, p: DesktopProcess) =>
      update(desktopId, (d) => ({ ...d, processes: [...d.processes, p], foregroundProcessId: p.id }))),
    removeProcess: vi.fn((desktopId: string, processId: string) =>
      update(desktopId, (d) => ({ ...d, processes: d.processes.filter((p) => p.id !== processId) }))),
    setForeground: vi.fn((desktopId: string, processId: string | null) =>
      update(desktopId, (d) => ({ ...d, foregroundProcessId: processId })))
  };
  const deps = {
    ctx,
    findDaemonProcessOwner: vi.fn((id: string) => {
      if (opts.detached?.includes(id)) return { desktopId: 'away', processId: 'x', detached: true };
      for (const d of desktops) {
        // A tile, or a prompt whose block runs it (`blk:<daemonId>` stands in for the block).
        const p = d.processes.find((x) => x.daemonProcessId === id || x.id === `blk:${id}`);
        if (p) return { desktopId: d.id, processId: p.id, detached: false };
      }
      return undefined;
    }),
    createDesktopPtyTerminal: vi.fn(() => 'exec-1'),
    adoptProcess: vi.fn(),
    bringUp: vi.fn(),
    panes: layouts,
    createDesktop: vi.fn((name: string, _host: string | undefined, o: { id: string; activate: boolean }) => {
      if (!desktops.some((d) => d.id === o.id)) desktops = [...desktops, desktop(o.id, [], { name })];
      return o.id;
    }),
    moveProcess: vi.fn((processId: string, to: string) => {
      const from = desktops.find((d) => d.processes.some((p) => p.id === processId));
      if (!from || from.id === to) return false;
      const process = from.processes.find((p) => p.id === processId)!;
      layouts.forgetProcess(from.id, processId);
      update(from.id, (d) => ({ ...d, processes: d.processes.filter((p) => p.id !== processId) }));
      update(to, (d) => ({ ...d, processes: [...d.processes, process], foregroundProcessId: d.foregroundProcessId ?? processId }));
      return true;
    }),
    isDocked: vi.fn((_d: string, id: string) => docked.has(id)),
    undock: vi.fn((_d: string, id: string) => { docked.delete(id); }),
    dock: vi.fn((_d: string, id: string) => { docked.add(id); }),
    windowFocused: vi.fn(() => opts.focused ?? true),
    lightDesktop: vi.fn(),
    renameProcess: vi.fn((desktopId: string, processId: string, name: string) =>
      update(desktopId, (d) => ({ ...d, processes: d.processes.map((p) => (p.id === processId ? { ...p, name } : p)) }))),
    daemonInstanceOf: vi.fn(() => 'inst-1'),
    on: vi.fn(<T>(type: string, handler: (payload: T) => void) => {
      handlers.set(type, handler as (p: unknown) => void);
      return () => handlers.delete(type);
    }),
    flush: vi.fn(),
    newId: () => `tile-${++n}`
  } satisfies TmuxPanesDeps;
  const panes = createTmuxPanes(deps);
  const find = (id: string) => desktops.find((d) => d.id === id)!;
  const layout = (id: string) => layouts.layoutOf(find(id));
  return { panes, deps, ctx, handlers, sent, layouts, layout, desktops: () => desktops, find, docked };
}

const pane = (processId: string, extra: Record<string, unknown> = {}) => ({
  processId, paneId: '%2', windowId: '@1', sessionManagerId: 'sm-1', command: '/usr/bin/bash', args: [], cwd: '/repo', ...extra
});

describe('tmux panes: paneOpened', () => {
  const leader = () => proc('lead', {
    type: 'pty', daemonProcessId: 'd-lead', sessionKey: 'ps-1', source: { kind: 'wsl', uri: 'wsl://Ubuntu' } as DesktopProcess['source']
  });

  describe('from a docked terminal', () => {
    it('brings it out of the drawer and lays the new pane beside it, on screen while it is in front', () => {
      // The docked claude is in front (the user clicked its dock card); a PowerShell tab is the other process.
      const { panes, deps, find, layouts, docked } = setup(
        [desktop('d1', [proc('ps'), leader()], { foregroundProcessId: 'lead' })], { docked: ['lead'] });
      expect(layouts.visibleLayout('d1')).toBeNull();

      expect(panes.opened({ pane: pane('d-agy', { command: 'agy' }), sourceProcessId: 'd-lead', split: { dir: 'h' } })).toBe(true);

      expect(deps.undock).toHaveBeenCalledWith('d1', 'lead');
      expect(docked.has('lead')).toBe(false);
      // The split is the docked terminal and its new pane — what the user is looking at — never the
      // PowerShell tab beside a pane they cannot see.
      expect(describeLayout(layouts.visibleLayout('d1')!.root)).toBe('{lead,tile-1}');
      expect(find('d1').foregroundProcessId).toBe('lead');
    });

    it('with a layout already on the desktop, the new pane goes beside the docked terminal, not into that layout\'s last pane', () => {
      const { panes, find, layouts } = setup(
        [desktop('d1', [proc('a'), proc('b'), leader()], { foregroundProcessId: 'lead' })], { docked: ['lead'] });
      layouts.addPane('d1', 'b', 'a', { dir: 'h' });
      expect(describeLayout(layouts.layoutOf(find('d1'))!.root)).toBe('{a,b}');

      panes.opened({ pane: pane('d-agy'), sourceProcessId: 'd-lead', split: { dir: 'h' } });

      const visible = layouts.visibleLayout('d1');
      expect(visible).not.toBeNull();
      expect(leaves(visible!.root)).toEqual(expect.arrayContaining(['lead', 'tile-1']));
      const lead = rects(visible).find((r) => r.id === 'lead')!;
      const mate = rects(visible).find((r) => r.id === 'tile-1')!;
      // Side by side (-h), sharing the docked terminal's old row.
      expect(mate.x).toBeCloseTo(lead.x + lead.w, 9);
      expect(mate.y).toBeCloseTo(lead.y, 9);
    });

    it('a docked placeholder that respawn-pane replaces keeps its place in the drawer', () => {
      const mate = proc('mate', { type: 'pty', daemonProcessId: 'd-cat' });
      const { panes, deps, find, docked } = setup([desktop('d1', [leader(), mate])], { docked: ['mate'] });
      expect(panes.respawned({ pane: pane('d-agent'), replacesProcessId: 'd-cat' })).toBe(true);
      const tile = find('d1').processes.find((p) => p.daemonProcessId === 'd-agent')!;
      expect(deps.dock).toHaveBeenCalledWith('d1', tile.id);
      expect(docked.has(tile.id)).toBe(true);
    });

    it('a terminal that is not docked is left where it is', () => {
      const { panes, deps } = setup([desktop('d1', [leader()])]);
      panes.opened({ pane: pane('d-mate'), sourceProcessId: 'd-lead' });
      expect(deps.undock).not.toHaveBeenCalled();
    });
  });

  it('adds a tile bound to the running process on the leader\'s desktop, focus staying on the leader', () => {
    const { panes, deps, find } = setup([desktop('d1', [leader()]), desktop('d2', [proc('other')])], { active: 'd2' });

    expect(panes.opened({ pane: pane('d-mate', { title: 'researcher' }), sourceProcessId: 'd-lead', rootProcessId: 'd-lead' })).toBe(true);

    const d1 = find('d1');
    const tile = d1.processes.find((p) => p.id === 'tile-1')!;
    expect(tile).toMatchObject({
      type: 'pty', name: 'researcher', daemonProcessId: 'd-mate', sessionManagerId: 'sm-1', daemonInstanceId: 'inst-1',
      sessionKey: 'ps-1', startCwd: '/repo', source: { kind: 'wsl', uri: 'wsl://Ubuntu' }, state: 'running'
    });
    expect(d1.foregroundProcessId).toBe('lead');
    expect(deps.createDesktopPtyTerminal).toHaveBeenCalledWith('tile-1', { command: '/usr/bin/bash', args: [] },
      { sessionManagerId: 'sm-1', attachSessionId: 'd-mate', cwd: '/repo' });
    // Known before its terminal is there, so its resizes, acks and kill go to the host it runs on.
    expect(deps.adoptProcess).toHaveBeenCalledWith('d-mate', 'sm-1', '/usr/bin/bash');
    expect(deps.adoptProcess.mock.invocationCallOrder[0]).toBeLessThan(deps.createDesktopPtyTerminal.mock.invocationCallOrder[0]);
    expect(describeLayout(find('d1').paneLayout!.root)).toBe('[lead,tile-1]');
    // Multi-desktop isolation: the active desktop is not where the leader is, and gets nothing.
    expect(find('d2').processes.map((p) => p.id)).toEqual(['other']);
  });

  it('six split-windows lay out six panes beside the leader, and select-layout tiled tiles them', () => {
    const { panes, find, layout, sent } = setup([desktop('d1', [leader()])]);
    let source = 'd-lead';
    for (const h of ['buildhost1', 'buildhost2', 'buildhost3', 'build4', 'build5', 'build6']) {
      panes.opened({ pane: pane(`d-${h}`, { title: h }), sourceProcessId: source, split: { dir: 'v' } });
      source = `d-${h}`;
    }
    expect(leaves(layout('d1')!.root)).toHaveLength(7);
    expect(find('d1').foregroundProcessId).toBe('lead');
    expect(panes.layout({ processId: 'd-lead', op: 'select-layout', layout: 'tiled' })).toBe(true);
    const boxes = rects(layout('d1'));
    expect(boxes).toHaveLength(7);
    expect(boxes.reduce((a, r) => a + r.w * r.h, 0)).toBeCloseTo(1, 9);
    // Saved with the desktop, on its host: one panes attachment.
    expect(sent.at(-1)).toEqual(['desktop:recordAttachment', expect.objectContaining({ desktopId: 'd1', kind: 'panes', id: 'panes:d1' })]);
  });

  it('honours -h, -b and -p against the pane it names', () => {
    const { panes, layout } = setup([desktop('d1', [leader()])]);
    panes.opened({ pane: pane('d-a'), sourceProcessId: 'd-lead', split: { dir: 'h', percent: 30 } });
    panes.opened({ pane: pane('d-b'), sourceProcessId: 'd-lead', split: { dir: 'v', before: true } });
    expect(describeLayout(layout('d1')!.root)).toBe('{[tile-2,lead],tile-1}');
    expect(rects(layout('d1')).find((r) => r.id === 'tile-1')!.w).toBeCloseTo(0.3, 9);
  });

  it('past the cap a further pane is a taskbar tab', () => {
    const { panes, find, layout } = setup([desktop('d1', [leader()])]);
    for (let i = 0; i < 13; i++) panes.opened({ pane: pane(`d-${i}`), sourceProcessId: 'd-lead', split: { dir: 'h' } });
    expect(find('d1').processes).toHaveLength(14);
    expect(leaves(layout('d1')!.root)).toHaveLength(12);
  });

  it('finds a leader that runs as a block in a prompt, and keys the tile on that prompt\'s session', () => {
    const { panes, find } = setup([desktop('d1', [proc('blk:d-lead', { sessionKey: undefined })])]);
    panes.opened({ pane: pane('d-mate'), sourceProcessId: 'd-lead' });
    const tile = find('d1').processes[1];
    expect(tile.sessionKey).toBe('blk:d-lead');
    expect(tile.name).toBe('bash');
  });

  it('falls back to the window\'s leader, then to the active desktop', () => {
    const { panes, find } = setup([desktop('d1', [leader()]), desktop('d2', [proc('p2')])], { active: 'd2' });
    panes.opened({ pane: pane('d-a'), sourceProcessId: 'gone', rootProcessId: 'd-lead' });
    expect(find('d1').processes.map((p) => p.daemonProcessId)).toContain('d-a');

    panes.opened({ pane: pane('d-b'), sourceProcessId: 'gone', rootProcessId: 'also-gone' });
    expect(find('d2').processes.map((p) => p.daemonProcessId)).toContain('d-b');
  });

  it('leaves a pane of a detached desktop headless rather than on whatever tab is open', () => {
    const { panes, deps, find } = setup([desktop('d1', [proc('p1')])], { detached: ['d-lead'] });
    expect(panes.opened({ pane: pane('d-mate'), sourceProcessId: 'd-lead' })).toBe(false);
    expect(find('d1').processes).toHaveLength(1);
    expect(deps.createDesktopPtyTerminal).not.toHaveBeenCalled();
  });

  it('shows a pane once, and ignores a payload with no process', () => {
    const { panes, find } = setup([desktop('d1', [leader()])]);
    panes.opened({ pane: pane('d-mate'), sourceProcessId: 'd-lead' });
    expect(panes.opened({ pane: pane('d-mate'), sourceProcessId: 'd-lead' })).toBe(false);
    expect(panes.opened({})).toBe(false);
    expect(find('d1').processes).toHaveLength(2);
  });
});

describe('tmux panes: respawn, close, title', () => {
  function withMate(opts: { partner?: boolean; foreground?: 'lead' | 'mate' } = {}) {
    const lead = proc('lead', { type: 'pty', daemonProcessId: 'd-lead', sessionKey: 'ps-1' });
    const mate = proc('mate', { type: 'pty', daemonProcessId: 'd-mate', name: 'researcher', sessionKey: 'ps-1', sessionManagerId: 'sm-1' });
    return setup([desktop('d1', [lead, mate], {
      foregroundProcessId: opts.foreground ?? 'lead',
      paneLayout: opts.partner ? { root: { kind: 'split', dir: 'h', children: [{ kind: 'leaf', id: 'lead' }, { kind: 'leaf', id: 'mate' }], sizes: [0.5, 0.5] } } as PaneLayout : null
    })]);
  }

  it('swaps the tile in place for the new process, keeping the split and the focus, killing nothing', () => {
    const { panes, ctx, deps, find } = withMate({ partner: true });
    expect(panes.respawned({ pane: pane('d-mate2', { command: '/bin/bash' }), replacesProcessId: 'd-mate' })).toBe(true);

    const d1 = find('d1');
    expect(d1.processes.map((p) => p.daemonProcessId)).toEqual(['d-lead', 'd-mate2']);
    expect(ctx.removeProcess).toHaveBeenCalledWith('d1', 'mate');
    expect(leaves(d1.paneLayout!.root)).toEqual(['lead', 'tile-1']);
    expect(d1.foregroundProcessId).toBe('lead');
    // The name it had stays when the respawn brings no title.
    expect(d1.processes[1].name).toBe('researcher');
    expect(deps.createDesktopPtyTerminal).toHaveBeenCalledWith('tile-1', expect.anything(),
      expect.objectContaining({ attachSessionId: 'd-mate2' }));
  });

  it('a respawned foreground tile stays in front', () => {
    const { panes, find } = withMate({ foreground: 'mate' });
    panes.respawned({ pane: pane('d-mate2'), replacesProcessId: 'd-mate' });
    expect(find('d1').foregroundProcessId).toBe('tile-1');
  });

  it('a respawn of a pane with no tile opens one', () => {
    const { panes, find } = withMate();
    panes.respawned({ pane: pane('d-new'), replacesProcessId: 'd-unknown' });
    expect(find('d1').processes.map((p) => p.daemonProcessId)).toContain('d-new');
  });

  it('a closed pane takes its tile away', () => {
    const { panes, ctx, find } = withMate();
    expect(panes.closed({ processId: 'd-mate', paneId: '%2' })).toBe(true);
    expect(ctx.removeProcess).toHaveBeenCalledWith('d1', 'mate');
    expect(find('d1').processes.map((p) => p.id)).toEqual(['lead']);
    expect(panes.closed({ processId: 'd-mate' })).toBe(false);
  });

  it('never removes a prompt whose block runs the closed process', () => {
    const { panes, ctx } = setup([desktop('d1', [proc('blk:d-lead')])]);
    expect(panes.closed({ processId: 'd-lead' })).toBe(false);
    expect(ctx.removeProcess).not.toHaveBeenCalled();
  });

  it('a titled pane renames its tile', () => {
    const { panes, deps, find } = withMate();
    expect(panes.titled({ processId: 'd-mate', title: ' tester ' })).toBe(true);
    expect(deps.renameProcess).toHaveBeenCalledWith('d1', 'mate', 'tester');
    expect(find('d1').processes[1].name).toBe('tester');
    expect(panes.titled({ processId: 'd-mate', title: 'tester' })).toBe(false);
    expect(panes.titled({ processId: 'd-mate', title: '' })).toBe(false);
    expect(panes.titled({ processId: 'nope', title: 'x' })).toBe(false);
  });
});

describe('tmux panes: subscription', () => {
  it('handles the four messages and paints only when something changed', () => {
    const { panes, deps, handlers } = setup([desktop('d1', [proc('lead', { type: 'pty', daemonProcessId: 'd-lead' })])]);
    const unsubs = panes.subscribe();
    expect([...handlers.keys()].sort()).toEqual(
      ['process:paneClosed', 'process:paneLayout', 'process:paneOpened', 'process:paneRespawned', 'process:paneTitled',
        'process:windowOpened']);

    handlers.get('process:paneTitled')!({ processId: 'nobody', title: 'x' });
    expect(deps.flush).not.toHaveBeenCalled();
    handlers.get('process:paneOpened')!({ pane: pane('d-mate'), sourceProcessId: 'd-lead' });
    expect(deps.flush).toHaveBeenCalledTimes(1);

    unsubs.forEach((u) => u());
    expect(handlers.size).toBe(0);
  });
});

describe('paneName', () => {
  it('is the title, else the program\'s file name', () => {
    expect(paneName({ title: 'lead', command: '/bin/bash' })).toBe('lead');
    expect(paneName({ title: '  ', command: 'C:\\Program Files\\Git\\bin\\bash.exe' })).toBe('bash');
    expect(paneName({ command: '/usr/local/bin/claude' })).toBe('claude');
    expect(paneName({})).toBe('terminal');
  });
});

describe('splitOptions', () => {
  it('maps split-window flags, -v by default', () => {
    expect(splitOptions(undefined)).toEqual({ dir: 'v', before: false, full: false });
    expect(splitOptions({ dir: 'h', before: true, percent: 25, full: true })).toEqual({ dir: 'h', before: true, full: true, share: 0.25 });
    expect(splitOptions({ percent: 0 })).not.toHaveProperty('share');
  });
});

describe('tmux panes: layout commands', () => {
  function grid() {
    const ps = ['a', 'b', 'c', 'd'].map((id) => proc(id, { type: 'pty', daemonProcessId: `d-${id}` }));
    const env = setup([desktop('d1', ps), desktop('d2', [proc('x', { type: 'pty', daemonProcessId: 'd-x' })])]);
    env.layouts.setLayout('d1', { root: { kind: 'split', dir: 'h', children: ps.map((p) => ({ kind: 'leaf', id: p.id })), sizes: [0.25, 0.25, 0.25, 0.25] } });
    env.panes.layout({ processId: 'd-a', op: 'select-layout', layout: 'tiled' });
    return env;
  }

  it('select-layout re-arranges, and takes in panes that were tabs', () => {
    const { panes, layout, layouts } = grid();
    expect(describeLayout(layout('d1')!.root)).toBe('[{a,b},{c,d}]');
    layouts.forgetProcess('d1', 'd');
    expect(leaves(layout('d1')!.root)).toEqual(['a', 'b', 'c']);
    panes.layout({ processId: 'd-a', op: 'select-layout', layout: 'even-horizontal', panes: ['d-a', 'd-b', 'd-c', 'd-d'] });
    expect(describeLayout(layout('d1')!.root)).toBe('{a,b,c,d}');
    expect(panes.layout({ processId: 'd-a', op: 'select-layout', layout: 'spiral' })).toBe(false);
  });

  it('select-pane -t focuses; -L/-R/-U/-D moves to the neighbour', () => {
    const { panes, find } = grid();
    panes.layout({ processId: 'd-d', op: 'focus' });
    expect(find('d1').foregroundProcessId).toBe('d');
    panes.layout({ processId: 'd-d', op: 'select-dir', direction: 'U' });
    expect(find('d1').foregroundProcessId).toBe('b');
  });

  it('resize-pane -Z zooms; -x sets a width; -R grows by cells', () => {
    const { panes, layout } = grid();
    panes.layout({ processId: 'd-c', op: 'zoom' });
    expect(rects(layout('d1'))).toEqual([{ id: 'c', x: 0, y: 0, w: 1, h: 1 }]);
    panes.layout({ processId: 'd-c', op: 'zoom' });
    panes.layout({ processId: 'd-a', op: 'resize-to', axis: 'x', percent: 70 });
    expect(rects(layout('d1')).find((r) => r.id === 'a')!.w).toBeCloseTo(0.7, 9);
    const before = rects(layout('d1')).find((r) => r.id === 'c')!.w;
    panes.layout({ processId: 'd-c', op: 'resize', direction: 'R', cells: 10, paneCols: 40 });
    expect(rects(layout('d1')).find((r) => r.id === 'c')!.w).toBeGreaterThan(before);
  });

  it('swap-pane exchanges places; join-pane brings a pane from another desktop', () => {
    const { panes, layout, find } = grid();
    panes.layout({ processId: 'd-a', op: 'swap', otherProcessId: 'd-d' });
    expect(leaves(layout('d1')!.root)).toEqual(['d', 'b', 'c', 'a']);
    expect(panes.layout({ processId: 'd-x', op: 'join', otherProcessId: 'd-b', split: { dir: 'h' } })).toBe(true);
    expect(find('d2').processes).toHaveLength(0);
    expect(leaves(layout('d1')!.root)).toContain('x');
  });

  it('join-pane within one desktop moves the pane: it leaves its place and splits the target', () => {
    const { panes, layout } = grid();
    const before = leaves(layout('d1')!.root).length;
    expect(panes.layout({ processId: 'd-a', op: 'join', otherProcessId: 'd-d', split: { dir: 'v' } })).toBe(true);
    const after = layout('d1')!;
    expect(leaves(after.root)).toHaveLength(before);
    const a = rects(after).find((r) => r.id === 'a')!;
    const d = rects(after).find((r) => r.id === 'd')!;
    // Below d, sharing its column.
    expect(a.x).toBeCloseTo(d.x, 9);
    expect(a.y).toBeGreaterThan(d.y);
  });
});

describe('tmux panes: windowOpened (new-window, break-pane)', () => {
  const leader = () => proc('lead', {
    type: 'pty', daemonProcessId: 'd-lead', sessionKey: 'ps-1', source: { kind: 'wsl', uri: 'wsl://Ubuntu' } as DesktopProcess['source']
  });

  it('opens the host\'s desktop as a tab, on that host, with the new pane on it, active when focused', () => {
    const { panes, deps, find } = setup([desktop('d1', [leader()])]);
    expect(panes.windowOpened({ desktop: { id: 'w1', name: 'fleet' }, pane: pane('d-htop', { command: 'htop' }), sourceProcessId: 'd-lead' })).toBe(true);
    expect(deps.createDesktop).toHaveBeenCalledWith('fleet', 'wsl://Ubuntu', { id: 'w1', activate: true });
    expect(find('w1').processes.map((p) => p.daemonProcessId)).toEqual(['d-htop']);
    expect(deps.lightDesktop).not.toHaveBeenCalled();
  });

  it('lights the tab instead of switching when the window has no focus; -d does neither', () => {
    const away = setup([desktop('d1', [leader()])], { focused: false });
    away.panes.windowOpened({ desktop: { id: 'w1', name: 'fleet' }, sourceProcessId: 'd-lead' });
    expect(away.deps.createDesktop).toHaveBeenCalledWith('fleet', 'wsl://Ubuntu', { id: 'w1', activate: false });
    expect(away.deps.lightDesktop).toHaveBeenCalledWith('w1', expect.stringContaining('fleet'));

    const quiet = setup([desktop('d1', [leader()])]);
    quiet.panes.windowOpened({ desktop: { id: 'w2', name: 'bg' }, sourceProcessId: 'd-lead', detached: true });
    expect(quiet.deps.createDesktop).toHaveBeenCalledWith('bg', 'wsl://Ubuntu', { id: 'w2', activate: false });
    expect(quiet.deps.lightDesktop).not.toHaveBeenCalled();
  });

  it('break-pane moves the tile to the new desktop, out of the old layout', () => {
    const mate = proc('mate', { type: 'pty', daemonProcessId: 'd-mate' });
    const { panes, find, layouts } = setup([desktop('d1', [leader(), mate])]);
    layouts.addPane('d1', 'mate', 'lead', { dir: 'h' });
    panes.windowOpened({ desktop: { id: 'w1', name: 'solo' }, movedProcessId: 'd-mate', sourceProcessId: 'd-mate' });
    expect(find('d1').processes.map((p) => p.id)).toEqual(['lead']);
    expect(find('d1').paneLayout).toBeNull();
    expect(find('w1').processes.map((p) => p.id)).toEqual(['mate']);
  });

  it('a second notice for the same window adds nothing; a source on a detached desktop is headless', () => {
    const env = setup([desktop('d1', [leader()])]);
    env.panes.windowOpened({ desktop: { id: 'w1', name: 'fleet' }, sourceProcessId: 'd-lead' });
    env.panes.windowOpened({ desktop: { id: 'w1', name: 'fleet' }, sourceProcessId: 'd-lead' });
    expect(env.desktops().filter((d) => d.id === 'w1')).toHaveLength(1);
    expect(env.deps.lightDesktop).not.toHaveBeenCalled();

    const headless = setup([desktop('d1', [leader()])], { detached: ['d-away'] });
    expect(headless.panes.windowOpened({ desktop: { id: 'w9' }, sourceProcessId: 'd-away' })).toBe(false);
    expect(headless.deps.createDesktop).not.toHaveBeenCalled();
  });
});

describe('tmux panes: adopt (the dock\'s Unplaced section)', () => {
  it('shows a running terminal as a pane beside the one in front, on its host, and focuses it', () => {
    const { panes, deps, find } = setup([desktop('d1', [proc('lead', { type: 'pty' })]), desktop('d2', [proc('other')])]);
    const source = { kind: 'workspace', uri: 'workspace://beagle@buildhost3' } as DesktopProcess['source'];

    expect(panes.adopt('d1', pane('d-stats', { title: 'stats: buildhost3', command: 'ssh', args: ['buildhost3', 'top'] }), source)).toBe(true);

    const tile = find('d1').processes.find((p) => p.id === 'tile-1')!;
    expect(tile).toMatchObject({
      type: 'pty', name: 'stats: buildhost3', daemonProcessId: 'd-stats', command: 'ssh', args: ['buildhost3', 'top'],
      source: { kind: 'workspace', uri: 'workspace://beagle@buildhost3' }
    });
    expect(find('d1').foregroundProcessId).toBe('tile-1');
    // Beside, not underneath: `{}` is side by side, `[]` a stack.
    expect(describeLayout(find('d1').paneLayout!.root)).toBe('{lead,tile-1}');
    expect(deps.createDesktopPtyTerminal).toHaveBeenCalledWith('tile-1', { command: 'ssh', args: ['buildhost3', 'top'] },
      { sessionManagerId: 'sm-1', attachSessionId: 'd-stats', cwd: '/repo' });
    expect(find('d2').processes.map((p) => p.id)).toEqual(['other']);
  });

  it('focuses a terminal that is already on a tab instead of showing it twice', () => {
    const { panes, ctx, find } = setup([desktop('d1', [proc('lead'), proc('t', { type: 'pty', daemonProcessId: 'd-x' })])]);
    expect(panes.adopt('d1', pane('d-x'))).toBe(true);
    expect(find('d1').processes).toHaveLength(2);
    expect(ctx.setForeground).toHaveBeenLastCalledWith('d1', 't');
  });

  it('a read-only terminal\'s tile says so, so a restart casualty of it never offers to run it again', () => {
    const { panes, find } = setup([desktop('d1', [proc('lead', { type: 'pty' })])]);
    expect(panes.adopt('d1', pane('d-web', { title: 'web', command: 'web', args: [], readonly: true }))).toBe(true);
    expect(find('d1').processes.find((p) => p.id === 'tile-1')).toMatchObject({ daemonProcessId: 'd-web', readonly: true });
    expect(panes.adopt('d1', pane('d-top', { command: 'top' }))).toBe(true);
    expect(find('d1').processes.find((p) => p.daemonProcessId === 'd-top')?.readonly).toBeUndefined();
  });

  it('a terminal whose session the window does not know is brought up on its host, as after a reload', () => {
    const { panes, deps, find } = setup([desktop('d1', [proc('lead')])]);
    const source = { kind: 'ssh', uri: 'workspace://u@box:22' } as DesktopProcess['source'];
    expect(panes.adopt('d1', pane('d-y', { sessionManagerId: undefined }), source)).toBe(true);
    const tile = find('d1').processes.find((p) => p.id === 'tile-1')!;
    expect(tile).toMatchObject({ daemonProcessId: 'd-y', source });
    expect(tile.sessionManagerId).toBeUndefined();
    expect(find('d1').foregroundProcessId).toBe('tile-1');
    // Nothing is attached before the tile's session is connected: it would be asked of this computer.
    expect(deps.createDesktopPtyTerminal).not.toHaveBeenCalled();
    expect(deps.bringUp).toHaveBeenCalledWith('d1', expect.objectContaining({ id: 'tile-1' }));
  });
});
