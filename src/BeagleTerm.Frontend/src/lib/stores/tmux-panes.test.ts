import { describe, it, expect, vi } from 'vitest';

/**
 * The fake tmux's window side: a pane an agent opens with `tmux split-window` appears as a tile on
 * the desktop of the terminal that opened it — bound to the running daemon process, the leader
 * keeping the focus — and is swapped, renamed and removed as the agent drives it.
 */

import { createTmuxPanes, paneName, type TmuxPanesDeps } from './tmux-panes';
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

function setup(initial: Desktop[], opts: { active?: string; split?: boolean; detached?: string[] } = {}) {
  let desktops = initial;
  const update = (id: string, fn: (d: Desktop) => Desktop) => { desktops = desktops.map((d) => (d.id === id ? fn(d) : d)); };
  const handlers = new Map<string, (p: unknown) => void>();
  let n = 0;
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
    splitPartner: vi.fn((desktopId: string) => {
      if (opts.split) return 'someone';
      const d = desktops.find((x) => x.id === desktopId);
      return d?.splitProcessId && d.splitProcessId !== d.foregroundProcessId ? d.splitProcessId : null;
    }),
    splitWith: vi.fn((desktopId: string, processId: string) => update(desktopId, (d) => ({ ...d, splitProcessId: processId }))),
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
  return { panes, deps, ctx, handlers, desktops: () => desktops, find: (id: string) => desktops.find((d) => d.id === id)! };
}

const pane = (processId: string, extra: Record<string, unknown> = {}) => ({
  processId, paneId: '%2', windowId: '@1', sessionManagerId: 'sm-1', command: '/usr/bin/bash', args: [], cwd: '/repo', ...extra
});

describe('tmux panes: paneOpened', () => {
  const leader = () => proc('lead', {
    type: 'pty', daemonProcessId: 'd-lead', sessionKey: 'ps-1', source: { kind: 'wsl', uri: 'wsl://Ubuntu' } as DesktopProcess['source']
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
    expect(deps.splitWith).toHaveBeenCalledWith('d1', 'tile-1');
    // Multi-desktop isolation: the active desktop is not where the leader is, and gets nothing.
    expect(find('d2').processes.map((p) => p.id)).toEqual(['other']);
  });

  it('opens no second split: a further teammate is a tab', () => {
    const { panes, deps, find } = setup([desktop('d1', [leader()])], { split: true });
    panes.opened({ pane: pane('d-mate'), sourceProcessId: 'd-lead' });
    expect(find('d1').processes).toHaveLength(2);
    expect(deps.splitWith).not.toHaveBeenCalled();
    expect(find('d1').foregroundProcessId).toBe('lead');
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
      foregroundProcessId: opts.foreground ?? 'lead', splitProcessId: opts.partner ? 'mate' : null
    })]);
  }

  it('swaps the tile in place for the new process, keeping the split and the focus, killing nothing', () => {
    const { panes, ctx, deps, find } = withMate({ partner: true });
    expect(panes.respawned({ pane: pane('d-mate2', { command: '/bin/bash' }), replacesProcessId: 'd-mate' })).toBe(true);

    const d1 = find('d1');
    expect(d1.processes.map((p) => p.daemonProcessId)).toEqual(['d-lead', 'd-mate2']);
    expect(ctx.removeProcess).toHaveBeenCalledWith('d1', 'mate');
    expect(d1.splitProcessId).toBe('tile-1');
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
      ['process:paneClosed', 'process:paneOpened', 'process:paneRespawned', 'process:paneTitled']);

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
