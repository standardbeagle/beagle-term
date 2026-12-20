import { describe, it, expect, beforeEach, vi } from 'vitest';

const host = vi.hoisted(() => ({
  tryRequest: vi.fn(),
  noteLaunched: vi.fn(),
  failure: undefined as { kind: string } | undefined
}));
vi.mock('./rpc', () => ({ tryRequest: host.tryRequest }));
vi.mock('./session-manager.svelte', () => ({
  sessionManagerStore: { getSessionManager: () => ({ lastFailure: host.failure }), noteLaunched: host.noteLaunched }
}));

import { launchAsking, launchConfirms, launchConfirmText, parseLaunchConfirm, programOf, whereWords } from './launch-confirm.svelte';

describe('sm:exec:confirm off the wire', () => {
  const wire = { route: 'confirm', reason: 'after-failed-cd', verb: 'cd', cwd: '/home/dev/work/core/agnt', sessionId: 'sm-1', clientExecutionId: 'pending-1' };

  it('reads the question, naming the program from the line the user typed', () => {
    expect(parseLaunchConfirm(wire, 'claude --resume')).toEqual({
      executionId: 'pending-1', sessionManagerId: 'sm-1', program: 'claude', verb: 'cd', cwd: '/home/dev/work/core/agnt'
    });
  });

  it('refuses anything malformed or with a reason it does not know', () => {
    expect(parseLaunchConfirm(null, 'claude')).toBeNull();
    expect(parseLaunchConfirm({ ...wire, clientExecutionId: undefined }, 'claude')).toBeNull();
    expect(parseLaunchConfirm({ ...wire, cwd: '' }, 'claude')).toBeNull();
    expect(parseLaunchConfirm({ ...wire, reason: 'something-else' }, 'claude')).toBeNull();
  });

  it('falls back to "cd" for a missing verb', () => {
    expect(parseLaunchConfirm({ ...wire, verb: undefined }, 'agy')?.verb).toBe('cd');
  });
});

describe('the words', () => {
  it('names the program by its first word, without a path', () => {
    expect(programOf('claude')).toBe('claude');
    expect(programOf('  /usr/local/bin/agy --flag')).toBe('agy');
    expect(programOf('C:\\tools\\vim.exe file')).toBe('vim.exe');
    expect(programOf('"/opt/my tool/x"')).toBe('x');
    expect(programOf('')).toBe('the program');
  });

  it('says where in words, home shortened by the session\'s own home, with the host when not local', () => {
    expect(whereWords('/home/dev/work/core/agnt', { home: '/home/dev' })).toBe('in ~/work/core/agnt');
    expect(whereWords('/srv/app', { home: '/home/dev' })).toBe('in /srv/app');
    expect(whereWords('/home/dev/src', { home: '/home/dev', host: 'buildhost' })).toBe('in ~/src on buildhost');
    // Without the session's home nothing is collapsed.
    expect(whereWords('/home/dev/src')).toBe('in /home/dev/src');
    // A Windows session collapses case-insensitively.
    expect(whereWords('C:\\Users\\Dev\\src', { home: 'c:\\users\\dev', platform: 'Win32NT' })).toBe('in ~\\src');
  });

  it('asks "Last cd failed. Start claude in ~/… anyway?"', () => {
    expect(launchConfirmText({ program: 'claude', verb: 'cd', cwd: '/home/dev/work/core/agnt' }, { home: '/home/dev' }))
      .toBe('Last cd failed. Start claude in ~/work/core/agnt anyway?');
    expect(launchConfirmText({ program: 'agy', verb: 'Set-Location', cwd: '/home/dev' }, { home: '/home/dev', host: 'wsl' }))
      .toBe('Last Set-Location failed. Start agy in ~ on wsl anyway?');
  });
});

describe('the question per session', () => {
  beforeEach(() => launchConfirms.reset());
  const q = (executionId: string, sessionManagerId = 'sm-1') =>
    ({ executionId, sessionManagerId, program: 'claude', verb: 'cd', cwd: '/home/dev' });

  it('is held per session manager until closed', () => {
    expect(launchConfirms.of('sm-1')).toBeUndefined();
    launchConfirms.open(q('p1'));
    expect(launchConfirms.of('sm-1')?.executionId).toBe('p1');
    expect(launchConfirms.of('sm-2')).toBeUndefined();
    expect(launchConfirms.close('p1')?.executionId).toBe('p1');
    expect(launchConfirms.of('sm-1')).toBeUndefined();
    expect(launchConfirms.close('p1')).toBeUndefined();
  });

  it('a second launch on the same session replaces the first, which is dropped', () => {
    const drop = vi.fn();
    launchConfirms.open({ ...q('p1'), drop });
    launchConfirms.open(q('p3', 'sm-2'));
    expect(drop).not.toHaveBeenCalled();
    launchConfirms.open(q('p2'));
    expect(drop).toHaveBeenCalledTimes(1);
    expect(launchConfirms.of('sm-1')?.executionId).toBe('p2');
  });
});

describe('a launch that is no command line (/claude, /x)', () => {
  const confirm = { reason: 'after-failed-cd', verb: 'cd', cwd: '/home/dev' };
  const start = vi.fn();
  beforeEach(() => {
    launchConfirms.reset();
    vi.clearAllMocks();
    host.failure = { kind: 'folder-change' };
    host.tryRequest.mockResolvedValue({ ok: true, value: { confirm } });
  });

  it.each([undefined, { kind: 'failed' }])('starts at once, asking no one, when the last verdict is %o', async (failure) => {
    host.failure = failure;
    await launchAsking('sm-1', 'claude', start);
    expect(start).toHaveBeenCalledTimes(1);
    expect(host.tryRequest).not.toHaveBeenCalled();
  });

  it('asks when the daemon says so, and starts only on Start', async () => {
    await launchAsking('sm-1', 'claude', start);
    expect(start).not.toHaveBeenCalled();
    const open = launchConfirms.of('sm-1')!;
    expect(open).toMatchObject({ program: 'claude', cwd: '/home/dev' });
    open.start!();
    expect(start).toHaveBeenCalledTimes(1);
    expect(host.tryRequest).toHaveBeenLastCalledWith('sm:launch-check', { sessionManagerId: 'sm-1', launchConfirmed: true }, expect.anything());
    expect(host.noteLaunched).toHaveBeenCalledWith('sm-1');
  });

  it.each([{ ok: true, value: { confirm: null } }, { ok: false, error: 'Unknown method' }])('starts when there is nothing to ask: %o', async (reply) => {
    host.tryRequest.mockResolvedValue(reply);
    await launchAsking('sm-1', 'claude', start);
    expect(start).toHaveBeenCalledTimes(1);
    expect(launchConfirms.of('sm-1')).toBeUndefined();
  });

  it('never asks when the line named the folder', async () => {
    await launchAsking('sm-1', 'claude', start, { confirmed: true });
    expect(start).toHaveBeenCalledTimes(1);
    expect(launchConfirms.of('sm-1')).toBeUndefined();
  });
});
