// @vitest-environment happy-dom
import { beforeEach, describe, expect, it, vi } from 'vitest';

const h = vi.hoisted(() => ({ profiles: [] as { value: string; browser: string; name: string }[] }));
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(), on: () => () => {}, onConnectionChange: () => () => {}, discardQueued: vi.fn(),
  isConnected: () => true, onMessage: () => () => {}, getConnectionStatus: () => 'connected',
}));
vi.mock('$lib/stores/rpc', async (original) => ({
  ...(await original<object>()), tryRequest: async () => ({ ok: true, value: { profiles: h.profiles } }),
}));

import './leader-entry';
import '$lib/components/rail/leader-entry';
import '$lib/components/fleet/leader-entry';
import { layoutTree } from '$lib/leader/assign';
import { contributedRun, leaderGroups } from '$lib/leader/tree';
import { browserProfile, browserProfiles } from '$lib/stores/browser-profile.svelte';

const mine = () => leaderGroups().find((g) => g.id === 'browser');
const chrome = (n: number, name: string) => ({ value: `chrome|Profile ${n}`, browser: 'Chrome', name });

beforeEach(async () => { h.profiles = []; await browserProfiles.refresh(); browserProfile.reset(); });

describe('the browser profiles in the leader menu', () => {
  it('are there while the computer has some, and choosing one is the setting', async () => {
    expect(mine()).toBeUndefined();
    h.profiles = [chrome(3, 'ai'), chrome(1, 'Work')];
    await browserProfiles.refresh();
    expect(mine()!.items.map((i) => i.label)).toEqual(['System default', 'Chrome: ai', 'Chrome: Work']);

    contributedRun('browser:chrome|Profile 3')!();
    expect(browserProfile.value).toBe('chrome|Profile 3');
    expect(browserProfiles.chosen?.name).toBe('ai');
    contributedRun('browser:default')!();
    expect(browserProfile.modified).toBe(false);

    h.profiles = [chrome(1, 'Work')];
    await browserProfiles.refresh();
    expect(contributedRun('browser:chrome|Profile 3')).toBeNull();
  });

  it('get a key each and move no other key at the top level', async () => {
    const root = () => layoutTree({ groups: leaderGroups() }).root.entries
      .map((e) => [e.code, e.kind === 'group' ? e.group.id : e.leaf.id] as const).filter(([, id]) => id !== 'browser');
    const before = root();
    h.profiles = [chrome(1, 'andy'), chrome(2, 'gandalf'), chrome(3, 'ai'), chrome(4, 'balrog')];
    await browserProfiles.refresh();
    expect(root()).toEqual(before);
    const group = layoutTree({ groups: leaderGroups() }).root.entries.flatMap((e) => (e.kind === 'group' && e.group.id === 'browser' ? [e.group] : []));
    expect(group[0]?.entries).toHaveLength(5);
  });
});
