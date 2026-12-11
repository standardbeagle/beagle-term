import { describe, expect, it, vi } from 'vitest';

vi.mock('$lib/stores/messages', () => ({ on: () => () => {}, onConnectionChange: () => () => {}, send: () => {}, discardQueued: () => {} }));
vi.mock('$lib/stores/rpc', () => ({ tryRequest: async () => ({ ok: false }) }));

const { normalizeRequests } = await import('./web-device-approvals.svelte');

describe('web-device-approvals', () => {
  it('keeps only well-formed requests and reads their deadline', () => {
    const r = normalizeRequests({
      requests: [
        { id: 'wd-1', label: 'Phone', fingerprint: 'ABCD-EFGH', expiresAt: '2026-12-06T12:00:00.000Z' },
        { label: 'no id' },
        { id: 'wd-2', label: '  ', fingerprint: 'WXYZ-1234', connectionKey: 'beagle@buildhost2:22', hostLabel: 'buildhost2' },
        'junk'
      ]
    });
    expect(r).toEqual([
      { id: 'wd-1', label: 'Phone', fingerprint: 'ABCD-EFGH', deadline: Date.parse('2026-12-06T12:00:00.000Z'), connectionKey: null, hostLabel: null },
      { id: 'wd-2', label: 'A device', fingerprint: 'WXYZ-1234', deadline: null, connectionKey: 'beagle@buildhost2:22', hostLabel: 'buildhost2' }
    ]);
  });

  it('reads a blank host as this computer', () => {
    const [r] = normalizeRequests({ requests: [{ id: 'wd-3', label: 'Tablet', fingerprint: 'AAAA-BBBB', connectionKey: '', hostLabel: '  ' }] });
    expect(r.connectionKey).toBeNull();
    expect(r.hostLabel).toBeNull();
  });

  it('treats anything else as no requests', () => {
    expect(normalizeRequests(null)).toEqual([]);
    expect(normalizeRequests({ requests: 'x' })).toEqual([]);
  });
});
