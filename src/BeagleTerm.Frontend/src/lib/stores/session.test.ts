import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

/**
 * Profile operations report what they came to. Save, delete and connect used to resolve `void`
 * whatever the backend said, so the editor claimed "Saved" for a refused save and a failed
 * profile connect went to the console while the user looked at an empty desktop.
 */

const { handlers, mockSend, connectionListeners, mockCreateAndConnect, mockShowToast } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  connectionListeners: new Set<(change: unknown) => void>(),
  mockCreateAndConnect: vi.fn(),
  mockShowToast: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn((handler: (change: unknown) => void) => {
    connectionListeners.add(handler);
    return () => connectionListeners.delete(handler);
  })
}));

vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: {
    activeDesktopId: 'd-active',
    createAndConnectProcess: (...args: unknown[]) => mockCreateAndConnect(...args)
  }
}));

vi.mock('$lib/stores/notifications.svelte', () => ({
  notificationStore: { record: () => ({}), showToast: (...args: unknown[]) => mockShowToast(...args) }
}));

import { sessionStore } from './session.svelte';

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

/** The correlation id of the most recent request of `type`. */
function lastRequestId(type: string): string {
  const call = mockSend.mock.calls.findLast(([t]) => t === type);
  expect(call, `${type} was sent`).toBeDefined();
  return (call![1] as { correlationId: string }).correlationId;
}

const sshProfile = {
  id: 'p-1', name: 'Build box', transportKind: 'ssh' as const, hostname: 'build', sortOrder: 0
};

beforeEach(async () => {
  handlers.clear();
  mockSend.mockClear();
  mockCreateAndConnect.mockClear();
  mockShowToast.mockClear();
  // connectionListeners is NOT cleared: rpc.ts subscribes once, for the life of the module.
  sessionStore.initialize();
  // initialize() loads the list and the history; answer both so nothing is left pending.
  emit('profile:list:result', { correlationId: lastRequestId('profile:list'), profiles: [sshProfile] });
  emit('history:recent:result', { correlationId: lastRequestId('history:recent'), entries: [] });
  for (let i = 0; i < 5; i++) await Promise.resolve();
  expect(sessionStore.profiles.map((p) => p.id)).toEqual(['p-1']);
});

afterEach(() => {
  sessionStore.cleanup();
});

describe('createProfile / updateProfile', () => {
  it('resolves with the stored profile when the backend confirms', async () => {
    const pending = sessionStore.createProfile({ name: 'New', transportKind: 'wsl', distro: 'Ubuntu' });
    const created = { id: 'p-2', name: 'New', transportKind: 'wsl', distro: 'Ubuntu', sortOrder: 1 };
    emit('profile:created', { correlationId: lastRequestId('profile:create'), profile: created });

    const outcome = await pending;
    expect(outcome).toEqual({ ok: true, value: created });
    expect(sessionStore.profiles.map((p) => p.id)).toEqual(['p-1', 'p-2']);
  });

  it('a validation refusal is a failure carrying the backend reason, and changes nothing', async () => {
    const pending = sessionStore.createProfile({ name: 'No host', transportKind: 'ssh' });
    emit('profile:error', {
      correlationId: lastRequestId('profile:create'),
      error: 'Hostname is required for SSH profiles'
    });

    const outcome = await pending;
    expect(outcome.ok).toBe(false);
    if (outcome.ok) return;
    expect(outcome.error.code).toBe('backend');
    expect(outcome.error.message).toContain('Hostname is required');
    expect(sessionStore.profiles.map((p) => p.id)).toEqual(['p-1']);
  });

  it('a storage failure is a failure, not a silent success', async () => {
    const pending = sessionStore.updateProfile('p-1', { name: 'Renamed' });
    emit('profile:error', {
      correlationId: lastRequestId('profile:update'),
      error: 'The request failed on the backend (SqliteException). See the diagnostic log for details.'
    });

    const outcome = await pending;
    expect(outcome.ok).toBe(false);
    if (!outcome.ok) expect(outcome.error.message).toContain('SqliteException');
    expect(sessionStore.profiles[0].name).toBe('Build box');
  });

  it('an unrelated profile error does not settle this save', async () => {
    let settled = false;
    const pending = sessionStore.updateProfile('p-1', { name: 'Renamed' }).then((o) => { settled = true; return o; });
    emit('profile:error', { correlationId: 'someone-else', error: 'not yours' });
    await Promise.resolve();
    expect(settled).toBe(false);

    const updated = { ...sshProfile, name: 'Renamed' };
    emit('profile:updated', { correlationId: lastRequestId('profile:update'), profile: updated });
    expect(await pending).toEqual({ ok: true, value: updated });
  });

  it('the caller aborting (the editor closed) settles as aborted', async () => {
    const controller = new AbortController();
    const pending = sessionStore.createProfile({ name: 'x', transportKind: 'wsl', distro: 'U' },
      { signal: controller.signal });
    controller.abort();

    const outcome = await pending;
    expect(outcome.ok).toBe(false);
    if (!outcome.ok) expect(outcome.error.code).toBe('aborted');
  });

  it('a dropped backend link settles a pending save as disconnected', async () => {
    const pending = sessionStore.createProfile({ name: 'x', transportKind: 'wsl', distro: 'U' });
    connectionListeners.forEach((l) => l({ status: 'disconnected', reconnected: false }));

    const outcome = await pending;
    expect(outcome.ok).toBe(false);
    if (!outcome.ok) expect(outcome.error.code).toBe('disconnected');
  });
});

