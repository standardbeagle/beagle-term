import { describe, expect, it } from 'vitest';
import { shellHosts, shellRows, withShells, type ShellHost } from './windows-shells';

const host: ShellHost = { sessionManagerId: 'sm-1', kind: 'wsl', uri: 'wsl://Ubuntu', label: 'Ubuntu' };

describe('shellHosts', () => {
  const manager = (id: string, over = {}) => ({
    id, connectionKind: 'wsl' as const, connectionUri: 'wsl://Ubuntu', connectionKey: 'wsl:Ubuntu', state: 'connected', cwd: '/w', ...over
  });

  it('asks each connected WSL or SSH host once, and no other', () => {
    const hosts = shellHosts([
      manager('a'),
      manager('b'),
      manager('c', { connectionUri: 'wsl://Debian', connectionKey: 'wsl:Debian', state: 'reconnecting' }),
      manager('d', { connectionKind: 'ssh', connectionUri: 'workspace://box', connectionKey: 'u@box:22' }),
      manager('e', { connectionKind: 'local', connectionUri: null, connectionKey: 'local' }),
      manager('f', { connectionKind: 'psremote', connectionUri: 'psremote://w', connectionKey: 'psremote:w' })
    ], (m) => m.connectionKey ?? '');
    expect(hosts.map((h) => [h.sessionManagerId, h.kind, h.uri, h.label])).toEqual([
      ['a', 'wsl', 'wsl://Ubuntu', 'wsl:Ubuntu'],
      ['d', 'ssh', 'workspace://box', 'u@box:22']
    ]);
  });
});

describe('shellRows', () => {
  it('names the computer, says which distro it runs through, and why one cannot be opened', () => {
    const { rows, notice } = shellRows(host, { windows: { computer: 'DEVBOX', shells: [
      { command: 'windows:pwsh', name: 'PowerShell 7', title: 'PowerShell 7 (Windows · DEVBOX)', available: true },
      { command: 'windows:ps-bash', name: 'x', title: 'x', available: false, message: 'Not installed.', fix: 'Install it.' }
    ] } });
    expect(notice).toBeNull();
    expect(rows[0]).toMatchObject({ name: 'PowerShell 7 (Windows · DEVBOX)', detail: 'through Ubuntu', disabled: false,
      shell: { command: 'windows:pwsh', host } });
    expect(rows[1]).toMatchObject({ detail: 'Not installed. Install it.', disabled: true });
  });

  it('a reason shared by every shell is said once, with no dead rows', () => {
    const { rows, notice } = shellRows(host, { windows: { computer: 'DEVBOX', message: 'WSL was started as administrator.', fix: null,
      shells: [{ command: 'windows:pwsh', name: 'p', title: 'p', available: false }] } });
    expect(rows).toEqual([]);
    expect(notice).toBe('Windows shells on DEVBOX: WSL was started as administrator.');
  });

  it('a host that is not WSL offers nothing and says nothing', () => {
    expect(shellRows(host, { windows: null })).toEqual({ rows: [], notice: null });
    expect(shellRows(host, {})).toEqual({ rows: [], notice: null });
  });
});

describe('withShells', () => {
  it('lists a host\'s shells under the host, and those of a host with no row last', () => {
    const rows = [{ uri: undefined, n: 'local' }, { uri: 'wsl://A', n: 'A' }, { uri: 'wsl://B', n: 'B' }];
    const shells = { 'wsl://C': [{ n: 'C1' }], 'wsl://A': [{ n: 'A1' }, { n: 'A2' }] };
    expect(withShells<{ uri?: string; n: string }>(rows, shells).map((r) => r.n)).toEqual(['local', 'A', 'A1', 'A2', 'B', 'C1']);
  });
});
