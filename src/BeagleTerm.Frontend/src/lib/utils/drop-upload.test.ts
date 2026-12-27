import { describe, it, expect, vi, beforeEach } from 'vitest';

// Mock sessionManagerStore (used by isTransferEligible in source.ts)
const mockGetSessionManager = vi.fn();
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    getSessionManager: (...args: unknown[]) => mockGetSessionManager(...args),
  },
}));

import {
  getDropEligibilityError,
  getDropZoneLabel,
} from '$lib/utils/drop-upload';

beforeEach(() => {
  mockGetSessionManager.mockReset();
});

describe('getDropEligibilityError', () => {
  it('returns error when sessionManagerId is undefined', () => {
    expect(getDropEligibilityError(undefined)).toBe('No active session');
  });

  it('allows local sessions — a local drop is a copy through the same tree upload', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'local', connectionUri: null });
    expect(getDropEligibilityError('sm-local')).toBeNull();
  });

  it('returns error for a session manager the store does not know', () => {
    mockGetSessionManager.mockReturnValue(undefined);
    expect(getDropEligibilityError('sm-gone')).toContain('connected session');
  });

  it('returns null for SSH sessions', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'ssh', connectionUri: 'ssh://host' });
    expect(getDropEligibilityError('sm-ssh')).toBeNull();
  });

  it('returns null for WSL sessions', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'wsl', connectionUri: 'wsl://Ubuntu' });
    expect(getDropEligibilityError('sm-wsl')).toBeNull();
  });
});

describe('getDropZoneLabel', () => {
  it('shows hostname and cwd when both available', () => {
    expect(getDropZoneLabel('myhost', '/home/user')).toBe('Drop to attach on myhost — folders copy to /home/user');
  });

  it('shows only hostname when cwd is missing', () => {
    expect(getDropZoneLabel('myhost', undefined)).toBe('Drop to attach on myhost');
  });

  it('shows generic label when nothing available', () => {
    expect(getDropZoneLabel(undefined, undefined)).toBe('Drop to attach');
  });

  it('shows generic label when hostname is empty', () => {
    expect(getDropZoneLabel('', '')).toBe('Drop to attach');
  });
});
