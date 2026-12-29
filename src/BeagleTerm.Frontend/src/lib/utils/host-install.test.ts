import { describe, expect, it, vi, beforeEach } from 'vitest';

const h = vi.hoisted(() => ({ createDesktop: vi.fn(() => 'd9'), createPtyProcess: vi.fn(), createAndConnectProcess: vi.fn() }));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: h }));

import { installOnHost, openWindowsHost } from './host-install';

const command = 'sudo apt-get update && sudo apt-get install -y tar';
const terminal = ['ssh', '-t', 'devbox', command];

describe('Install it for me', () => {
  beforeEach(() => vi.clearAllMocks());

  it('shows the exact command first, and runs nothing when the answer is no', () => {
    const asked: string[] = [];
    expect(installOnHost('devbox', command, terminal, (m) => { asked.push(m); return false; })).toBe(false);
    expect(asked[0]).toContain(command);
    expect(asked[0]).toContain('devbox');
    expect(h.createPtyProcess).not.toHaveBeenCalled();
  });

  it('runs it in a terminal of its own, with the argv the backend composed', () => {
    expect(installOnHost('devbox', command, terminal, () => true)).toBe(true);
    expect(h.createDesktop).toHaveBeenCalledWith('Set up devbox');
    expect(h.createPtyProcess).toHaveBeenCalledWith('d9', 'ssh', ['-t', 'devbox', command], undefined, { name: 'Set up devbox' });
  });

  it('asks nothing when there is no command or no terminal for the host', () => {
    const ask = vi.fn(() => true);
    expect(installOnHost('devbox', null, terminal, ask)).toBe(false);
    expect(installOnHost('devbox', command, null, ask)).toBe(false);
    expect(ask).not.toHaveBeenCalled();
  });
});

describe('a host without Mosh', () => {
  it('opens the same host over SSH', () => {
    vi.clearAllMocks();
    openWindowsHost('ssh', 'devbox', { sshUri: 'workspace://dev@devbox', terminal: ['ssh', '-t', 'devbox'] });
    expect(h.createAndConnectProcess).toHaveBeenCalledWith('d9', 'ssh', 'workspace://dev@devbox', 'devbox', { byUser: true });
    expect(h.createPtyProcess).not.toHaveBeenCalled();
  });
});

describe('a Windows computer', () => {
  beforeEach(() => vi.clearAllMocks());
  const setup = { terminal: ['ssh', '-t', 'winbox'], psRemoteUri: 'psremote://dev@winbox' };

  it('opens its login shell in a terminal of this computer', () => {
    openWindowsHost('ssh', 'winbox', setup);
    expect(h.createPtyProcess).toHaveBeenCalledWith('d9', 'ssh', ['-t', 'winbox'], undefined, { name: 'winbox' });
    expect(h.createAndConnectProcess).not.toHaveBeenCalled();
  });

  it('opens a PowerShell remoting session', () => {
    openWindowsHost('psremote', 'winbox', setup);
    expect(h.createAndConnectProcess).toHaveBeenCalledWith('d9', 'psremote', 'psremote://dev@winbox', 'winbox', { byUser: true });
  });

  it('opens no empty desktop for a way the host does not have', () => {
    openWindowsHost('ssh', 'winbox', { terminal: null });
    openWindowsHost('psremote', 'winbox', {});
    expect(h.createDesktop).not.toHaveBeenCalled();
  });
});
