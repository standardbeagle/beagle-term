import { describe, it, expect, vi, beforeEach } from 'vitest';

const mockTryRequest = vi.fn();
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));

import { resolveLaunch, launchArgv, spawnedLaunch, LAUNCH_NOT_CHECKED } from './launch';

beforeEach(() => mockTryRequest.mockReset());

describe('resolveLaunch', () => {
  it('asks the host that will run the line, in the directory it will run in', async () => {
    mockTryRequest.mockResolvedValue({ ok: true, value: { argv: ['claude', '--dangerously-skip-permissions'] } });
    expect(await resolveLaunch('cdsp', { sessionManagerId: 'sm-wsl', cwd: '/w' }))
      .toEqual(['claude', '--dangerously-skip-permissions']);
    expect(mockTryRequest).toHaveBeenCalledWith(
      'pty:resolveLaunch', { command: 'cdsp', sessionManagerId: 'sm-wsl', cwd: '/w' }, expect.anything());
  });

  // Without a session the request would run on the local default — the wrong host for a remote pane.
  it('does not ask without a session, nor for an empty line', async () => {
    expect(await resolveLaunch('htop')).toBeNull();
    expect(await resolveLaunch('  ', { sessionManagerId: 'sm-1' })).toBeNull();
    expect(mockTryRequest).not.toHaveBeenCalled();
  });

  it('is null when the host fails or answers with nothing usable', async () => {
    for (const outcome of [
      { ok: false, error: new Error('x') },
      { ok: true, value: { argv: null } },
      { ok: true, value: { argv: [] } },
      { ok: true, value: { argv: ['ok', 3] } }
    ]) {
      mockTryRequest.mockResolvedValueOnce(outcome);
      expect(await resolveLaunch('htop', { sessionManagerId: 'sm-1' })).toBeNull();
    }
  });
});

describe('launchArgv', () => {
  it('uses the host argv, keeping an argument with spaces whole', async () => {
    mockTryRequest.mockResolvedValue({ ok: true, value: { argv: ['vim', '/home/u/a b.md'] } });
    expect(await launchArgv("vim '~/a b.md'", { sessionManagerId: 'sm-1' }))
      .toEqual({ command: 'vim', args: ['/home/u/a b.md'] });
  });

  it('falls back to the typed words when the host cannot say', async () => {
    mockTryRequest.mockResolvedValue({ ok: false, error: new Error('old daemon') });
    expect(await launchArgv("htop -d 'a b'", { sessionManagerId: 'sm-1' }))
      .toEqual({ command: 'htop', args: ['-d', 'a b'] });
  });

  it('is the shell for an empty line', async () => {
    expect(await launchArgv('')).toEqual({ command: undefined, args: [] });
  });
});

// The host no longer knows the session (its server restarted under this page). The typed words are not the line's
// meaning there: `cdsp` is an alias, `*.md` a glob. So the tab is connected again and its session asked, or it is said.
describe('a line whose session has ended', () => {
  const ENDED = { ok: false, error: { code: 'backend', message: 'This session has ended', payload: { code: 'session-manager-gone' } } };
  const asked = () => mockTryRequest.mock.calls.map((c) => c[1].sessionManagerId);

  it('is expanded by the session the tab reconnects to', async () => {
    mockTryRequest.mockResolvedValueOnce(ENDED).mockResolvedValueOnce({ ok: true, value: { argv: ['claude', '-c'] } });
    const reconnect = vi.fn(async () => 'sm-new');
    expect(await launchArgv('cdsp', { sessionManagerId: 'sm-old', cwd: '/w', reconnect })).toEqual({ command: 'claude', args: ['-c'] });
    expect(mockTryRequest.mock.calls[1][1]).toEqual({ command: 'cdsp', sessionManagerId: 'sm-new', cwd: '/w' });
  });

  it('is not started when the tab cannot connect, has ended again, or has no way to reconnect', async () => {
    for (const reconnect of [async () => null, async () => { throw new Error('down'); }, async () => 'sm-new', undefined]) {
      mockTryRequest.mockReset().mockResolvedValue(ENDED);
      expect(await launchArgv('cdsp', { sessionManagerId: 'sm-old', reconnect })).toEqual({ error: LAUNCH_NOT_CHECKED });
      expect(asked().length).toBeLessThanOrEqual(2);
    }
  });

  it('is not reconnected for any other failure', async () => {
    mockTryRequest.mockResolvedValue({ ok: false, error: { code: 'timeout', message: 'no reply' } });
    const reconnect = vi.fn(async () => 'sm-new');
    expect(await launchArgv('htop', { sessionManagerId: 'sm-1', reconnect })).toEqual({ command: 'htop', args: [] });
    expect(reconnect).not.toHaveBeenCalled();
  });
});

describe('spawnedLaunch', () => {
  it('reads what the daemon says it started', () => {
    expect(spawnedLaunch({ command: 'claude', args: ['-c'], cwd: '/w' })).toEqual({ command: 'claude', args: ['-c'], cwd: '/w' });
  });

  it('is undefined from a daemon that says neither', () => {
    expect(spawnedLaunch({})).toBeUndefined();
    // The manager that answered, alone or with the rest.
    expect(spawnedLaunch({ sessionManagerId: 'sm-2' })).toEqual({ sessionManagerId: 'sm-2' });
    expect(spawnedLaunch({ command: 'htop', sessionManagerId: 'sm-2' })?.sessionManagerId).toBe('sm-2');
  });

  it('keeps a directory without a command, and drops a malformed args list', () => {
    expect(spawnedLaunch({ cwd: '/w' })).toEqual({ command: undefined, args: undefined, cwd: '/w' });
    expect(spawnedLaunch({ command: 'htop', args: [1] })).toEqual({ command: 'htop', args: [], cwd: undefined });
  });

  it('carries the repository the daemon read for the spawn directory', () => {
    const repo = { state: 'repo', root: '/w/app', mainRoot: '/w/app', branch: 'main', originUrl: 'github.com/a/app' };
    expect(spawnedLaunch({ command: 'bash', cwd: '/w/app/src', repo })?.repo).toEqual(repo);
  });

  it('drops a malformed repository, and one with no directory to describe', () => {
    expect(spawnedLaunch({ command: 'bash', cwd: '/w', repo: { state: 'maybe' } })?.repo).toBeUndefined();
    expect(spawnedLaunch({ command: 'bash', repo: { state: 'repo', root: '/w' } })?.repo).toBeUndefined();
  });
});
