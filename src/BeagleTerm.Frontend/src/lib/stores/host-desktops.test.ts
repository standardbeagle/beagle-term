import { describe, it, expect, vi, beforeEach } from 'vitest';

const tryRequest = vi.fn();
const attachOwnedDesktop = vi.fn();
const createDesktop = vi.fn(() => 'new-id');
const sessionManagers = vi.hoisted(() => new Map<string, any>());

vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => tryRequest(...a) }));
vi.mock('./desktop.svelte', () => ({
  desktopStore: {
    attachOwnedDesktop: (...a: unknown[]) => attachOwnedDesktop(...a),
    createDesktop: (...a: unknown[]) => createDesktop(...(a as []))
  }
}));
vi.mock('./session-manager.svelte', () => ({ sessionManagerStore: { sessionManagers } }));
const hostStates = vi.hoisted(() => new Map<string, { state: string }>());
const pinned = vi.hoisted(() => ({ list: [] as { key: string; uri: string; label: string | null; order: number; source: string }[] }));
vi.mock('./pinned-hosts.svelte', () => ({ pinnedHosts: { list: () => pinned.list, connections: () => {} } }));
vi.mock('./connection.svelte', () => ({ connectionStore: { getConnectionState: (k: string) => hostStates.get(k) } }));

import { knownConnections, hostDesktopsStore, connectedHosts, connectedHostUris, toHostDesktop, lastSeenText } from './host-desktops.svelte';

const HOST = 'workspace://me@box:22';
const KEY = 'me@box:22';
const AT = { uri: HOST, label: 'box' };
const rec = (id: string, detachedAt?: string) => ({ id, name: id, detachedAt, processes: [{ id: 'p' }] });

beforeEach(() => {
  tryRequest.mockReset();
  attachOwnedDesktop.mockReset();
  sessionManagers.clear();
  hostStates.clear();
  pinned.list = [];
  hostDesktopsStore.reset();
});

describe('connectedHostUris', () => {
  it('lists distinct connected non-local hosts only', () => {
    expect(
      connectedHostUris([
        { connectionKind: 'local', connectionUri: null, state: 'connected' },
        { connectionKind: 'ssh', connectionUri: HOST, state: 'connected' },
        { connectionKind: 'ssh', connectionUri: HOST, state: 'connected' },
        { connectionKind: 'wsl', connectionUri: 'wsl://x', state: 'connecting' }
      ])
    ).toEqual([HOST]);
  });
});

describe('connectedHostUris (one daemon, two spellings)', () => {
  it('lists a daemon once when its sessions name it two ways', () => {
    expect(
      connectedHostUris([
        { connectionKind: 'ssh', connectionUri: 'workspace://u@h:2232', connectionKey: 'u@h:2232', state: 'connected' },
        { connectionKind: 'ssh', connectionUri: 'workspace://u@h', connectionKey: 'u@h:2232', state: 'connected' }
      ])
    ).toEqual(['workspace://u@h']);
  });
});

describe('connectedHosts', () => {
  it('keys each daemon by its connection key and keeps its URI and label', () => {
    expect(
      connectedHosts([
        { connectionKind: 'ssh', connectionUri: 'workspace://u@h:2232', connectionKey: 'u@h:2232', hostLabel: 'h', state: 'connected' },
        { connectionKind: 'ssh', connectionUri: 'workspace://u@h', connectionKey: 'u@h:2232', state: 'connected' },
        { connectionKind: 'wsl', connectionUri: 'wsl://Ubuntu', state: 'connected' }
      ])
    ).toEqual([
      { key: 'u@h:2232', uri: 'workspace://u@h', label: 'h' },
      { key: 'Ubuntu', uri: 'wsl://Ubuntu', label: null }
    ]);
  });
});

describe('connectedHosts (a host that is down)', () => {
  // A manager adopted from sm:active-list can still read `connected` after its host dropped. A
  // host the window called connected was listed, and listing connects it: a Disconnect was undone.
  it('leaves out a host whose own state is not connected, whatever its managers say', () => {
    const managers = [
      { connectionKind: 'ssh', connectionUri: 'workspace://u@h', connectionKey: 'u@h:2232', state: 'disconnected' },
      { connectionKind: 'ssh', connectionUri: 'workspace://u@h:2232', connectionKey: 'u@h:2232', state: 'connected' }
    ];
    expect(connectedHosts(managers, () => 'disconnected')).toEqual([]);
    expect(connectedHosts(managers, () => 'connecting')).toEqual([]);
    expect(connectedHosts(managers, () => 'connected').map((h) => h.key)).toEqual(['u@h:2232']);
    // No state known for the key: the managers decide, as before.
    expect(connectedHosts(managers, () => undefined).map((h) => h.key)).toEqual(['u@h:2232']);
  });

  it('refreshConnected asks no host that is down, and keeps its listing stale', async () => {
    sessionManagers.set('a', { connectionKind: 'ssh', connectionUri: HOST, connectionKey: KEY, state: 'connected' });
    tryRequest.mockResolvedValue({ ok: true, value: { host: HOST, status: 'ok', desktops: [rec('d1')] } });
    await hostDesktopsStore.refreshConnected();
    expect(tryRequest).toHaveBeenCalledTimes(1);
    hostStates.set(KEY, { state: 'disconnected' });
    await hostDesktopsStore.refreshConnected();
    expect(tryRequest).toHaveBeenCalledTimes(1);
    expect(hostDesktopsStore.listings[KEY]?.stale).toBe(true);
  });
});

