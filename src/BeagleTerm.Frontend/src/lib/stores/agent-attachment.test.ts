import { beforeEach, describe, expect, it, vi } from 'vitest';

const { send, desktopStore, getSessionManager } = vi.hoisted(() => ({
  send: vi.fn(),
  desktopStore: { desktops: [{ id: 'desktop', foregroundProcessId: 'other', processes: [
    { id: 'owner', sessionManagerId: 'remote' }, { id: 'other', sessionManagerId: 'local' }
  ] }] },
  getSessionManager: vi.fn()
}));
vi.mock('./desktop.svelte', () => ({ desktopStore }));
vi.mock('./session-manager.svelte', () => ({ sessionManagerStore: { getSessionManager } }));
vi.mock('./messages', () => ({ send, discardQueued: vi.fn() }));
import { recordAgentAttachment, rememberAgentLaunch, resetAgentLaunches } from './agent-attachment';

beforeEach(() => {
  send.mockClear();
  resetAgentLaunches();
  getSessionManager.mockReturnValue({ connectionKind: 'wsl', connectionUri: 'wsl://Ubuntu', daemonInstanceId: 'daemon' });
});

describe('agent attachment host', () => {
  it.each(['acp', 'copilot', 'claude'] as const)('records the slot\'s own %s owner, not the session manager\'s process', kind => {
    // The slot's owner ('owner') differs from the process holding the session manager ('other'
    // holds 'local'; 'remote' is held by 'owner' — deliberately not the process we name here).
    recordAgentAttachment('desktop', 'agent', kind, 'command', 'owner', 'remote');
    expect(send).toHaveBeenCalledWith('desktop:recordAttachment', {
      desktopId: 'desktop', id: 'agent', kind, command: 'command', ownerProcessId: 'owner',
      sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu', daemonInstanceId: 'daemon'
    });
  });

  it('does not guess an owner from the session manager when the slot has none', () => {
    // The manager 'remote' is held by process 'owner'; an owner passed as undefined must stay
    // undefined, not be resolved to 'owner'. The old code matched by `p.sessionManagerId` and
    // would have attributed the chat to whatever process happened to hold the manager.
    recordAgentAttachment('desktop', 'agent', 'acp', 'command', undefined, 'remote');
    expect(send.mock.lastCall?.[1].ownerProcessId).toBeUndefined();
    // The host fields still come from the named manager: the owner and the host are independent.
    expect(send.mock.lastCall?.[1]).toMatchObject({ sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu' });
  });

  it('keeps the explicit host even when the owning process is no longer on the desktop', () => {
    recordAgentAttachment('desktop', 'agent', 'acp', 'command', 'removed-owner', 'remote');
    expect(send.mock.lastCall?.[1]).toMatchObject({
      ownerProcessId: 'removed-owner', sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu'
    });
  });

  it('degrades gracefully instead of throwing when the session manager is not yet in the store', () => {
    getSessionManager.mockReturnValue(undefined);
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    expect(() => recordAgentAttachment('desktop', 'agent', 'claude', 'claude', 'owner', 'not-ready-yet')).not.toThrow();
    expect(send).toHaveBeenCalledWith('desktop:recordAttachment', {
      desktopId: 'desktop', id: 'agent', kind: 'claude', command: 'claude', ownerProcessId: 'owner',
      sourceKind: undefined, sourceUri: undefined, daemonInstanceId: undefined
    });
    expect(warn).toHaveBeenCalled();
    warn.mockRestore();
  });

  it('degrades gracefully when called with no sessionManagerId at all', () => {
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    expect(() => recordAgentAttachment('desktop', 'agent', 'copilot', 'gpt', undefined, undefined)).not.toThrow();
    expect(send).toHaveBeenCalled();
    warn.mockRestore();
  });
});

// B2: the chat's launch directory and host key ride in the attachment payload, so a restore can
// tie the chat to where it started even after the session moved on.
describe('agent launch payload', () => {
  const manager = { connectionKind: 'wsl', connectionUri: 'wsl://Ubuntu', daemonInstanceId: 'daemon', connectionKey: 'wsl:Ubuntu', cwd: '/home/u/now' };

  it("records the chat's own launch directory and the host's connection key", () => {
    getSessionManager.mockReturnValue(manager);
    recordAgentAttachment('desktop', 'a1', 'acp', 'opencode', 'owner', 'remote', '/home/u/app');
    expect(send.mock.lastCall?.[1].payload).toEqual({ launchCwd: '/home/u/app', hostKey: 'wsl:Ubuntu' });
  });

  it("falls back to the manager's cwd when the chat does not know its own", () => {
    getSessionManager.mockReturnValue(manager);
    recordAgentAttachment('desktop', 'a2', 'copilot', 'gpt', 'owner', 'remote');
    expect(send.mock.lastCall?.[1].payload).toEqual({ launchCwd: '/home/u/now', hostKey: 'wsl:Ubuntu' });
  });

  it('a re-record keeps the first launch directory, not where the session moved since', () => {
    getSessionManager.mockReturnValue(manager);
    recordAgentAttachment('desktop', 'a3', 'claude', 'claude', 'owner', 'remote', '/home/u/app');
    getSessionManager.mockReturnValue({ ...manager, cwd: '/tmp' });
    recordAgentAttachment('desktop', 'a3', 'claude', 'claude', 'owner', 'remote');
    expect(send.mock.lastCall?.[1].payload).toEqual({ launchCwd: '/home/u/app', hostKey: 'wsl:Ubuntu' });
  });

  it('a re-record after a reload sends back what restore handed over', () => {
    rememberAgentLaunch('a4', { launchCwd: '/w/repo', hostKey: 'local' });
    getSessionManager.mockReturnValue({ ...manager, cwd: '/elsewhere' });
    recordAgentAttachment('desktop', 'a4', 'acp', 'opencode', 'owner', 'remote', '/elsewhere');
    expect(send.mock.lastCall?.[1].payload).toEqual({ launchCwd: '/w/repo', hostKey: 'local' });
  });

  it('sends no payload when nothing is known', () => {
    recordAgentAttachment('desktop', 'a5', 'acp', 'opencode', 'owner', 'remote');
    expect(send.mock.lastCall?.[1]).not.toHaveProperty('payload');
  });
});
