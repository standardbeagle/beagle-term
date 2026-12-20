import { describe, expect, it, vi } from 'vitest';
import type { Desktop } from '$lib/types/desktop';
import { sendToDock, type DockChordDeps } from './dock-chord';

/** A shell `ps` with an inline terminal `x-inline`, and a tile whose terminal is `x-tile`. */
function setup(docked: string[] = [], front: string | null = 'ps') {
  const desktop = { id: 'd', foregroundProcessId: front,
    processes: [{ id: 'ps', type: 'powershell' }, { id: 'tile', type: 'pty' }] } as unknown as Desktop;
  const deps = {
    activeDesktop: () => desktop as Desktop | undefined,
    isDocked: (_d: string, id: string) => docked.includes(id),
    ownerOfExecution: (id: string) => ({ 'x-inline': 'ps', 'x-tile': 'tile' })[id],
    dockTerminal: vi.fn((): ReturnType<DockChordDeps['dockTerminal']> => ({ ok: true, processId: 'new-tile' })),
    dockProcess: vi.fn(),
    clearStaticOutput: vi.fn((_processId: string, _executionId: string | null) => false)
  };
  return deps;
}

describe('sendToDock', () => {
  it('docks the inline terminal in use, not the shell around it', () => {
    const deps = setup();
    expect(sendToDock(deps, { cardProcessId: null, executionId: 'x-inline' })).toEqual({ docked: true, desktopId: 'd' });
    expect(deps.dockTerminal).toHaveBeenCalledWith('x-inline');
    expect(deps.dockProcess).not.toHaveBeenCalled();
  });

  it('docks the tile whose terminal is in use, or the front when no terminal is', () => {
    let deps = setup([], 'tile');
    sendToDock(deps, { cardProcessId: null, executionId: 'x-tile' });
    expect(deps.dockProcess).toHaveBeenCalledWith('d', 'tile');
    deps = setup();
    sendToDock(deps, { cardProcessId: null, executionId: null });
    expect(deps.dockProcess).toHaveBeenCalledWith('d', 'ps');
  });

  it('says so and changes nothing for a docked card, a docked front, or an empty desktop', () => {
    for (const [deps, at] of [
      [setup(['tile']), { cardProcessId: 'tile', executionId: null }],
      [setup(['tile'], 'tile'), { cardProcessId: null, executionId: 'x-tile' }],
      [setup(['ps']), { cardProcessId: null, executionId: null }],
      [setup([], null), { cardProcessId: null, executionId: null }],
      [{ ...setup(), activeDesktop: () => undefined }, { cardProcessId: null, executionId: null }]
    ] as const) {
      expect(sendToDock(deps, at)).toMatchObject({ docked: false, title: expect.any(String) });
      expect(deps.dockProcess).not.toHaveBeenCalled();
      expect(deps.dockTerminal).not.toHaveBeenCalled();
    }
  });

  it('clears the finished block with the keyboard, and docks nothing', () => {
    const deps = setup();
    deps.clearStaticOutput.mockReturnValue(true);
    expect(sendToDock(deps, { cardProcessId: null, executionId: 'x-inline', blockId: 'x-inline' }))
      .toEqual({ docked: false, cleared: true, desktopId: 'd' });
    expect(deps.clearStaticOutput).toHaveBeenCalledWith('ps', 'x-inline');
    expect(deps.dockTerminal).not.toHaveBeenCalled();
    expect(deps.dockProcess).not.toHaveBeenCalled();
  });

  it('clears a front shell that shows only finished output, and docks it when there is nothing to clear', () => {
    const deps = setup();
    deps.clearStaticOutput.mockReturnValueOnce(true);
    expect(sendToDock(deps, { cardProcessId: null, executionId: null })).toMatchObject({ cleared: true });
    expect(deps.clearStaticOutput).toHaveBeenCalledWith('ps', null);
    expect(deps.dockProcess).not.toHaveBeenCalled();
    expect(sendToDock(deps, { cardProcessId: null, executionId: null })).toEqual({ docked: true, desktopId: 'd' });
    expect(deps.dockProcess).toHaveBeenCalledWith('d', 'ps');
  });

  it('docks a live terminal in front without asking to clear around it', () => {
    const deps = setup();
    deps.clearStaticOutput.mockReturnValue(true);
    expect(sendToDock(deps, { cardProcessId: null, executionId: 'x-inline' })).toMatchObject({ docked: true });
    expect(deps.clearStaticOutput).not.toHaveBeenCalled();
  });

  it('passes on why a terminal could not be docked', () => {
    const deps = setup();
    deps.dockTerminal.mockReturnValue({ ok: false, reason: 'This terminal has not started yet' });
    expect(sendToDock(deps, { cardProcessId: null, executionId: 'x-inline' }))
      .toMatchObject({ docked: false, detail: 'This terminal has not started yet' });
  });
});
