import { describe, it, expect, vi, beforeEach } from 'vitest';

const mockTryRequest = vi.fn();
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));

import { secretsStore, isValidSecretName, describeScope, hostScope } from './secrets.svelte';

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
});
