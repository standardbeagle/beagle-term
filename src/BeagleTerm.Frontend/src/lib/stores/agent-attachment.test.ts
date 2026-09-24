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
vi.mock('./messages', () => ({ send }));
import { recordAgentAttachment } from './agent-attachment';

beforeEach(() => {
  send.mockClear();
  getSessionManager.mockReturnValue({ connectionKind: 'wsl', connectionUri: 'wsl://Ubuntu', daemonInstanceId: 'daemon' });
});

describe('agent attachment host', () => {
  it.each(['acp', 'copilot', 'claude'] as const)('records the actual %s owner rather than foreground', kind => {
    recordAgentAttachment('desktop', 'agent', kind, 'command', 'remote');
    expect(send).toHaveBeenCalledWith('desktop:recordAttachment', {
      desktopId: 'desktop', id: 'agent', kind, command: 'command', ownerProcessId: 'owner',
      sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu', daemonInstanceId: 'daemon'
    });
  });

  it('keeps an explicit host even when the owning process is no longer on the desktop', () => {
    recordAgentAttachment('desktop', 'agent', 'acp', 'command', 'removed-owner-session');
    expect(send.mock.lastCall?.[1]).toMatchObject({ sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu' });
    expect(send.mock.lastCall?.[1].ownerProcessId).toBeUndefined();
  });

  it('degrades gracefully instead of throwing when the session manager is not yet in the store', () => {
    getSessionManager.mockReturnValue(undefined);
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    expect(() => recordAgentAttachment('desktop', 'agent', 'claude', 'claude', 'not-ready-yet')).not.toThrow();
    expect(send).toHaveBeenCalledWith('desktop:recordAttachment', {
      desktopId: 'desktop', id: 'agent', kind: 'claude', command: 'claude', ownerProcessId: undefined,
      sourceKind: undefined, sourceUri: undefined, daemonInstanceId: undefined
    });
    expect(warn).toHaveBeenCalled();
    warn.mockRestore();
  });

  it('degrades gracefully when called with no sessionManagerId at all', () => {
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    expect(() => recordAgentAttachment('desktop', 'agent', 'copilot', 'gpt', undefined)).not.toThrow();
    expect(send).toHaveBeenCalled();
    warn.mockRestore();
  });
});
