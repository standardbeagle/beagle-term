import { describe, it, expect, vi, beforeEach } from 'vitest';

const tryRequest = vi.fn();
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => tryRequest(...a) }));
vi.mock('$lib/utils/host-name', () => ({ isThisComputer: (k: string) => k === 'me@thispc:22' }));

import { pinnedHosts } from './pinned-hosts.svelte';

const flush = () => new Promise((r) => setTimeout(r, 0));

beforeEach(() => {
  tryRequest.mockReset();
  pinnedHosts.reset();
});

describe('pinnedHosts', () => {
  it('lists a source that knows its keys at once, in its own order', () => {
    pinnedHosts.register('a', () => [
      { uri: 'workspace://b', key: 'me@b:22', label: 'b' },
      { uri: 'workspace://a', key: 'me@a:22', label: 'a' }
    ]);
    expect(pinnedHosts.list().map((h) => [h.key, h.order])).toEqual([['me@b:22', 0], ['me@a:22', 1]]);
    expect(tryRequest).not.toHaveBeenCalled();
  });

  it('asks the backend for a key it does not have, and lists the host only once it is known', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: { hosts: [{ uri: 'workspace://buildhost3', connectionKey: 'andy@10.0.0.3:22' }] } });
    pinnedHosts.register('inv', () => [{ uri: 'workspace://buildhost3', label: 'buildhost3' }, { uri: 'workspace://nope', label: 'nope' }]);
    expect(pinnedHosts.list()).toEqual([]);
    await flush();
    await flush();
    expect(tryRequest).toHaveBeenCalledWith('connection:resolve', { uris: ['workspace://buildhost3', 'workspace://nope'] });
    expect(pinnedHosts.list()).toEqual([{ key: 'andy@10.0.0.3:22', uri: 'workspace://buildhost3', configuredUri: 'workspace://buildhost3', label: 'buildhost3', order: 0, source: 'inv' }]);
    // An unkeyable URI is not asked again.
    pinnedHosts.list();
    await flush();
    expect(tryRequest).toHaveBeenCalledTimes(1);
  });

  it('asks again after a failed ask: could not ask is not "cannot be keyed"', async () => {
    tryRequest.mockResolvedValueOnce({ ok: false, error: { code: 'timeout', message: 'x' } });
    pinnedHosts.register('inv', () => [{ uri: 'workspace://buildhost3' }]);
    pinnedHosts.list();
    await flush();
    await flush();
    tryRequest.mockResolvedValueOnce({ ok: true, value: { hosts: [{ uri: 'workspace://buildhost3', connectionKey: 'k3' }] } });
    pinnedHosts.list();
    await flush();
    await flush();
    expect(pinnedHosts.list().map((h) => h.key)).toEqual(['k3']);
  });

  it('puts a lower rank first, and the first source to name a host wins', () => {
    pinnedHosts.register('inv', () => [{ uri: 'workspace://buildhost3', key: 'k3', label: 'buildhost3' }, { uri: 'workspace://b1', key: 'k1', label: 'buildhost1' }]);
    pinnedHosts.register('profiles', () => [{ uri: 'workspace://b1', key: 'k1', label: 'My build box' }], { rank: 0 });
    expect(pinnedHosts.list().map((h) => [h.key, h.label, h.source])).toEqual([
      ['k1', 'My build box', 'profiles'],
      ['k3', 'buildhost3', 'inv']
    ]);
  });

  it('leaves out this computer: it is the rail\'s own local row', () => {
    pinnedHosts.register('inv', () => [{ uri: 'workspace://thispc', key: 'me@thispc:22' }, { uri: 'workspace://x', key: 'local' }]);
    expect(pinnedHosts.list()).toEqual([]);
  });

  describe('a configured alias and the connections the window has', () => {
    const ALIAS = 'workspace://buildhost3';
    const ADDRESS = 'workspace://me@10.0.0.3';
    const answers: Record<string, object> = {
      [ALIAS]: { uri: ALIAS, connectionKey: 'me@buildhost3:22', endpoints: ['me@10.0.0.3:22'] },
      [ADDRESS]: { uri: ADDRESS, connectionKey: 'me@10.0.0.3:22', endpoints: ['me@10.0.0.3:22'] },
      'workspace://root@10.0.0.3': { uri: 'workspace://root@10.0.0.3', connectionKey: 'root@10.0.0.3:22', endpoints: ['root@10.0.0.3:22'] }
    };
    const listed = async (connections: { key: string; uri: string; connected: boolean }[]) => {
      tryRequest.mockImplementation(async (_t: string, p: { uris: string[] }) =>
        ({ ok: true, value: { hosts: p.uris.map((u) => answers[u]).filter(Boolean) } }));
      pinnedHosts.connections(() => connections);
      pinnedHosts.register('inv', () => [{ uri: ALIAS, label: 'buildhost3' }]);
      for (let i = 0; i < 4; i++) { pinnedHosts.list(); await flush(); }
      return pinnedHosts.list().map(({ key, uri, configuredUri, label }) => ({ key, uri, configuredUri, label }));
    };

    it('is the connection made at its address, under its own name', async () => {
      expect(await listed([{ key: 'me@10.0.0.3:22', uri: ADDRESS, connected: true }]))
        .toEqual([{ key: 'me@10.0.0.3:22', uri: ADDRESS, configuredUri: ALIAS, label: 'buildhost3' }]);
    });

    it('is its own connection when reached by the alias', async () => {
      expect(await listed([{ key: 'me@buildhost3:22', uri: ALIAS, connected: true }, { key: 'me@10.0.0.3:22', uri: ADDRESS, connected: false }]))
        .toEqual([{ key: 'me@buildhost3:22', uri: ALIAS, configuredUri: ALIAS, label: 'buildhost3' }]);
    });

    it('is itself when nothing is connected, and another login on that address is another host', async () => {
      const own = [{ key: 'me@buildhost3:22', uri: ALIAS, configuredUri: ALIAS, label: 'buildhost3' }];
      expect(await listed([])).toEqual(own);
      expect(await listed([{ key: 'root@10.0.0.3:22', uri: 'workspace://root@10.0.0.3', connected: true }])).toEqual(own);
    });

    it('asks again about a name that had no address, once there is a connection to compare with', async () => {
      answers['workspace://late'] = { uri: 'workspace://late', connectionKey: 'me@late:22', endpoints: ['me@late:22'], addressed: false };
      let connections: { key: string; uri: string; connected: boolean }[] = [];
      tryRequest.mockImplementation(async (_t: string, p: { uris: string[] }) =>
        ({ ok: true, value: { hosts: p.uris.map((u) => answers[u]).filter(Boolean) } }));
      pinnedHosts.connections(() => connections);
      pinnedHosts.register('inv', () => [{ uri: 'workspace://late' }]);
      for (let i = 0; i < 3; i++) { pinnedHosts.list(); await flush(); }
      expect(pinnedHosts.list()[0].key).toBe('me@late:22');
      answers['workspace://late'] = { uri: 'workspace://late', connectionKey: 'me@late:22', endpoints: ['me@10.0.0.3:22'], addressed: true };
      connections = [{ key: 'me@10.0.0.3:22', uri: ADDRESS, connected: true }];
      for (let i = 0; i < 3; i++) { pinnedHosts.list(); await flush(); }
      expect(pinnedHosts.list()[0].key).toBe('me@10.0.0.3:22');
    });
  });

  it('runs a source\'s start only while something reads, and stops it after', () => {
    const stop = vi.fn();
    const start = vi.fn(() => stop);
    pinnedHosts.register('inv', () => [], { start });
    expect(start).not.toHaveBeenCalled();
    const end = pinnedHosts.start();
    const end2 = pinnedHosts.start();
    expect(start).toHaveBeenCalledTimes(1);
    end();
    expect(stop).not.toHaveBeenCalled();
    end2();
    expect(stop).toHaveBeenCalledTimes(1);
  });
});
