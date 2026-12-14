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
    expect(pinnedHosts.list()).toEqual([{ key: 'andy@10.0.0.3:22', uri: 'workspace://buildhost3', label: 'buildhost3', order: 0, source: 'inv' }]);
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