describe('knownConnections', () => {
  it('names every SSH host by the key it is reported under, with or without a reported state', () => {
    const sm = (key: string, state: string) => ({ connectionKind: 'ssh', connectionUri: `workspace://${key.split(':')[0]}`, connectionKey: key, state });
    expect(knownConnections(
      [sm('me@10.0.0.1:22', 'connected'), sm('me@10.0.0.2:22', 'connected'), { connectionKind: 'wsl', connectionUri: 'wsl://Ubuntu', connectionKey: 'Ubuntu', state: 'connected' }],
      [['me@10.0.0.2:22', { state: 'disconnected' }], ['me@10.0.0.3:22', { state: 'failed' }], ['local', { state: 'connected' }]]
    )).toEqual([
      { key: 'me@10.0.0.1:22', uri: 'workspace://me@10.0.0.1', connected: true },
      { key: 'me@10.0.0.2:22', uri: 'workspace://me@10.0.0.2', connected: false },
      { key: 'me@10.0.0.3:22', uri: 'workspace://me@10.0.0.3:22', connected: false }
    ]);
  });
});

describe('lastSeenText', () => {
  it('reads as a 24-hour clock time', () => {
    expect(lastSeenText(new Date(2026, 10, 23, 14, 2).getTime())).toBe('last seen 14:02');
    expect(lastSeenText(new Date(2026, 10, 23, 9, 5).getTime())).toBe('last seen 09:05');
  });
});

describe('toHostDesktop', () => {
  it('counts processes', () => {
    expect(toHostDesktop(rec('a')).processCount).toBe(1);
  });
});

