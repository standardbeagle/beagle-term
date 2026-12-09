/**
 * A pane's title names its project (`processProjectName`): the Projects list's name for the
 * repository the process runs in, else the last folder of its cwd — never a second derivation.
 */
import { describe, it, expect, vi } from 'vitest';

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: vi.fn(() => () => {}),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {}),
  getConnectionStatus: vi.fn(() => 'connected')
}));

import { processProjectName, processRowName } from './process-identity';
import type { DesktopProcess } from '$lib/types/desktop';

const tile = (over: Partial<DesktopProcess>): DesktopProcess => ({
  id: 't1', name: 'claude', type: 'pty', command: 'claude', state: 'running', startedAt: '', ...over
} as DesktopProcess);

describe('processProjectName', () => {
  it('names a repository as the Projects list does: the origin\'s repo name, not the folder', () => {
    expect(processProjectName(tile({
      startCwd: '/home/u/work/bt-wt-7/src',
      startRepo: { state: 'repo', root: '/home/u/work/bt-wt-7', mainRoot: '/home/u/work/bt', originUrl: 'github.com/acme/beagle-term' }
    }))).toBe('beagle-term');
  });

  it('a repository with no origin is named by its main checkout', () => {
    expect(processProjectName(tile({
      startCwd: '/home/u/work/wt/src',
      startRepo: { state: 'repo', root: '/home/u/work/wt', mainRoot: '/home/u/work/agnt' }
    }))).toBe('agnt');
  });

  it('outside any repository it is the cwd\'s last folder', () => {
    expect(processProjectName(tile({ startCwd: 'C:\\Users\\me\\scratch\\', startRepo: { state: 'none' } }))).toBe('scratch');
  });

  it('a web page, or a process that says nowhere, has none', () => {
    expect(processProjectName(tile({ type: 'browser', command: 'http://localhost:5173/' }))).toBeNull();
    expect(processProjectName(tile({}))).toBeNull();
  });
});

describe('processRowName (a Sessions row, the same derivation as the pane title)', () => {
  it('a terminal named only after its command line (an alias for claude) is named by its project', () => {
    expect(processRowName(tile({
      name: 'cdsp -c', command: 'cdsp -c', startCwd: '/home/u/work/track', startRepo: { state: 'none' }
    }))).toBe('track');
    expect(processRowName(tile({ name: 'cdsp -c', command: 'cdsp -c', startCwd: '/home/u/work/track' })))
      .toBe(processProjectName(tile({ startCwd: '/home/u/work/track' })));
  });

  it('a name someone chose is kept; a shell, or a terminal that says nowhere, keeps its own', () => {
    expect(processRowName(tile({ name: 'release build', command: 'cdsp -c', startCwd: '/home/u/work/track' }))).toBeNull();
    expect(processRowName(tile({ type: 'powershell', name: 'PS', command: 'pwsh', startCwd: '/x/y' }))).toBeNull();
    expect(processRowName(tile({ name: 'cdsp -c', command: 'cdsp -c' }))).toBeNull();
  });
});
