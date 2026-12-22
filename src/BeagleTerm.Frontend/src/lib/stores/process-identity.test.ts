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

import { processLineOf, processListName, processProjectName, processRowName } from './process-identity';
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

describe('processLineOf: a command shown beside its panels', () => {
  const at = tile({ name: 'usage-fake', command: 'usage-fake --open', startCwd: '/home/u/work/track', startRepo: { state: 'none' } });
  it('goes by its program, as its tab and "from …" call it; alone, by its project', () => {
    expect(processLineOf(at)).toMatchObject({ lead: 'track', about: 'usage-fake' });
    expect(processLineOf(at, undefined, { besidePanels: true })).toMatchObject({ lead: 'usage-fake', about: null });
  });
  it('an agent keeps its project', () => {
    processActivity.apply({ processId: 'p-beside', state: 'working', agent: 'claude' });
    expect(processLineOf({ ...at, daemonProcessId: 'p-beside' } as DesktopProcess, undefined, { besidePanels: true }).lead).toBe('track');
  });
});

describe('processLineOf: a shell whose home is not known yet', () => {
  it('claims no project, so its row does not change height a moment later', () => {
    const shell = { id: 's', name: 'PowerShell', type: 'powershell', command: 'pwsh', state: 'running', startedAt: '', source: { kind: 'local', cwd: '/home/u' } } as unknown as DesktopProcess;
    expect(processLineOf(shell)).toMatchObject({ lead: 'PowerShell', leadIsProject: false });
  });
});