describe('hostDesktopsStore', () => {
  it('stores a listing', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [rec('a')] } });
    await hostDesktopsStore.refresh(KEY, AT);
    expect(hostDesktopsStore.listings[KEY].status).toBe('ok');
    expect(hostDesktopsStore.listings[KEY].desktops.map((d) => d.id)).toEqual(['a']);
  });

  it('asks a host once while its listing is still pending', async () => {
    let release!: (v: unknown) => void;
    tryRequest.mockImplementationOnce(() => new Promise((r) => { release = r; }));
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [] } });
    const first = hostDesktopsStore.refresh(KEY, AT);
    const second = hostDesktopsStore.refresh(KEY, AT);
    expect(tryRequest).toHaveBeenCalledTimes(1);
    release({ ok: true, value: { status: 'ok', desktops: [] } });
    await Promise.all([first, second]);
    await hostDesktopsStore.refresh(KEY, AT);
    expect(tryRequest).toHaveBeenCalledTimes(2);
  });

  it('keeps the last listing when the host cannot be asked', async () => {
    tryRequest.mockResolvedValueOnce({ ok: true, value: { status: 'ok', desktops: [rec('a')] } });
    await hostDesktopsStore.refresh(KEY, AT);
    tryRequest.mockResolvedValueOnce({ ok: true, value: { status: 'unreachable', desktops: [] } });
    await hostDesktopsStore.refresh(KEY, AT);
    expect(hostDesktopsStore.listings[KEY].status).toBe('unreachable');
    expect(hostDesktopsStore.listings[KEY].desktops).toHaveLength(1);
  });

  it('treats a failed request as unreachable, not empty', async () => {
    tryRequest.mockResolvedValue({ ok: false, error: { message: 'x' } });
    await hostDesktopsStore.refresh(KEY, AT);
    expect(hostDesktopsStore.listings[KEY].status).toBe('unreachable');
  });

  it('attaches an attached desktop without a reattach round trip', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [rec('a')] } });
    await hostDesktopsStore.refresh(KEY, AT);
    expect(await hostDesktopsStore.attach(KEY, 'a')).toBe(true);
    expect(attachOwnedDesktop).toHaveBeenCalledWith('a', [expect.objectContaining({ id: 'a' })]);
    expect(tryRequest.mock.calls.some((c) => c[0] === 'desktop:reattach')).toBe(false);
  });

  it('reattaches a detached desktop first', async () => {
    tryRequest.mockImplementation(async (type: string) =>
      type === 'desktop:reattach'
        ? { ok: true, value: { desktops: [rec('d')] } }
        : { ok: true, value: { status: 'ok', desktops: [rec('d', '2026-10-23')] } }
    );
    await hostDesktopsStore.refresh(KEY, AT);
    expect(await hostDesktopsStore.attach(KEY, 'd')).toBe(true);
    expect(tryRequest.mock.calls.some((c) => c[0] === 'desktop:reattach')).toBe(true);
    expect(attachOwnedDesktop).toHaveBeenCalledWith('d', [expect.objectContaining({ id: 'd' })]);
  });

  it('lists by URI and keeps it beside the key', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [] } });
    await hostDesktopsStore.refresh(KEY, AT);
    expect(tryRequest).toHaveBeenCalledWith('desktop:list', { host: HOST }, expect.anything());
    expect(hostDesktopsStore.listingFor(KEY)).toMatchObject({ key: KEY, uri: HOST, label: 'box' });
  });

  it('keeps a failed attach on its row, with why, until the next try', async () => {
    tryRequest.mockImplementation(async (type: string) =>
      type === 'desktop:reattach'
        ? { ok: false, error: { message: 'held by another window' } }
        : { ok: true, value: { status: 'ok', desktops: [rec('d', '2026-10-23')] } }
    );
    await hostDesktopsStore.refresh(KEY, AT);
    expect(await hostDesktopsStore.attach(KEY, 'd')).toBe(false);
    expect(hostDesktopsStore.listings[KEY].attachError).toEqual({ id: 'd', message: 'held by another window' });
    tryRequest.mockImplementation(async (type: string) =>
      type === 'desktop:reattach'
        ? { ok: true, value: { desktops: [rec('d')] } }
        : { ok: true, value: { status: 'ok', desktops: [rec('d', '2026-10-23')] } }
    );
    expect(await hostDesktopsStore.attach(KEY, 'd')).toBe(true);
    expect(hostDesktopsStore.listings[KEY].attachError).toBeNull();
  });

  it('keeps the last good listing of a host, stale and timed, when it leaves connected (§4.2)', async () => {
    hostDesktopsStore.setClock(() => 1_000);
    sessionManagers.set('sm', { connectionKind: 'workspace', connectionUri: HOST, connectionKey: KEY, hostLabel: 'box', state: 'connected' });
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [rec('a')] } });
    await hostDesktopsStore.refreshConnected();
    expect(hostDesktopsStore.listings[KEY]).toMatchObject({ stale: false, asOf: 1_000 });

    sessionManagers.get('sm').state = 'disconnected';
    await hostDesktopsStore.refreshConnected();
    expect(hostDesktopsStore.listings[KEY]).toMatchObject({ stale: true, asOf: 1_000 });
    expect(hostDesktopsStore.listings[KEY].desktops.map((d) => d.id)).toEqual(['a']);
    // Nothing on a stale listing can be attached.
    await expect(hostDesktopsStore.attach(KEY, 'a')).resolves.toBe(false);
    expect(attachOwnedDesktop).not.toHaveBeenCalled();

    // Back: listed afresh, no longer stale.
    hostDesktopsStore.setClock(() => 2_000);
    sessionManagers.get('sm').state = 'connected';
    await hostDesktopsStore.refreshConnected();
    expect(hostDesktopsStore.listings[KEY]).toMatchObject({ stale: false, asOf: 2_000 });
  });

  it('drops a host that never gave a good listing when it leaves connected', async () => {
    sessionManagers.set('sm', { connectionKind: 'workspace', connectionUri: HOST, connectionKey: KEY, state: 'connected' });
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'unreachable', desktops: [] } });
    await hostDesktopsStore.refreshConnected();
    expect(hostDesktopsStore.listings[KEY]).toBeDefined();
    sessionManagers.get('sm').state = 'disconnected';
    await hostDesktopsStore.refreshConnected();
    expect(hostDesktopsStore.listings[KEY]).toBeUndefined();
  });

  it('creates on the chosen host', () => {
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [] } });
    vi.useFakeTimers();
    try {
      hostDesktopsStore.createOn(HOST, 'N');
      expect(createDesktop).toHaveBeenCalledWith('N', HOST);
    } finally {
      vi.clearAllTimers();
      vi.useRealTimers();
    }
  });
});

describe('a configured host (always show)', () => {
  it('is live once its connection is up, with no session manager on it, so Connect\'s listing does not go stale', async () => {
    pinned.list = [{ key: KEY, uri: HOST, label: 'box', order: 0, source: 'profiles' }];
    expect(hostDesktopsStore.liveHosts()).toEqual([]);
    hostStates.set(KEY, { state: 'connected' });
    expect(hostDesktopsStore.liveHosts()).toEqual([{ key: KEY, uri: HOST, label: 'box' }]);
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [rec('d1')] } });
    await hostDesktopsStore.refreshConnected();
    expect(hostDesktopsStore.listingFor(KEY)).toMatchObject({ status: 'ok', stale: false });
  });

  it('is never asked while it is not connected: nothing connects it but the user', async () => {
    pinned.list = [{ key: KEY, uri: HOST, label: 'box', order: 0, source: 'profiles' }];
    await hostDesktopsStore.refreshConnected();
    expect(tryRequest).not.toHaveBeenCalled();
  });
});
