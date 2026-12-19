import { describe, it, expect, vi, beforeEach } from 'vitest';
import type { DesktopProcess } from '$lib/types/desktop';

const { state, killProcess, clearRun, closeTerminalBlock } = vi.hoisted(() => ({
  state: {
    processes: [] as Partial<DesktopProcess>[],
    running: new Set<string>(),
    clear: null as null | { label: string; removesProcess: boolean },
    docked: false
  },
  killProcess: vi.fn(),
  clearRun: vi.fn(),
  closeTerminalBlock: vi.fn()
}));

vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: {
    get desktops() { return [{ id: 'd1', processes: state.processes }]; },
    processHoldsRunningWork: (_d: string, p: string) => state.running.has(p),
    killProcess: (...a: unknown[]) => killProcess(...a),
    closeTerminalBlock: (...a: unknown[]) => closeTerminalBlock(...a)
  }
}));
vi.mock('$lib/stores/dock.svelte', () => ({ dockStore: { isDocked: () => state.docked } }));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: { getStateForProcess: () => 'connected', isRemoteProcess: () => false }
}));
vi.mock('$lib/stores/process-clear', () => ({
  clearActionFor: () => (state.clear ? { ...state.clear, run: clearRun } : null)
}));
vi.mock('$lib/stores/process-title', () => ({ processTitle: (p: DesktopProcess) => p.name }));

import { closeActFor, closeTerminalBlockAct, endProcess } from './process-close';

function proc(over: Partial<DesktopProcess>): Partial<DesktopProcess> {
  return { id: 'p1', name: 'claude', type: 'pty', state: 'running', ...over };
}

beforeEach(() => {
  state.processes = [];
  state.running = new Set();
  state.clear = null;
  killProcess.mockReset();
  clearRun.mockReset();
});

describe('closeActFor', () => {
  it('is null for a process that is not there', () => {
    expect(closeActFor('d1', 'p1')).toBeNull();
  });

  it('takes the rail menu\'s names', () => {
    state.processes = [proc({ type: 'agent' })];
    expect(closeActFor('d1', 'p1')!.label).toBe('Close (ends the agent)');
    state.processes = [proc({ connectionStatus: 'Connecting...' })];
    expect(closeActFor('d1', 'p1')!.label).toBe('Cancel connection and close');
    state.processes = [proc({})];
    expect(closeActFor('d1', 'p1')!.label).toBe('Close');
  });

  it('asks before ending running work, and ends nothing when told no', () => {
    state.processes = [proc({})];
    state.running.add('p1');
    const no = vi.fn(() => false);
    closeActFor('d1', 'p1', no)!.run();
    expect(no).toHaveBeenCalledWith('Close "claude"? This ends what it is running.');
    expect(killProcess).not.toHaveBeenCalled();

    const yes = vi.fn(() => true);
    closeActFor('d1', 'p1', yes)!.run();
    expect(killProcess).toHaveBeenCalledWith('d1', 'p1');
  });

  it('names the agent in its question', () => {
    state.processes = [proc({ type: 'agent' })];
    state.running.add('p1');
    const ask = vi.fn(() => false);
    closeActFor('d1', 'p1', ask)!.run();
    expect(ask).toHaveBeenCalledWith('Close "claude"? This ends the agent.');
  });

  it('closes what holds nothing running without asking', () => {
    state.processes = [proc({ type: 'powershell' })];
    const ask = vi.fn(() => false);
    closeActFor('d1', 'p1', ask)!.run();
    expect(ask).not.toHaveBeenCalled();
    expect(killProcess).toHaveBeenCalledWith('d1', 'p1');
  });

  it('clears an ended process instead of killing it', () => {
    state.processes = [proc({ state: 'exited' })];
    state.clear = { label: 'Close — remove this ended process from the desktop', removesProcess: true };
    const act = closeActFor('d1', 'p1', () => { throw new Error('must not ask'); })!;
    expect(act.label).toBe('Close');
    act.run();
    expect(clearRun).toHaveBeenCalled();
    expect(killProcess).not.toHaveBeenCalled();
  });
});

describe('endProcess', () => {
  it('reports whether it ended the process', () => {
    state.processes = [proc({})];
    state.running.add('p1');
    expect(endProcess('d1', 'p1', () => false)).toBe(false);
    expect(endProcess('d1', 'p1', () => true)).toBe(true);
    expect(endProcess('d1', 'missing', () => true)).toBe(false);
  });
});

describe('closeTerminalBlockAct (a running block\'s × in a shell\'s transcript)', () => {
  it('asks first, then ends the terminal and removes its block; told no, it ends nothing', () => {
    const no = vi.fn(() => false);
    closeTerminalBlockAct('e1', 'claude -c', no).run();
    expect(no).toHaveBeenCalledWith('Close "claude -c"? This ends what it is running.');
    expect(closeTerminalBlock).not.toHaveBeenCalled();

    const act = closeTerminalBlockAct('e1', 'claude -c', () => true);
    expect(act.label).toBe('Close (ends the terminal)');
    act.run();
    expect(closeTerminalBlock).toHaveBeenCalledWith('e1');
  });
});
