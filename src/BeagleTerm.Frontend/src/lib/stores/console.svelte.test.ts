import { beforeEach, describe, expect, it, vi } from 'vitest';

const tryRequest = vi.fn();
vi.mock('./rpc', () => ({ tryRequest: (...args: unknown[]) => tryRequest(...args) }));
vi.mock('./session-manager.svelte', () => ({
  sessionManagerStore: {
    createSessionManager: vi.fn(() => new Promise(() => {})),
    disconnect: vi.fn(async () => ({ retained: false })),
    getSessionManager: () => undefined
  }
}));
vi.mock('./connection.svelte', () => ({
  LOCAL_CONNECTION_KEY: 'local',
  processConnectionKey: (p: { source?: { uri?: string } }) => (p.source?.uri ? `key:${p.source.uri}` : 'local')
}));
vi.mock('../utils/host-name', () => ({ hostLabelOf: (key: string) => (key === 'local' ? 'This PC' : key) }));

import { cliOf, consoleStore } from './console.svelte';
import type { DesktopProcess } from '../types/desktop';

const shell = (id: string, extra: Partial<DesktopProcess> = {}): DesktopProcess => ({
  id, type: 'powershell', name: id, command: 'pwsh', state: 'running', startedAt: '', ...extra
});

beforeEach(() => {
  consoleStore._reset();
  tryRequest.mockReset();
});

describe('cliOf', () => {
  it('is the row the daemon marked, else (an older daemon) the first shell', () => {
    expect(cliOf({ processes: [shell('a', { cliRole: 'extra-shell' }), shell('b', { cliRole: 'cli' })] })?.id).toBe('b');
    expect(cliOf({ processes: [{ ...shell('t'), type: 'pty' }, shell('a'), shell('b')] })?.id).toBe('a');
    expect(cliOf({ processes: [] })).toBeUndefined();
  });
});

describe('consoleStore', () => {
  it('lists the daemon-numbered machines and reads the target and shell from the row', () => {
    const cli = shell('cli', { cliRole: 'cli' });
    consoleStore.applyRow('cli', {
      hosts: [{ hostKey: 'local', number: 1 }, { hostKey: 'gone', number: 2, processId: 's2', closed: true }, { hostKey: 'b3', number: 3, processId: 's3' }],
      target: 'b3',
      shell: 'pwsh'
    });
    expect(consoleStore.machinesOf(cli).map((m) => [m.number, m.label, m.home])).toEqual([[1, 'This PC', true], [3, 'b3', false]]);
    expect(consoleStore.targetOf(cli)?.hostKey).toBe('b3');
    expect(consoleStore.shellOf(cli, true)).toBe('pwsh');
  });

  it('before the daemon answers, the CLI is its own machine and the old toggle is its shell', () => {
    const cli = shell('cli');
    expect(consoleStore.machinesOf(cli).map((m) => m.number)).toEqual([1]);
    expect(consoleStore.shellOf(cli, true)).toBe('ps-bash');
  });

  it('accepts with the daemon, and falls back to no order against an older daemon', async () => {
    const cli = shell('cli');
    tryRequest.mockResolvedValueOnce({ ok: true, value: { entry: { seq: 4 } } });
    const accepted = await consoleStore.accept(cli, 'local', 'ls');
    expect(accepted).toMatchObject({ seq: 4 });
    expect(tryRequest.mock.calls[0][0]).toBe('desktop:consoleAccept');
    expect(tryRequest.mock.calls[0][1]).toMatchObject({ consoleId: 'cli', hostKey: 'local', command: 'ls' });

    tryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'x', payload: { reason: 'unsupported' } } });
    expect(await consoleStore.accept(cli, 'local', 'ls')).toBeNull();
    expect(consoleStore.isUnsupported('cli')).toBe(true);
    // Once known, nothing more is asked of that daemon.
    expect(await consoleStore.accept(cli, 'local', 'pwd')).toBeNull();
    expect(tryRequest).toHaveBeenCalledTimes(2);
  });

  it('answers a refusal with the owner\'s text and reason', async () => {
    tryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'x', payload: { error: 'That machine is not in this CLI', reason: 'unknown-machine' } } });
    expect(await consoleStore.setTarget(shell('cli'), 'nope', null)).toEqual({ message: 'That machine is not in this CLI', reason: 'unknown-machine' });
  });
});
