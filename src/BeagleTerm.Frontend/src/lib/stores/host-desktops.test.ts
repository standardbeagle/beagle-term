import { describe, it, expect, vi, beforeEach } from 'vitest';
import { resolveFormats, useFormats } from '$lib/utils/formats.svelte';

const tryRequest = vi.fn();
const attachOwnedDesktop = vi.fn();
const createDesktop = vi.fn(() => 'new-id');
const sessionManagers = vi.hoisted(() => new Map<string, any>());

vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => tryRequest(...a) }));
const openTabs = vi.hoisted(() => ({ list: [] as { id: string }[] }));
vi.mock('./desktop.svelte', () => ({
  desktopStore: {
    get desktops() { return openTabs.list; },
    attachOwnedDesktop: (...a: unknown[]) => attachOwnedDesktop(...a),
    createDesktop: (...a: unknown[]) => createDesktop(...(a as []))
  }
}));
vi.mock('./session-manager.svelte', () => ({ sessionManagerStore: { sessionManagers } }));
const hostStates = vi.hoisted(() => new Map<string, { state: string }>());
const pinned = vi.hoisted(() => ({ list: [] as { key: string; uri: string; label: string | null; order: number; source: string }[] }));
vi.mock('./pinned-hosts.svelte', () => ({ pinnedHosts: { list: () => pinned.list, connections: () => {} } }));
vi.mock('./connection.svelte', () => ({ connectionStore: { getConnectionState: (k: string) => hostStates.get(k) } }));

import { heardDisconnect, resetHeardDisconnects } from './user-open';
import { noteDesktopEdit, resetGoneDesktops } from './desktop-edits';
import { learnConnectionKey, resetLearnedConnectionKeys } from '$lib/utils/connection';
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
  openTabs.list = [];
  resetGoneDesktops();
  resetLearnedConnectionKeys();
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

describe('a host that was down when this window asked it (model host-back-is-listed)', () => {
  const manager = { connectionKind: 'wsl', connectionUri: 'wsl://box', connectionKey: 'box', state: 'connected' };
  /** Listings answered one by one. */
  function slow() {
    const asked: { host: string; answer: (value: object) => void }[] = [];
    tryRequest.mockImplementation((_t: string, p: { host: string }) => new Promise((resolve) => {
      asked.push({ host: p.host, answer: (value) => resolve({ ok: true, value }) });
    }));
    return asked;
  }

  it('its late refusal does not put it back on the rail under an address nothing answers to', async () => {
    // A page that loads while the host is disconnected adopts a manager that reads connected, asks, and hears of the state then.
    const asked = slow();
    sessionManagers.set('a', manager);
    const first = hostDesktopsStore.refreshConnected();
    hostStates.set('box', { state: 'disconnected' });
    await hostDesktopsStore.refreshConnected();
    asked[0].answer({ status: 'unreachable' });
    await first;
    expect(hostDesktopsStore.listings).toEqual({});
    // Its connection is up before any session here is: it was then asked as `box`, which is no address.
    hostStates.set('box', { state: 'connected' });
    sessionManagers.clear();
    expect(hostDesktopsStore.liveHosts()).toEqual([]);
  });

  it('is asked again when it is back, though the first question is still out, and only that answer counts', async () => {
    const asked = slow();
    sessionManagers.set('a', manager);
    const first = hostDesktopsStore.refreshConnected();
    hostStates.set('box', { state: 'disconnected' });
    await hostDesktopsStore.refreshConnected();
    hostStates.set('box', { state: 'connected' });
    const second = hostDesktopsStore.refreshConnected();
    expect(asked.map((a) => a.host)).toEqual(['wsl://box', 'wsl://box']);
    asked[1].answer({ status: 'ok', desktops: [rec('d1')] });
    await second;
    asked[0].answer({ status: 'unreachable' });
    await first;
    expect(hostDesktopsStore.listings['box']).toMatchObject({ uri: 'wsl://box', status: 'ok', stale: false });
    expect(hostDesktopsStore.listings['box'].desktops.map((d) => d.id)).toEqual(['d1']);
  });

  it('the user\'s own Connect is answered, though the host is down while it runs', async () => {
    const asked = slow();
    const connect = hostDesktopsStore.refresh('box', { uri: 'wsl://box', label: 'Box' }, true);
    hostStates.set('box', { state: 'connecting' });
    await hostDesktopsStore.refreshConnected();
    asked[0].answer({ status: 'ok', desktops: [rec('d1')] });
    await connect;
    expect(hostDesktopsStore.listings['box']).toMatchObject({ uri: 'wsl://box', label: 'Box', status: 'ok', stale: false });
  });
});

