import { describe, it, expect, vi, beforeEach } from 'vitest';

// Mock the sessionManagerStore before importing source utilities
const mockGetSessionManager = vi.fn();
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    getSessionManager: (...args: unknown[]) => mockGetSessionManager(...args),
  },
}));

import { isRemoteSessionManager, isTransferEligible, getConnectionKind, getHostname } from './source';

beforeEach(() => {
  mockGetSessionManager.mockReset();
});

describe('isRemoteSessionManager', () => {
  it('returns true for wsl session manager', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'wsl', connectionUri: 'wsl://Ubuntu' });
    expect(isRemoteSessionManager('sm-1')).toBe(true);
  });

  it('returns true for ssh session manager', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'ssh', connectionUri: 'ssh://host' });
    expect(isRemoteSessionManager('sm-1')).toBe(true);
  });

  it('returns false for local session manager', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'local', connectionUri: null });
    expect(isRemoteSessionManager('sm-1')).toBe(false);
  });

  it('returns false for docker session manager', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'docker', connectionUri: 'docker://container' });
    expect(isRemoteSessionManager('sm-1')).toBe(false);
  });

  it('returns false for undefined sessionManagerId', () => {
    expect(isRemoteSessionManager(undefined)).toBe(false);
  });

  it('returns false for unknown sessionManagerId', () => {
    mockGetSessionManager.mockReturnValue(undefined);
    expect(isRemoteSessionManager('sm-unknown')).toBe(false);
  });
});

describe('isTransferEligible', () => {
  it('returns true for ssh session manager', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'ssh', connectionUri: 'ssh://host' });
    expect(isTransferEligible('sm-1')).toBe(true);
  });

  it('returns true for wsl session manager', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'wsl', connectionUri: 'wsl://Ubuntu' });
    expect(isTransferEligible('sm-1')).toBe(true);
  });

  it('returns false for local session manager', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'local', connectionUri: null });
    expect(isTransferEligible('sm-1')).toBe(false);
  });

  it('returns false for docker session manager', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'docker', connectionUri: 'docker://c' });
    expect(isTransferEligible('sm-1')).toBe(false);
  });

  it('returns false for undefined sessionManagerId', () => {
    expect(isTransferEligible(undefined)).toBe(false);
  });
});

describe('getConnectionKind', () => {
  it('returns connection kind from session manager', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'ssh' });
    expect(getConnectionKind('sm-1')).toBe('ssh');
  });

  it('returns local for undefined sessionManagerId', () => {
    expect(getConnectionKind(undefined)).toBe('local');
  });

  it('returns local for unknown session manager', () => {
    mockGetSessionManager.mockReturnValue(undefined);
    expect(getConnectionKind('sm-unknown')).toBe('local');
  });
});

describe('getHostname', () => {
  it('extracts hostname from connection URI', () => {
    mockGetSessionManager.mockReturnValue({ connectionUri: 'ssh://user@host:22' });
    expect(getHostname('sm-1')).toBe('user@host:22');
  });

  it('extracts hostname from wsl URI', () => {
    mockGetSessionManager.mockReturnValue({ connectionUri: 'wsl://Ubuntu' });
    expect(getHostname('sm-1')).toBe('Ubuntu');
  });

  it('returns undefined for local session manager', () => {
    mockGetSessionManager.mockReturnValue({ connectionUri: null });
    expect(getHostname('sm-1')).toBeUndefined();
  });

  it('returns undefined for undefined sessionManagerId', () => {
    expect(getHostname(undefined)).toBeUndefined();
  });
});
