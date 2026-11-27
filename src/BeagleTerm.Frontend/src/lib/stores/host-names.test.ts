import { afterEach, describe, expect, it, vi } from 'vitest';
import { hostNames, hostRename, MAX_HOST_NAME } from './host-names.svelte';

afterEach(() => hostNames.reset());

describe('hostNames', () => {
  it('keeps a trimmed, capped name and removes it on a blank one', () => {
    expect(hostNames.rename('me@box:22', '  Build   Box  ')).toBe('Build Box');
    expect(hostRename('me@box:22')).toBe('Build Box');
    hostNames.rename('me@box:22', 'x'.repeat(MAX_HOST_NAME + 10));
    expect(hostRename('me@box:22')).toHaveLength(MAX_HOST_NAME);
    expect(hostNames.rename('me@box:22', '   ')).toBeUndefined();
    expect(hostRename('me@box:22')).toBeUndefined();
  });

  it('never saves before the stored names have loaded, so they are not overwritten with nothing', () => {
    const save = vi.fn();
    let apply: (v: string | null) => void = () => {};
    hostNames.init({ load: (a) => { apply = a; }, save });

    hostNames.rename('local', 'Desk');
    expect(save).not.toHaveBeenCalled();

    apply(JSON.stringify({ 'me@box:22': 'Box', local: 'Old desk' }));
    expect(hostRename('me@box:22')).toBe('Box');
    // The rename made while loading wins over the stored one for that host, and is then saved.
    expect(hostRename('local')).toBe('Desk');
    expect(JSON.parse(save.mock.calls.at(-1)![0])).toEqual({ 'me@box:22': 'Box', local: 'Desk' });

    hostNames.rename('me@box:22', 'Build');
    expect(JSON.parse(save.mock.calls.at(-1)![0])).toEqual({ 'me@box:22': 'Build', local: 'Desk' });
  });

  it('ignores a corrupt preference instead of throwing', () => {
    hostNames.load('{not json');
    hostNames.load('["a"]');
    hostNames.load(JSON.stringify({ k: 5, j: ' ' }));
    expect(hostNames.all).toEqual({});
  });
});
