import { describe, expect, it, vi } from 'vitest';
import type { Desktop, DesktopProcess } from '$lib/types/desktop';
import { applyWindowCommand, locateProcess, type WindowCommandDeps } from './window-commands';

const proc = (id: string, daemonProcessId?: string): DesktopProcess =>
  ({ id, daemonProcessId, type: 'pty', name: id, command: id, state: 'running', startedAt: '' }) as DesktopProcess;
const desk = (id: string, processes: DesktopProcess[]): Desktop =>
  ({ id, name: id, processes, foregroundProcessId: null, outputStream: [], createdAt: '' }) as Desktop;

function deps(over: Partial<WindowCommandDeps> = {}): WindowCommandDeps {
  const desktops = [desk('d1', [proc('a', 'proc-a'), proc('b')]), desk('d2', [proc('c')])];
  return {
    desktops: () => desktops,
    activeDesktopId: () => 'd1',
    renameProcess: vi.fn(),
    splitWith: vi.fn(),
    closeSplit: vi.fn(),
    openReport: vi.fn(),
    ...over
  };
}

describe('window commands', () => {
  it('finds a process by desktop id or daemon id', () => {
    const d = deps().desktops();
    expect(locateProcess(d, 'proc-a')).toEqual({ desktopId: 'd1', processId: 'a' });
    expect(locateProcess(d, 'c')).toEqual({ desktopId: 'd2', processId: 'c' });
    expect(locateProcess(d, 'zzz')).toBeUndefined();
    expect(locateProcess(d, undefined as unknown as string)).toBeUndefined();
    expect(locateProcess(d, '')).toBeUndefined();
  });
  it('renames by daemon id and rejects empty names and unknown terminals', () => {
    const d = deps();
    expect(applyWindowCommand({ cmd: 'rename', process: 'proc-a', name: ' build ' }, d)).toBeUndefined();
    expect(d.renameProcess).toHaveBeenCalledWith('d1', 'a', 'build');
    expect(applyWindowCommand({ cmd: 'rename', process: 'a', name: '  ' }, d)).toMatch(/name/);
    expect(applyWindowCommand({ cmd: 'rename', process: 'nope', name: 'x' }, d)).toMatch(/no terminal/);
  });
  it('refuses to rename the console, which has one name everywhere', () => {
    const d = deps();
    const desktops = d.desktops().map((x) => ({ ...x, processes: x.processes.map((p) => (p.id === 'a' ? { ...p, cliRole: 'cli' as const } : p)) }));
    expect(applyWindowCommand({ cmd: 'rename', process: 'a', name: 'build' }, { ...d, desktops: () => desktops })).toMatch(/console/);
    expect(d.renameProcess).not.toHaveBeenCalled();
  });
  it('splits beside a terminal on the active desktop, and refuses one from another desktop', () => {
    const d = deps();
    expect(applyWindowCommand({ cmd: 'split', process: 'b' }, d)).toBeUndefined();
    expect(d.splitWith).toHaveBeenCalledWith('d1', 'b');
    expect(applyWindowCommand({ cmd: 'split', process: 'c', desktop: 'd1' }, d)).toMatch(/on that desktop/);
    expect(applyWindowCommand({ cmd: 'split' }, d)).toMatch(/needs a terminal/);
  });
  it('opens the problem report', () => {
    const d = deps();
    expect(applyWindowCommand({ cmd: 'report' }, d)).toBeUndefined();
    expect(d.openReport).toHaveBeenCalled();
  });
  it('opens Send feedback with the CLI text, bounded', () => {
    const openFeedback = vi.fn();
    const d = deps({ openFeedback });
    expect(applyWindowCommand({ cmd: 'feedback', text: 'x'.repeat(5000) }, d)).toBeUndefined();
    expect(openFeedback).toHaveBeenCalledWith('x'.repeat(4000));
    expect(applyWindowCommand({ cmd: 'feedback' }, deps())).toMatch(/needs a window/);
  });
  it('closes no split for a terminal that is not here', () => {
    const d = deps();
    expect(applyWindowCommand({ cmd: 'split', process: 'ghost', off: true }, d)).toMatch(/no terminal/);
    expect(applyWindowCommand({ cmd: 'split', process: '', off: true }, d)).toMatch(/no terminal/);
    expect(d.closeSplit).not.toHaveBeenCalled();
  });

  it('closes the split with off', () => {
    const d = deps();
    expect(applyWindowCommand({ cmd: 'split', off: true }, d)).toBeUndefined();
    expect(d.closeSplit).toHaveBeenCalledWith('d1');
  });
});