describe('deleteProfile', () => {
  it('rolls the optimistic removal back and reports the refusal', async () => {
    const pending = sessionStore.deleteProfile('p-1');
    expect(sessionStore.profiles).toHaveLength(0);

    emit('profile:error', {
      correlationId: lastRequestId('profile:delete'),
      error: 'Imported SSH config profiles cannot be deleted here.'
    });
    const outcome = await pending;
    expect(outcome.ok).toBe(false);
    if (!outcome.ok) expect(outcome.error.message).toContain('cannot be deleted');
    expect(sessionStore.profiles.map((p) => p.id)).toEqual(['p-1']);
  });

  it('resolves ok when the backend confirms', async () => {
    const pending = sessionStore.deleteProfile('p-1');
    emit('profile:deleted', { correlationId: lastRequestId('profile:delete'), id: 'p-1' });
    expect(await pending).toEqual({ ok: true, value: undefined });
    expect(sessionStore.profiles).toHaveLength(0);
  });
});

describe('connectProfile', () => {
  it('a refused connect raises a lasting toast naming the profile, not a console line', async () => {
    const pending = sessionStore.connectProfile('p-1', 'd-1');
    emit('profile:error', { correlationId: lastRequestId('profile:connect'), error: 'Profile not found' });

    const outcome = await pending;
    expect(outcome.ok).toBe(false);
    expect(mockShowToast).toHaveBeenCalledWith('Connection failed', 'Profile not found', 'error',
      expect.objectContaining({ demand: 'Decide', groupKey: 'connection:failed' }));
    expect(mockCreateAndConnect).not.toHaveBeenCalled();
  });

  it('an unreachable backend is reported in words, with where to try again', async () => {
    const pending = sessionStore.connectProfile('p-1', 'd-1');
    connectionListeners.forEach((l) => l({ status: 'disconnected', reconnected: false }));
    await pending;
    expect(mockShowToast).toHaveBeenCalledWith('Connection failed',
      expect.stringContaining("'Build box'"), 'error', expect.anything());
  });

  it('an accepted connect opens a tab that connects through the profile', async () => {
    const pending = sessionStore.connectProfile('p-1', 'd-1');
    expect(mockSend.mock.calls.findLast(([t]) => t === 'profile:connect')![1])
      .toMatchObject({ id: 'p-1', desktopId: 'd-1' });

    emit('profile:connecting', {
      correlationId: lastRequestId('profile:connect'),
      profileId: 'p-1',
      name: 'Build box',
      transportKind: 'ssh',
      host: 'workspace://deploy@build:22',
      desktopId: 'd-1'
    });
    expect(await pending).toEqual({ ok: true, value: undefined });

    // The tab is the /ssh stub (Connecting..., then a Retry on failure) carrying the profile id,
    // which the backend serves the connect from.
    expect(mockCreateAndConnect).toHaveBeenCalledWith(
      'd-1', 'ssh', 'workspace://deploy@build:22', 'Build box', { profileId: 'p-1', byUser: true });
    expect(mockShowToast).not.toHaveBeenCalled();
  });

  it('a connect into the console answers its URI and opens no tab (the caller adds the machine)', async () => {
    const pending = sessionStore.connectProfileIntoConsole('p-1');
    expect(mockSend.mock.calls.findLast(([t]) => t === 'profile:connect')![1]).toMatchObject({ id: 'p-1', into: 'console' });
    emit('profile:connecting', {
      correlationId: lastRequestId('profile:connect'),
      profileId: 'p-1', name: 'Build box', transportKind: 'ssh', host: 'workspace://deploy@build:22', into: 'console'
    });
    expect(await pending).toMatchObject({ host: 'workspace://deploy@build:22', name: 'Build box' });
    expect(mockCreateAndConnect).not.toHaveBeenCalled();
  });

  it('a refused connect into the console says so and answers null', async () => {
    const pending = sessionStore.connectProfileIntoConsole('p-1');
    emit('profile:error', { correlationId: lastRequestId('profile:connect'), error: 'Profile not found' });
    expect(await pending).toBeNull();
    expect(mockShowToast).toHaveBeenCalledWith('Connection failed', 'Profile not found', 'error', expect.anything());
  });
});