describe('a host that goes away again', () => {
  const manager = { connectionKind: 'wsl', connectionUri: 'wsl://box', connectionKey: 'box', state: 'connected' };

  it.each([false, true])('ends the user\'s own question once that has brought it up (another host changed meanwhile: %s)', async (other) => {
    const asked: ((value: object) => void)[] = [];
    tryRequest.mockImplementation(() => new Promise((resolve) => { asked.push((value) => resolve({ ok: true, value })); }));
    const connect = hostDesktopsStore.refresh('box', { uri: 'wsl://box', label: 'Box' }, true);
    if (other) await hostDesktopsStore.refreshConnected(); // a host never listed and not up yet leaves the rail
    sessionManagers.set('a', manager);
    hostStates.set('box', { state: 'connected' });
    void hostDesktopsStore.refreshConnected();
    hostStates.set('box', { state: 'disconnected' });
    await hostDesktopsStore.refreshConnected();
    hostStates.set('box', { state: 'connected' });
    const back = hostDesktopsStore.refreshConnected();
    expect(asked).toHaveLength(2);
    asked[1]({ status: 'ok', desktops: [rec('d1')] });
    await back;
    asked[0]({ status: 'unreachable' });
    await connect;
    expect(hostDesktopsStore.listings['box']).toMatchObject({ status: 'ok', stale: false });
  });

  it('is not asked again by a reattach that ends after it left', async () => {
    sessionManagers.set('a', manager);
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [rec('d1', '2026-01-01')] } });
    await hostDesktopsStore.refreshConnected();
    let answer!: (v: object) => void;
    tryRequest.mockImplementation(() => new Promise((resolve) => { answer = resolve; }));
    const attaching = hostDesktopsStore.attach('box', 'd1');
    hostStates.set('box', { state: 'disconnected' });
    await hostDesktopsStore.refreshConnected();
    tryRequest.mockClear();
    answer({ ok: false, error: { message: 'gone' } });
    await attaching;
    expect(tryRequest).not.toHaveBeenCalled();
    expect(hostDesktopsStore.listings['box'].stale).toBe(true);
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
  it('reads as a clock time, with the date on another day', () => {
    useFormats(resolveFormats({ locale: 'en-US', hourCycle: 'h23' }));
    const now = new Date(2026, 10, 23, 15, 0).getTime();
    expect(lastSeenText(new Date(2026, 10, 23, 9, 5).getTime(), now)).toBe('last seen 09:05');
    expect(lastSeenText(new Date(2026, 10, 22, 14, 2).getTime(), now)).toBe('last seen Nov 22, 14:02');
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

  it('the rail\'s Connect says the user asked, and is not answered by a listing of the window\'s own', async () => {
    heardDisconnect(KEY, 'press-1');
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [] } });
    await Promise.all([hostDesktopsStore.refresh(KEY, AT), hostDesktopsStore.refresh(KEY, AT, true)]);
    resetHeardDisconnects();
    expect(tryRequest.mock.calls.map((c) => c[1])).toEqual([
      { host: HOST }, { host: HOST, userOpened: { seenDisconnects: ['press-1'] } }
    ]);
  });

  it('a listed host whose connection is up counts as connected, with no tab on it', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [rec('a')] } });
    await hostDesktopsStore.refresh(KEY, AT);
    tryRequest.mockClear();
    hostDesktopsStore.refreshConnected();
    expect(hostDesktopsStore.listings[KEY].stale).toBeTruthy();

    await hostDesktopsStore.refresh(KEY, AT);
    hostStates.set(KEY, { state: 'connected' });
    hostDesktopsStore.refreshConnected();
    expect(hostDesktopsStore.listings[KEY].stale).toBeFalsy();
  });

  it('lists a host once, though it was first listed under the address typed for it', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [rec('a')] } });
    const uri = 'workspace://me@alias';
    // Connected, and its connection key not reported yet: the address stands in for it.
    sessionManagers.set('s', { connectionKind: 'ssh', connectionUri: uri, state: 'connected' });
    hostStates.set('me@alias', { state: 'connected' });
    await hostDesktopsStore.refreshConnected();
    expect(Object.keys(hostDesktopsStore.listings)).toEqual(['me@alias']);

    learnConnectionKey(uri, 'me@alias:2232');
    sessionManagers.set('s', { connectionKind: 'ssh', connectionUri: uri, connectionKey: 'me@alias:2232', state: 'connected' });
    hostStates.set('me@alias:2232', { state: 'connected' });
    await hostDesktopsStore.refreshConnected();
    expect(Object.keys(hostDesktopsStore.listings)).toEqual(['me@alias:2232']);
    expect(hostDesktopsStore.liveHosts().map((h) => h.key)).toEqual(['me@alias:2232']);
  });

  describe('a host whose connection key arrives after it was listed', () => {
    const uri = 'workspace://me@alias';
    const typed = 'me@alias';
    const key = 'me@alias:2232';
    const listed = (...ids: string[]) => ({ ok: true, value: { status: 'ok', desktops: ids.map((id) => rec(id, 'x')) } });
    const keys = () => Object.keys(hostDesktopsStore.listings);

    beforeEach(async () => {
      tryRequest.mockResolvedValue(listed('a'));
      await hostDesktopsStore.refresh(typed, { uri });
      expect(keys()).toEqual([typed]);
    });

    it('stands under the key at once, with its desktops, and keeps them when it cannot be asked again', async () => {
      learnConnectionKey(uri, key);
      expect(keys()).toEqual([key]);
      tryRequest.mockResolvedValue({ ok: false, error: new Error('no answer') });
      await hostDesktopsStore.refresh(key, { uri });
      expect(keys()).toEqual([key]);
      expect(hostDesktopsStore.listings[key]).toMatchObject({ key, status: 'unreachable' });
      expect(hostDesktopsStore.listings[key].desktops.map((d) => d.id)).toEqual(['a']);
    });

    it('is joined with a listing already made under the key', async () => {
      hostDesktopsStore.setClock(() => Date.now() + 1000);
      tryRequest.mockResolvedValue(listed('a', 'b'));
      await hostDesktopsStore.refresh(key, { uri: 'workspace://me@alias:2232' });
      hostDesktopsStore.setClock(() => Date.now());
      expect(keys()).toHaveLength(2);
      learnConnectionKey(uri, key);
      expect(keys()).toEqual([key]);
      expect(hostDesktopsStore.listings[key].desktops.map((d) => d.id)).toEqual(['a', 'b']);
    });

    it('takes the answer to a question asked before the key was known', async () => {
      let answer!: (v: unknown) => void;
      tryRequest.mockReturnValueOnce(new Promise((r) => (answer = r)));
      const asked = hostDesktopsStore.refresh(typed, { uri });
      learnConnectionKey(uri, key);
      answer(listed('b'));
      await asked;
      expect(keys()).toEqual([key]);
      expect(hostDesktopsStore.listings[key].desktops.map((d) => d.id)).toEqual(['b']);
    });

    it('stays one listing when a desktop was just created on it', async () => {
      vi.useFakeTimers();
      try {
        hostDesktopsStore.createOn(uri);
        learnConnectionKey(uri, key);
        await vi.advanceTimersByTimeAsync(600);
      } finally {
        vi.useRealTimers();
      }
      expect(keys()).toEqual([key]);
    });

    it('stays one listing, no longer attaching, when the key arrives during an attach', async () => {
      let answer!: (v: unknown) => void;
      tryRequest.mockReturnValueOnce(new Promise((r) => (answer = r)));
      const attached = hostDesktopsStore.attach(typed, 'a');
      learnConnectionKey(uri, key);
      expect(hostDesktopsStore.listings[key].attaching).toBe('a');
      answer({ ok: true, value: { desktops: [rec('a')] } });
      expect(await attached).toBe(true);
      expect(keys()).toEqual([key]);
      expect(hostDesktopsStore.listings[key].attaching).toBeNull();
    });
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

  it('finds the desktop a terminal is recorded on, as a tile or in a block, unless it is a tab here or the host is away', async () => {
    const at = { key: KEY, id: 'a', name: 'a' };
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [
      { ...rec('a'), processes: [{ id: 't', daemonProcessId: 'tile' }], attachments: [{ kind: 'pty', id: 'block' }, { kind: 'editor', id: 'file' }] }
    ] } });
    await hostDesktopsStore.refresh(KEY, AT);
    expect(['tile', 'block', 'file', 'other'].map((id) => hostDesktopsStore.notOpenWith(id))).toEqual([at, at, undefined, undefined]);
    openTabs.list = [{ id: 'a' }];
    expect(hostDesktopsStore.notOpenWith('tile')).toBeUndefined();
    openTabs.list = [];
    await hostDesktopsStore.refreshConnected(); // not connected any more
    expect(hostDesktopsStore.listings[KEY].stale).toBe(true);
    expect(hostDesktopsStore.notOpenWith('tile')).toBeUndefined();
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
      expect(createDesktop).toHaveBeenCalledWith('N', HOST, { byUser: true });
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

describe('a listing follows its daemon', () => {
  const ok = (...desktops: unknown[]) => ({ ok: true, value: { status: 'ok', desktops } });
  const ids = () => hostDesktopsStore.listings[KEY].desktops.map((d) => d.id);
  const list = async (...desktops: unknown[]) => {
    sessionManagers.set('sm', { connectionKind: 'ssh', connectionUri: HOST, connectionKey: KEY, state: 'connected' });
    tryRequest.mockResolvedValue(ok(...desktops));
    await hostDesktopsStore.refresh(KEY, AT);
  };

  it('drops a desktop another client shut down, and renames and closes one', async () => {
    await list(rec('a'), rec('b'));
    hostDesktopsStore.applyChange({ host: HOST, op: 'shutdown', removed: ['a'] });
    expect(ids()).toEqual(['b']);
    hostDesktopsStore.applyChange({ host: HOST, op: 'rename', desktops: [{ id: 'b', name: 'B2', processes: [] }] });
    hostDesktopsStore.applyChange({ host: HOST, op: 'detach', desktops: [{ id: 'b', name: 'B2', detachedAt: '2026-12-14', processes: [] }] });
    expect(hostDesktopsStore.listings[KEY].desktops[0]).toMatchObject({ name: 'B2', detachedAt: '2026-12-14', processCount: 0, empty: true });
  });

  it("applies this window's own shutdown, close and rename at once", async () => {
    await list(rec('a'), rec('b'));
    noteDesktopEdit({ kind: 'renamed', id: 'b', name: 'mine' });
    noteDesktopEdit({ kind: 'closed', id: 'b', at: '2026-12-14' });
    noteDesktopEdit({ kind: 'gone', id: 'a' });
    expect(hostDesktopsStore.listings[KEY].desktops).toMatchObject([{ id: 'b', name: 'mine', detachedAt: '2026-12-14' }]);
  });

  it('never brings back a desktop that was shut down while the host was being listed', async () => {
    await list(rec('a'), rec('b'));
    let answer!: (v: unknown) => void;
    tryRequest.mockImplementationOnce(() => new Promise((r) => { answer = r; }));
    const listing = hostDesktopsStore.refresh(KEY);
    noteDesktopEdit({ kind: 'gone', id: 'a' });
    answer(ok(rec('a'), rec('b')));
    await listing;
    expect(ids()).toEqual(['b']);
  });

  it('reads the host again for a desktop it has not listed, once for a burst, and not once it is down', async () => {
    vi.useFakeTimers();
    try {
      await list(rec('a'));
      tryRequest.mockClear();
      tryRequest.mockResolvedValue(ok(rec('a'), rec('new')));
      const made = { host: HOST, op: 'create', desktopId: 'new', desktops: [{ id: 'new', name: 'new', processes: [] }] };
      hostDesktopsStore.applyChange(made);
      hostDesktopsStore.applyChange({ ...made, op: 'addProcess' });
      await vi.advanceTimersByTimeAsync(500);
      expect(tryRequest).toHaveBeenCalledTimes(1);
      expect(ids()).toEqual(['a', 'new']);

      hostDesktopsStore.applyChange({ host: HOST, op: 'create', desktopId: 'x', desktops: [{ id: 'x', name: 'x' }] });
      hostStates.set(KEY, { state: 'disconnected' });
      await vi.advanceTimersByTimeAsync(500);
      expect(tryRequest).toHaveBeenCalledTimes(1);
    } finally {
      vi.useRealTimers();
    }
  });

  it('calls a desktop empty only when nothing on it would be ended or lost', () => {
    const of = (over: object) => toHostDesktop({ id: 'x', processes: [], attachments: [], ...over }).empty;
    expect(of({})).toBe(true);
    expect(of({ processes: [{ type: 'browser' }], attachments: [{ kind: 'widget' }] })).toBe(true);
    expect(of({ processes: [{ type: 'powershell', state: 'running' }] })).toBe(false);
    expect(of({ attachments: [{ kind: 'acp' }] })).toBe(false);
    expect(of({ attachments: [{ kind: 'editor' }] })).toBe(false);
  });
});
