import { describe, it, expect, vi, beforeEach } from 'vitest';

const mockTryRequest = vi.fn();
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));

import { secretsStore, isValidSecretName, describeScope, hostScope, groupUsage, staleProcesses, orphanedUsage, processCount, normalizeHostKey } from './secrets.svelte';

const listReply = {
  ok: true,
  value: {
    protection: 'dpapi',
    osProtected: true,
    secrets: [{ name: 'DEV_KEY', envName: 'DEV_KEY', delivery: 'auto', scopes: ['hosts:*'], lastUsed: {}, redacted: true }],
  },
};

describe('secrets store', () => {
  beforeEach(() => {
    mockTryRequest.mockReset();
    secretsStore.secrets = [];
    secretsStore.error = null;
  });

  it('lists without ever asking for values', async () => {
    mockTryRequest.mockResolvedValueOnce(listReply);
    await secretsStore.refresh();
    expect(mockTryRequest).toHaveBeenCalledWith('secret:list');
    expect(secretsStore.secrets.map((s) => s.name)).toEqual(['DEV_KEY']);
    expect(secretsStore.osProtected).toBe(true);
  });

  it('sends a value only in secret:put', async () => {
    mockTryRequest.mockResolvedValue({ ok: true, value: {} });
    await secretsStore.save({ name: 'DEV_KEY', value: 'sk-123456789', scopes: ['local'] }, false);
    expect(mockTryRequest.mock.calls[0][0]).toBe('secret:put');
    expect(mockTryRequest.mock.calls[0][1]).toMatchObject({ name: 'DEV_KEY', value: 'sk-123456789' });
    // The refresh that follows carries nothing.
    expect(mockTryRequest.mock.calls[1]).toEqual(['secret:list']);
  });

  it('edits metadata without a value as secret:update, and rotates with one as secret:put', async () => {
    mockTryRequest.mockResolvedValue({ ok: true, value: {} });
    await secretsStore.save({ name: 'DEV_KEY', description: 'd', scopes: ['local'] }, true);
    expect(mockTryRequest.mock.calls[0][0]).toBe('secret:update');
    expect(mockTryRequest.mock.calls[0][1]).not.toHaveProperty('value');

    mockTryRequest.mockClear();
    await secretsStore.save({ name: 'DEV_KEY', value: 'rotated-value', scopes: ['local'] }, true);
    expect(mockTryRequest.mock.calls[0][0]).toBe('secret:put');
  });

  it('reports the backend message on failure', async () => {
    mockTryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'name must be a valid environment variable name' } });
    expect(await secretsStore.save({ name: 'x', value: 'v' }, false)).toBe(false);
    expect(secretsStore.error).toBe('name must be a valid environment variable name');
  });

  it('marks the vault unavailable when listing fails', async () => {
    mockTryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'This session server keeps no secrets vault' } });
    await secretsStore.refresh();
    expect(secretsStore.unavailable).toBe(true);
  });
});

describe('secret helpers', () => {
  it.each([
    ['OPENAI_API_KEY', true],
    ['_x', true],
    ['1BAD', false],
    ['has-dash', false],
    ['', false],
  ])('isValidSecretName(%s) = %s', (name, ok) => expect(isValidSecretName(name)).toBe(ok));

  it('describes scopes', () => {
    expect(describeScope('local')).toBe('This computer');
    expect(describeScope('hosts:*')).toBe('Every remote host');
    expect(describeScope(hostScope('beagle@buildhost3:22'))).toBe('beagle@buildhost3:22');
  });

  // A host: scope must name the connection key exactly, or it lends to nothing and says nothing.
  it.each([
    ['beagle@buildhost3:22', 'beagle@buildhost3:22'],
    ['beagle@buildhost3', 'beagle@buildhost3:22'],
    ['ssh://beagle@buildhost3:2222', 'beagle@buildhost3:2222'],
    ['  beagle@buildhost3  ', 'beagle@buildhost3:22'],
    ['wsl:Ubuntu-24.04', 'Ubuntu-24.04'],
    ['wsl://Ubuntu', 'Ubuntu'],
    ['wsl://', 'default'],
  ])('normalizeHostKey(%s) = %s', (input, key) => {
    expect(normalizeHostKey(input)).toEqual({ key });
  });

  it('reads a bare name as a WSL distro and says so', () => {
    const r = normalizeHostKey('Ubuntu');
    expect(r).toMatchObject({ key: 'Ubuntu' });
    expect('note' in r && r.note).toMatch(/WSL distro/);
  });

  it.each(['', 'a b', 'beagle@', '@host', 'beagle@host:99999', 'wsl:has space', 'user@host/path'])(
    'refuses %j', (input) => expect(normalizeHostKey(input)).toHaveProperty('error'));
});

describe('secret usage (SPEC §5.5)', () => {
  const secret = (name: string, rotatedAt?: string) =>
    ({ name, envName: name, delivery: 'auto', scopes: ['local'], lastUsed: {}, redacted: true, createdAt: '', updatedAt: '', rotatedAt }) as never;

  it('groups every host by secret name', () => {
    const usage = groupUsage({
      usage: [
        { connectionKey: 'local', name: 'A', processes: [{ processId: 'p1', startedAt: '2026-11-25T10:00:00Z' }] },
        { connectionKey: 'beagle@buildhost3:22', name: 'A', processes: [{ processId: 'p2', startedAt: '2026-11-25T12:00:00Z' }] },
        { name: 'B', processes: [{ processId: 'p3' }] },
      ],
    });
    expect(usage.A.map((p) => `${p.connectionKey}/${p.processId}`)).toEqual(['local/p1', 'beagle@buildhost3:22/p2']);
    expect(usage.B).toBeUndefined();
  });

  it('counts only processes started before the rotation as holding the previous value', () => {
    const usage = groupUsage({
      usage: [{ connectionKey: 'local', name: 'A', processes: [
        { processId: 'old', startedAt: '2026-11-25T10:00:00Z' },
        { processId: 'new', startedAt: '2026-11-25T12:00:00Z' },
      ] }],
    });
    expect(staleProcesses(secret('A', '2026-11-25T11:00:00Z'), usage).map((p) => p.processId)).toEqual(['old']);
    expect(staleProcesses(secret('A'), usage)).toEqual([]);
    expect(processCount(1)).toBe('1 process');
    expect(processCount(3)).toBe('3 processes');
  });

  it('lists a deleted secret that running processes still hold', () => {
    const usage = groupUsage({ usage: [
      { name: 'GONE', processes: [{ processId: 'p1', startedAt: '2026-11-25T10:00:00Z' }] },
      { name: 'KEPT', processes: [{ processId: 'p2', startedAt: '2026-11-25T10:00:00Z' }] },
    ] });
    expect(orphanedUsage([secret('KEPT')], usage).map((g) => g.name)).toEqual(['GONE']);
  });

  it('refresh reads usage after the list', async () => {
    mockTryRequest.mockReset();
    mockTryRequest.mockResolvedValueOnce(listReply).mockResolvedValueOnce({
      ok: true, value: { usage: [{ connectionKey: 'local', name: 'DEV_KEY', processes: [{ processId: 'p', startedAt: '2026-11-25T10:00:00Z' }] }] },
    });
    await secretsStore.refresh();
    expect(mockTryRequest.mock.calls.map((c) => c[0])).toEqual(['secret:list', 'secret:usage']);
    expect(secretsStore.usage.DEV_KEY).toHaveLength(1);
  });
});
