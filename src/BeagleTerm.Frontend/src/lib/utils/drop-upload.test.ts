import { describe, it, expect, vi, beforeEach } from 'vitest';

// Mock sessionManagerStore (used by isTransferEligible in source.ts)
const mockGetSessionManager = vi.fn();
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    getSessionManager: (...args: unknown[]) => mockGetSessionManager(...args),
  },
}));

const { hosts, routes, tryRequest } = vi.hoisted(() => ({
  hosts: {} as Record<string, string>,
  routes: [] as unknown[],
  tryRequest: vi.fn(),
}));
vi.mock('$lib/stores/host-recovery.svelte', () => ({ hostKeyOfSessionManager: (id?: string) => (id ? hosts[id] : undefined) }));
vi.mock('$lib/stores/rpc', () => ({ tryRequest }));

import { transferStore } from '$lib/stores/transfer.svelte';
import {
  uploadDropped,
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

describe('uploadDropped', () => {
  it('follows a reconnect to the same host, and never goes to another one', async () => {
    Object.assign(hosts, { 'sm-a': 'host-a', 'sm-a2': 'host-a', 'sm-b': 'host-b' });
    routes.length = 0;
    // Each request sees the next one: the view reconnects, then shows a file of another host, then one of a host nobody knows.
    const named = ['sm-a', 'sm-a', 'sm-a2', 'sm-b', 'sm-new', undefined];
    let at = 0;
    tryRequest.mockImplementation(async (method: string, payload: { sessionManagerId?: string; uploadId?: string }) => {
      routes.push(payload.sessionManagerId);
      if (method === 'files:uploadBegin') return { ok: true, value: { uploadId: 'u1' } };
      if (method === 'files:uploadEnd') return { ok: true, value: { path: '/x' } };
      return { ok: true, value: { path: '/w', files: 1, bytes: 1 } };
    });
    const dropped = { names: ['a'], labels: ['a'], read: async () => [{ path: 'a', file: new File(['a'], 'a') }] };
    const outcome = await uploadDropped(dropped, '/w', () => named[Math.min(at++, named.length - 1)]);
    expect(outcome.ok).toBe(true);
    // Asked, begun, sent, ended, unpacked, given up.
    expect(routes).toEqual(['sm-a', 'sm-a2', 'sm-a2', 'sm-a2', 'sm-a2', 'sm-a2']);
  });

  const one = { names: ['a'], labels: ['a'], read: async () => [{ path: 'a', file: new File(['a'], 'a') }] };
  /** A host that takes the upload; `place` answers each request to unpack it. */
  function answers(place: () => unknown) {
    const methods: string[] = [];
    tryRequest.mockImplementation(async (method: string, payload: { sessionManagerId?: string; uploadId?: string }) => {
      methods.push(method);
      routes.push(payload.sessionManagerId);
      if (method === 'files:uploadBegin') return { ok: true, value: { uploadId: 'u1' } };
      if (method === 'files:uploadEnd') return { ok: true, value: { path: '/x' } };
      if (method === 'files:placeTree' && payload.uploadId) return place();
      return { ok: true, value: { path: '/w' } };
    });
    return methods;
  }

  it('learns the host of a session it did not know at the drop, and follows its reconnect', async () => {
    delete hosts['sm-late'];
    Object.assign(hosts, { 'sm-late2': 'host-late' });
    routes.length = 0;
    let now = 'sm-late';
    answers(() => ({ ok: true, value: { path: '/w', files: 1, bytes: 1 } }));
    const read = async () => { hosts['sm-late'] = 'host-late'; now = 'sm-late2'; return one.read(); };
    expect((await uploadDropped({ ...one, read }, '/w', () => now)).ok).toBe(true);
    expect(new Set(routes)).toEqual(new Set(['sm-late2']));
  });

  it('takes the upload off the host when a stopped transfer is dismissed', async () => {
    const methods = answers(() => ({ ok: false, error: { message: 'full', code: 'backend', payload: { code: 'disk-full' } } }));
    const outcome = await uploadDropped(one, '/w', () => 'sm-a');
    expect(outcome).toMatchObject({ ok: false, error: 'full' });
    expect(methods).not.toContain('files:uploadAbort');
    transferStore.dismiss(outcome.transferId!);
    await vi.waitFor(() => expect(methods.at(-1)).toBe('files:uploadAbort'));
  });

  it('says after a cancel that files may be in place, once the host was asked to unpack', async () => {
    answers(() => {
      const active = [...transferStore.transfers.values()].find((t) => t.status === 'active')!;
      transferStore.cancel(active.transferId);
      return { ok: false, error: { message: 'gone', code: 'cancelled' } };
    });
    const outcome = await uploadDropped(one, '/w', () => 'sm-a');
    expect(outcome).toMatchObject({ ok: false, error: 'Cancelled', note: expect.stringContaining('may already be in place') });
    expect(transferStore.get(outcome.transferId!)?.error).toContain('may already be in place');
  });
});
