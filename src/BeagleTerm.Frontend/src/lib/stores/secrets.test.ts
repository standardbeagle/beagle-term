import { describe, it, expect, vi, beforeEach } from 'vitest';

const mockTryRequest = vi.fn();
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));

import { secretsStore, commitAliases, isValidSecretName, describeScope, hostScope, groupUsage, staleProcesses, orphanedUsage, processCount, resolveHostKey, valueSetText, savedSecretText, pastedSecretValue } from './secrets.svelte';

const listReply = {
  ok: true,
  value: {
    protection: 'dpapi',
    osProtected: true,
    secrets: [{ name: 'DEV_KEY', aliases: [], delivery: 'auto', scopes: ['hosts:*'], lastUsed: {}, redacted: true }],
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

  it('sends aliases as a list, and reads an older daemon\'s envName as one alias', async () => {
    mockTryRequest.mockResolvedValue({ ok: true, value: {} });
    await secretsStore.save({ name: 'ANTHROPIC_API_KEY', aliases: ['CLAUDE_API_KEY'], scopes: ['local'] }, true);
    expect(mockTryRequest.mock.calls[0][1]).toEqual({ name: 'ANTHROPIC_API_KEY', aliases: ['CLAUDE_API_KEY'], scopes: ['local'] });
    expect(mockTryRequest.mock.calls[0][1]).not.toHaveProperty('envName');

    mockTryRequest.mockReset();
    mockTryRequest.mockResolvedValueOnce({
      ok: true,
      value: {
        secrets: [
          { name: 'OLD', envName: 'OLD_VAR', delivery: 'auto', scopes: ['local'], lastUsed: {}, redacted: true },
          { name: 'SAME', envName: 'SAME', delivery: 'auto', scopes: ['local'], lastUsed: {}, redacted: true },
        ],
        conflicts: [{ variable: 'X', secrets: ['A', 'B'] }],
      },
    });
    mockTryRequest.mockResolvedValue({ ok: true, value: {} });
    await secretsStore.refresh();
    expect(secretsStore.secrets.map((s) => s.aliases)).toEqual([['OLD_VAR'], []]);
    expect(secretsStore.conflicts).toEqual([{ variable: 'X', secrets: ['A', 'B'] }]);
  });

  it('commits typed aliases with the chips: trimmed, each once, never the name', () => {
    expect(commitAliases('KEY', ['A', 'B'], ' C, A KEY ')).toEqual(['A', 'B', 'C']);
    expect(commitAliases('KEY', [], '')).toEqual([]);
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
  // The key is the backend's (SecretHostKey, tested in .NET): the page asks, it never derives.
  describe('resolveHostKey', () => {
    beforeEach(() => mockTryRequest.mockReset());

    it('asks the backend and takes its key, an alias resolved to its configured user and port', async () => {
      mockTryRequest.mockResolvedValueOnce({ ok: true, value: { connectionKey: 'beagle@buildhost3:2202', note: 'Read as the SSH host alias “buildhost3”.' } });
      expect(await resolveHostKey('buildhost3')).toEqual({ key: 'beagle@buildhost3:2202', note: 'Read as the SSH host alias “buildhost3”.' });
      expect(mockTryRequest).toHaveBeenCalledWith('secret:resolveHost', { host: 'buildhost3' });
    });

    it('leaves out a note the backend did not give', async () => {
      mockTryRequest.mockResolvedValueOnce({ ok: true, value: { connectionKey: 'beagle@box:22', note: null } });
      expect(await resolveHostKey('beagle@box')).toEqual({ key: 'beagle@box:22' });
    });

    it('shows the backend refusal as written', async () => {
      mockTryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'The port must be from 1 to 65535.' } });
      expect(await resolveHostKey('beagle@host:99999')).toEqual({ error: 'The port must be from 1 to 65535.' });
    });

    it('never asks about a blank host', async () => {
      expect(await resolveHostKey('   ')).toHaveProperty('error');
      expect(mockTryRequest).not.toHaveBeenCalled();
    });
  });
});

describe('secret usage (SPEC §5.5)', () => {
  const secret = (name: string, rotatedAt?: string) =>
    ({ name, aliases: [], delivery: 'auto', scopes: ['local'], lastUsed: {}, redacted: true, createdAt: '', updatedAt: '', rotatedAt }) as never;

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

describe('valueSetText', () => {
  const now = Date.parse('2026-06-10T12:00:00Z');
  it('says when the value was set, preferring the last replacement', () => {
    expect(valueSetText({ createdAt: '2026-06-07T12:00:00Z' }, now)).toBe('set 3 days ago');
    expect(valueSetText({ createdAt: '2026-01-01T00:00:00Z', rotatedAt: '2026-06-10T10:00:00Z' }, now)).toBe('set 2 hours ago');
    expect(valueSetText({ createdAt: '2026-06-10T11:59:30Z' }, now)).toBe('set just now');
  });
  it('is empty when the vault did not say', () => {
    expect(valueSetText({ createdAt: '' }, now)).toBe('');
    expect(valueSetText({} as never, now)).toBe('');
  });
});

describe('saving says what happened to the value', () => {
  it('an edit that kept the stored value says so, distinctly from one that replaced it', () => {
    expect(savedSecretText('RELEASES_REPO_TOKEN', 'edit', false)).toBe('RELEASES_REPO_TOKEN: Saved — value unchanged');
    expect(savedSecretText('RELEASES_REPO_TOKEN', 'edit', true)).toBe('RELEASES_REPO_TOKEN: Saved — value replaced');
    expect(savedSecretText('NEW_KEY', 'create', true)).toBe('Added NEW_KEY');
  });

  it('a pasted value loses its line breaks, as the single-line field would drop them', () => {
    expect(pastedSecretValue('ghp_abc123\n')).toBe('ghp_abc123');
    expect(pastedSecretValue('ghp_abc123\r\n')).toBe('ghp_abc123');
    expect(pastedSecretValue('a b')).toBe('a b');
  });
});
