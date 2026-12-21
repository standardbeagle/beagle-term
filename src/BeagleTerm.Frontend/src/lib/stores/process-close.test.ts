import { describe, it, expect, vi, beforeEach } from 'vitest';
import type { DesktopProcess } from '$lib/types/desktop';

const { state, killProcess, dockProcess, clearRun, closeTerminalBlock, dockTerminal } = vi.hoisted(() => ({
  state: {
    processes: [] as Partial<DesktopProcess>[],
    running: new Set<string>(),
    clear: null as null | { label: string; removesProcess: boolean },
    docked: false
  },
  killProcess: vi.fn(),
  dockProcess: vi.fn(),
  clearRun: vi.fn(),
  closeTerminalBlock: vi.fn(),
  dockTerminal: vi.fn((_e: string) => ({ ok: true }) as { ok: boolean; reason?: string })
}));

vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: {
    get desktops() { return [{ id: 'd1', processes: state.processes }]; },
    processHoldsRunningWork: (_d: string, p: string) => state.running.has(p),
    killProcess: (...a: unknown[]) => killProcess(...a),
    dockProcess: (...a: unknown[]) => dockProcess(...a),
    closeTerminalBlock: (...a: unknown[]) => closeTerminalBlock(...a),
    dockTerminal: (e: string) => dockTerminal(e)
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
  state.docked = false;
  killProcess.mockReset();
  dockProcess.mockReset();
  clearRun.mockReset();
  closeTerminalBlock.mockReset();
  dockTerminal.mockReset();
  dockTerminal.mockReturnValue({ ok: true });
});

describe('closeActFor', () => {
  it('is null for a process that is not there', () => {
    expect(closeActFor('d1', 'p1')).toBeNull();
  });

  it('takes the rail menu\'s names for what holds nothing running', () => {
    state.processes = [proc({ type: 'agent' })];
    expect(closeActFor('d1', 'p1')!.label).toBe('Close (ends the agent)');
    state.processes = [proc({ connectionStatus: 'Connecting...' })];
    expect(closeActFor('d1', 'p1')!.label).toBe('Cancel connection and close');
    state.processes = [proc({})];
    expect(closeActFor('d1', 'p1')!.label).toBe('Close');
  });

  // panel-close.ts: the × closes a view; what runs behind it keeps running, on the dock. Nothing is asked and
  // nothing is ended. Ending is the rail menu's or the dock card's named act (endProcess, below).
  for (const type of ['pty', 'agent', 'powershell'] as const) {
    it(`closes the view onto a running ${type} by docking it: no question, no kill`, () => {
      state.processes = [proc({ type })];
      state.running.add('p1');
      const ask = vi.fn(() => true);
      const act = closeActFor('d1', 'p1', ask)!;
      expect(act.label).toBe('Close (keeps running on the dock)');
      expect(act.label).not.toMatch(/\bends?\b/);
      act.run();
      expect(ask).not.toHaveBeenCalled();
      expect(killProcess).not.toHaveBeenCalled();
      expect(dockProcess).toHaveBeenCalledWith('d1', 'p1');
    });
  }

  // Already docked, the view is already closed: Close is now the dock card's Shut down, one named question.
  it('on a docked running process, Close ends it after one question instead of docking it again', () => {
    state.processes = [proc({ type: 'agent' })];
    state.running.add('p1');
    state.docked = true;
    const ask = vi.fn(() => true);
    const act = closeActFor('d1', 'p1', ask)!;
    expect(act.label).not.toBe('Close (keeps running on the dock)');
    act.run();
    expect(dockProcess).not.toHaveBeenCalled();
    expect(ask).toHaveBeenCalledOnce();
    expect(killProcess).toHaveBeenCalledWith('d1', 'p1');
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
  it('asks once before ending running work, naming it, and ends nothing when told no', () => {
    state.processes = [proc({ type: 'agent' })];
    state.running.add('p1');
    const no = vi.fn(() => false);
    expect(endProcess('d1', 'p1', no)).toBe(false);
    expect(no).toHaveBeenCalledWith('Close "claude"? This ends the agent.');
    expect(killProcess).not.toHaveBeenCalled();
    expect(endProcess('d1', 'p1', () => true)).toBe(true);
    expect(killProcess).toHaveBeenCalledWith('d1', 'p1');
  });

  it('reports whether it ended the process', () => {
    state.processes = [proc({})];
    state.running.add('p1');
    expect(endProcess('d1', 'p1', () => false)).toBe(false);
    expect(endProcess('d1', 'p1', () => true)).toBe(true);
    expect(endProcess('d1', 'missing', () => true)).toBe(false);
  });
});

describe('closeTerminalBlockAct (a running block\'s × in a shell\'s transcript)', () => {
  // panel-close.ts: the × closes the view, never the work. The block's terminal goes to the dock, still running.
  it('docks the terminal, still running: no question, nothing ended', () => {
    const ask = vi.fn(() => true);
    const act = closeTerminalBlockAct('e1', 'claude -c', ask);
    expect(act.label).toBe('Close (keeps running on the dock)');
    act.run();
    expect(dockTerminal).toHaveBeenCalledWith('e1');
    expect(ask).not.toHaveBeenCalled();
    expect(closeTerminalBlock).not.toHaveBeenCalled();
  });

  it('a terminal that cannot be docked: asks once, naming it, then ends it; told no, it ends nothing', () => {
    dockTerminal.mockReturnValue({ ok: false, reason: 'gone' });
    const no = vi.fn(() => false);
    closeTerminalBlockAct('e1', 'claude -c', no).run();
    expect(no).toHaveBeenCalledWith('Close "claude -c"? This ends what it is running.');
    expect(closeTerminalBlock).not.toHaveBeenCalled();

    closeTerminalBlockAct('e1', 'claude -c', () => true).run();
    expect(closeTerminalBlock).toHaveBeenCalledWith('e1');
  });
});
