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

import { paneTerminalProject, processListName, processProjectName, processRowName } from './process-identity';
import { terminalPlaces } from './terminal-places.svelte';
import { processActivity } from './process-activity.svelte';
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

describe('an alias-launched agent (`cdsp -c`, which runs claude) is named by its project', () => {
  const alias = (over: Partial<DesktopProcess> = {}) => tile({
    name: 'cdsp -c', command: 'claude', daemonProcessId: 'p-alias', startCwd: '/home/u/work/ai-storyteller',
    startRepo: { state: 'repo', root: '/home/u/work/ai-storyteller', originUrl: 'github.com/acme/ai-storyteller' }, ...over
  });

  it('its row and its compact dock icon lead with the project, recorded auto or not recorded at all', () => {
    expect(processRowName(alias({ nameSource: 'auto' }))).toBe('ai-storyteller');
    expect(processRowName(alias())).toBe('ai-storyteller');
    expect(processListName(alias())).toBe('ai-storyteller');
  });

  it('a name the user chose stays', () => {
    expect(processRowName(alias({ name: 'stories', nameSource: 'user' }))).toBeNull();
    expect(processListName(alias({ name: 'stories', nameSource: 'user' }))).toBe('stories');
  });

  it('with no directory recorded (docked from an older block), the daemon\'s project names it', () => {
    processActivity.apply({ processId: 'p-old', state: 'working', agent: 'claude', project: { key: 'k', name: 'acme-2020' } });
    const old = tile({ name: 'cdsp -c', command: 'claude', daemonProcessId: 'p-old' });
    expect(processRowName(old)).toBe('acme-2020');
    // A push says nothing about the project and does not take it away.
    processActivity.apply({ processId: 'p-old', state: 'idle', agent: 'claude' });
    expect(processRowName(old)).toBe('acme-2020');
  });
});

describe('paneTerminalProject (a shell pane titled by the terminal in front of it)', () => {
  it("names the inline terminal's own project and branch, as its daemon placed it, when it is not the shell's", () => {
    terminalPlaces.note('dp-agent', { project: { key: 'origin:github.com/acme/tool', name: 'tool', branch: 'fix/deploy' }, folder: null });
    expect(paneTerminalProject('dp-agent', 'site')).toBe('tool · fix/deploy');
    terminalPlaces.forget('dp-agent');
  });

  it("leaves the shell's title alone when the terminal is in the shell's project, in none, or not placed yet", () => {
    terminalPlaces.note('dp-same', { project: { key: 'origin:github.com/acme/site', name: 'site', branch: 'main' }, folder: null });
    expect(paneTerminalProject('dp-same', 'site')).toBeNull();
    terminalPlaces.note('dp-folder', { project: null, folder: 'tmp/scratch' });
    expect(paneTerminalProject('dp-folder', 'site')).toBeNull();
    expect(paneTerminalProject('dp-unknown', 'site')).toBeNull();
    expect(paneTerminalProject(undefined, 'site')).toBeNull();
    terminalPlaces.clear();
  });
});
