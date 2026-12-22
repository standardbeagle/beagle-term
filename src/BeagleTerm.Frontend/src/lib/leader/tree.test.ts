import { describe, expect, it } from 'vitest';
import { contributedRun, contributeLeaderGroup, leaderGroups, LEADER_GROUPS } from './tree';

describe('contributed commands', () => {
  it('join a built-in group or make their own, never taking a built-in id, and leave with their removal', () => {
    const run = () => {};
    const off = contributeLeaderGroup({
      id: 'agents', label: 'agents', mnemonic: 'a',
      items: [
        { id: 'x:mine', label: 'Mine', mnemonic: 'm', seed: 1, run },
        { id: 'app:settings', label: 'Not this', mnemonic: 's', seed: 1, run },
      ],
    });
    const offOwn = contributeLeaderGroup({ id: 'mine', label: 'mine', mnemonic: 'm', items: [{ id: 'x:other', label: 'Other', mnemonic: 'o', seed: 1, run }] });
    const groups = leaderGroups();
    const agents = groups.find((g) => g.id === 'agents')!;
    expect(agents.items.map((i) => i.id)).toEqual([...LEADER_GROUPS.find((g) => g.id === 'agents')!.items.map((i) => i.id), 'x:mine']);
    expect(groups.find((g) => g.id === 'mine')!.items).toHaveLength(1);
    expect(contributedRun('x:mine')).toBe(run);
    off();
    offOwn();
    expect(leaderGroups()).toEqual([...LEADER_GROUPS]);
    expect(contributedRun('x:mine')).toBeNull();
  });
});
