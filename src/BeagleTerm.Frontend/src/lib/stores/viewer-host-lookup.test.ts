import { describe, it, expect, vi } from 'vitest';

// Two managers on the hub (one adopted with no URI), one on this machine.
const { managers } = vi.hoisted(() => ({
  managers: [
    { id: 'sm-hub-old', state: 'disconnected', connectionKind: 'workspace', connectionKey: 'me@hub:22', connectionUri: undefined, hostLabel: 'hub' },
    { id: 'sm-hub', state: 'connected', connectionKind: 'workspace', connectionKey: 'me@hub:22', connectionUri: 'workspace://me@hub', hostLabel: 'hub' },
    { id: 'sm-local', state: 'connected', connectionKind: 'local', connectionKey: 'local', connectionUri: undefined }
  ] as Array<Record<string, unknown>>
}));
vi.mock('./session-manager.svelte', () => ({
  sessionManagerStore: {
    getSessionManager: (id: string) => managers.find((m) => m.id === id),
    managersOn: (key: string) => managers.filter((m) => (m.connectionKind === 'local' ? 'local' : m.connectionKey) === key)
  }
}));
vi.mock('$lib/utils/host-name', () => ({
  hostLabelOf: (key: string, label?: string) => (key === 'local' ? 'tablet' : label || key)
}));

import { liveViewerHosts, viewerHostLabel, viewerSourceForHostKey } from './viewer-host-lookup';
import { viewerOwnerState } from '$lib/utils/viewer-owner';

describe('viewerSourceForHostKey', () => {
  it('names the calling host as the source a viewer row records, from a manager that knows its URI', () => {
    expect(viewerSourceForHostKey('me@hub:22')).toEqual({ kind: 'workspace', uri: 'workspace://me@hub' });
  });

  it('this machine, and a host this page holds no manager for, record no host', () => {
    expect(viewerSourceForHostKey('local')).toBeUndefined();
    expect(viewerSourceForHostKey(null)).toBeUndefined();
    expect(viewerSourceForHostKey('me@elsewhere:22')).toBeUndefined();
  });
});

describe('viewerHostLabel', () => {
  it('names the host of the session the viewer read through', () => {
    expect(viewerHostLabel('sm-hub')).toBe('hub');
    expect(viewerHostLabel('sm-local')).toBe('tablet');
  });

  it('with no session, the recorded host, else this machine', () => {
    expect(viewerHostLabel(null, { kind: 'workspace', uri: 'workspace://me@hub:22' })).toBe('hub');
    expect(viewerHostLabel(null)).toBe('tablet');
    expect(viewerHostLabel('unknown-id')).toBe('tablet');
  });
});

describe('a viewer whose remote host has not connected yet', () => {
  // The key of a PowerShell remoting host comes from its first connect. Until then the viewer waits:
  // "no host" would read the same path on this computer.
  it('waits for the host, and never reads this computer', () => {
    const host = { kind: 'psremote' as const, uri: 'psremote://ops@srv01?transport=wsman' };
    expect(viewerOwnerState([], null, liveViewerHosts, host).kind).toBe('waiting');
    expect(viewerOwnerState([], null, liveViewerHosts, { kind: 'local' })).toEqual({ kind: 'ready', sessionId: null });
  });
});
