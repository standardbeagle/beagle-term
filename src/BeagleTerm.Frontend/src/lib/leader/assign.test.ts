import { describe, expect, it } from 'vitest';
import {
  GROUP_PREFIX, MAX_ROOT_LEAVES, assignLevel, diffLayouts, hungarian, layoutCost, layoutTree, pathsOf, weightBand,
  type AssignItem, type LeaderLayout
} from './assign';
import { SELECTOR_KEYS, effortOf, codeOfUsKey } from './keys';
import { LEADER_GROUPS, type LeaderGroupSpec } from './tree';

function brute(cost: number[][]): number {
  const n = cost.length;
  const m = cost[0].length;
  let best = Infinity;
  const used = new Array(m).fill(false);
  const go = (r: number, sum: number) => {
    if (r === n) { best = Math.min(best, sum); return; }
    for (let c = 0; c < m; c++) {
      if (used[c]) continue;
      used[c] = true;
      go(r + 1, sum + cost[r][c]);
      used[c] = false;
    }
  };
  go(0, 0);
  return best;
}

/** A small deterministic PRNG, so the property cases are the same on every run. */
function rng(seed: number) {
  let s = seed >>> 0;
  return () => ((s = (s * 1664525 + 1013904223) >>> 0) / 2 ** 32);
}

describe('hungarian', () => {
  it('finds the minimum assignment, square and rectangular, against brute force', () => {
    const rand = rng(7);
    for (let t = 0; t < 60; t++) {
      const n = 1 + Math.floor(rand() * 5);
      const m = n + Math.floor(rand() * 3);
      const cost = Array.from({ length: n }, () => Array.from({ length: m }, () => Math.floor(rand() * 50)));
      const cols = hungarian(cost);
      expect(new Set(cols).size).toBe(n);
      expect(cols.reduce((s, c, r) => s + cost[r][c], 0)).toBe(brute(cost));
    }
  });
});

describe('assignLevel', () => {
  const home = SELECTOR_KEYS.map((k) => k.code);

  it('puts the most used command on the easiest key', () => {
    const items: AssignItem[] = [
      { id: 'rare', weight: 1, mnemonic: 'r' },
      { id: 'often', weight: 500, mnemonic: 'o' },
      { id: 'some', weight: 40, mnemonic: 's' },
    ];
    const keys = assignLevel(items);
    expect(effortOf(keys.get('often')!)).toBe(1.0);
    expect(effortOf(keys.get('often')!)).toBeLessThanOrEqual(effortOf(keys.get('some')!));
    expect(effortOf(keys.get('some')!)).toBeLessThan(effortOf(keys.get('rare')!));
  });

  it('lets the mnemonic choose between keys of equal effort (j over f for "jump")', () => {
    expect(assignLevel([{ id: 'jump', weight: 100, mnemonic: 'j' }]).get('jump')).toBe('KeyJ');
    expect(assignLevel([{ id: 'find', weight: 100, mnemonic: 'f' }]).get('find')).toBe('KeyF');
  });

  it('lets the mnemonic choose between commands used about equally often', () => {
    const keys = assignLevel([
      { id: 'jump', weight: 100, mnemonic: 'j' },
      { id: 'find', weight: 98, mnemonic: 'f' },
      { id: 'dock', weight: 97, mnemonic: 'd' },
    ]);
    // Same band: each gets its own letter rather than the heaviest taking f (the first key of equal effort).
    expect(weightBand(100)).toBe(weightBand(97));
    expect(keys.get('jump')).toBe('KeyJ');
    expect(keys.get('find')).toBe('KeyF');
    expect(keys.get('dock')).toBe('KeyD');
  });

  it('never trades effort for a mnemonic between bands', () => {
    const keys = assignLevel([
      { id: 'zoom', weight: 300, mnemonic: 'z' },
      { id: 'aa', weight: 3, mnemonic: 'f' },
    ]);
    expect(effortOf(keys.get('zoom')!)).toBe(1.0);
  });

  it('keeps pins where they are and places only the rest', () => {
    const pins = new Map([['often', 'KeyA']]);
    const keys = assignLevel([
      { id: 'often', weight: 500, mnemonic: 'o' },
      { id: 'next', weight: 50, mnemonic: 'n' },
    ], { pins });
    expect(keys.get('often')).toBe('KeyA');
    expect(effortOf(keys.get('next')!)).toBe(1.0);
  });

  it('leaves out the lightest when there are more commands than keys', () => {
    const items = Array.from({ length: home.length + 3 }, (_, i) => ({ id: `c${i}`, weight: 100 - i, mnemonic: '' }));
    const keys = assignLevel(items);
    expect(keys.size).toBe(home.length);
    for (let i = home.length; i < items.length; i++) expect(keys.has(`c${i}`)).toBe(false);
  });

  it('reaches the minimum Σ band × effort (brute force on small levels)', () => {
    const rand = rng(11);
    const codes = ['KeyF', 'KeyD', 'KeyS', 'KeyA', 'KeyG', 'KeyR'];
    for (let t = 0; t < 40; t++) {
      const n = 1 + Math.floor(rand() * 5);
      const items = Array.from({ length: n }, (_, i) => ({ id: `i${i}`, weight: Math.floor(rand() * 300), mnemonic: 'x' }));
      const keys = assignLevel(items, { keys: codes });
      const got = items.reduce((s, it) => s + Math.max(1, weightBand(it.weight)) * effortOf(keys.get(it.id)!), 0);
      const cost = items.map((it) => codes.map((c) => Math.max(1, weightBand(it.weight)) * effortOf(c)));
      expect(got).toBeCloseTo(brute(cost), 6);
    }
  });
});

describe('layoutTree', () => {
  const fresh = layoutTree({ groups: LEADER_GROUPS });
  const rootKeyOf = (layout: LeaderLayout, id: string) => layout.root.entries.find(
    (e) => (e.kind === 'group' ? GROUP_PREFIX + e.group.id : e.leaf.id) === id)?.code;

  it('gives every group a key at the top level, and promotes the most used commands beside them', () => {
    expect(fresh.problems).toEqual([]);
    const groups = fresh.root.entries.filter((e) => e.kind === 'group').map((e) => e.kind === 'group' && e.group.id);
    expect(groups.sort()).toEqual(LEADER_GROUPS.map((g) => g.id).sort());
    const leaves = fresh.root.entries.filter((e) => e.kind === 'leaf');
    expect(leaves.length).toBeLessThanOrEqual(MAX_ROOT_LEAVES);
    expect(leaves.map((e) => e.kind === 'leaf' && e.leaf.id)).toContain('process:new');
    expect(leaves.map((e) => e.kind === 'leaf' && e.leaf.id)).toContain('pane:split');
  });

  it('puts the seeded top command (New terminal) on an index finger of the home row', () => {
    expect(effortOf(rootKeyOf(fresh, 'process:new')!)).toBe(1.0);
  });

  it('never promotes a command that asks before it ends work', () => {
    for (const e of fresh.root.entries) if (e.kind === 'leaf') expect(e.leaf.confirm).toBeFalsy();
  });

  it('is deterministic', () => {
    expect(layoutTree({ groups: LEADER_GROUPS }).learned).toEqual(fresh.learned);
  });

  it('no two commands share a key on one level', () => {
    const levels = [fresh.root, ...fresh.root.entries.flatMap((e) => (e.kind === 'group' ? [e.group] : []))];
    for (const level of levels) {
      const codes = level.entries.map((e) => e.code);
      expect(new Set(codes).size).toBe(codes.length);
    }
  });

  it('follows real use: a command used a lot moves to an easy single key on a fresh layout', () => {
    const usage = { 'files:tree': 400 };
    const layout = layoutTree({ groups: LEADER_GROUPS, usage });
    expect(effortOf(rootKeyOf(layout, 'files:tree')!)).toBe(1.0);
    expect(layoutCost(layout, usage)).toBeLessThan(layoutCost(fresh, usage));
  });

  it('stays as learned when use changes: nothing moves under the user', () => {
    const layout = layoutTree({ groups: LEADER_GROUPS, usage: { 'files:tree': 400 }, learned: fresh.learned });
    expect(layout.learned).toEqual(fresh.learned);
  });

  it('places a command added since (a contributed group) without moving the learned ones', () => {
    const extra: LeaderGroupSpec = {
      id: 'actions', label: 'actions', mnemonic: 'x',
      items: [{ id: 'action:deploy', label: 'Deploy', mnemonic: 'd', seed: 5 }],
    };
    const layout = layoutTree({ groups: [...LEADER_GROUPS, extra], learned: fresh.learned });
    for (const [code, id] of Object.entries(fresh.learned.root)) expect(layout.learned.root[code]).toBe(id);
    expect(Object.values(layout.learned.root)).toContain('+actions');
    expect(Object.values(layout.learned.groups.actions)).toEqual(['action:deploy']);
  });

  it('re-optimize proposes a layout and says exactly what moves', () => {
    const usage = { 'files:tree': 400 };
    const proposed = layoutTree({ groups: LEADER_GROUPS, usage });
    const moves = diffLayouts(fresh.learned, proposed.learned);
    const tree = moves.find((m) => m.id === 'files:tree')!;
    expect(tree.from).toHaveLength(2);
    expect(tree.to).toHaveLength(1);
    for (const m of moves) expect(m.from?.join() ?? null).not.toBe(m.to?.join() ?? null);
    expect(diffLayouts(fresh.learned, fresh.learned)).toEqual([]);
  });

  it('applies the user\'s KDL bindings over everything, displacing what was there', () => {
    const z = codeOfUsKey('f')!;
    const layout = layoutTree({
      groups: LEADER_GROUPS, learned: fresh.learned,
      overrides: [
        { code: z, id: 'app:settings' },
        { code: codeOfUsKey('j')!, id: 'files' },
        { code: codeOfUsKey('s')!, id: 'pane:zoom', in: 'pane' },
      ],
    });
    expect(layout.problems).toEqual([]);
    expect(layout.learned.root[z]).toBe('app:settings');
    expect(layout.learned.root[codeOfUsKey('j')!]).toBe('+files');
    expect(layout.learned.groups.pane[codeOfUsKey('s')!]).toBe('pane:zoom');
    // The displaced keep a key.
    const paths = pathsOf(layout.learned);
    expect(paths.get('process:new')).toBeTruthy();
    expect(paths.get('pane:split')).toBeTruthy();
    const entry = layout.root.entries.find((e) => e.code === z)!;
    expect(entry.overridden).toBe(true);
  });

  it('says why a KDL binding cannot apply, and applies the rest', () => {
    const layout = layoutTree({
      groups: LEADER_GROUPS,
      overrides: [
        { code: 'KeyQ', id: 'app:settings', source: 'keys.kdl:3' },
        { code: 'KeyF', id: 'no:such', source: 'keys.kdl:4' },
        { code: 'KeyF', id: 'pane:split', in: 'files', source: 'keys.kdl:5' },
        { code: 'KeyF', id: 'app:settings', source: 'keys.kdl:6' },
      ],
    });
    expect(layout.problems).toEqual([
      'keys.kdl:3: not a key the menu uses',
      'keys.kdl:4: no command or group "no:such"',
      'keys.kdl:5: "pane:split" is not in the files group',
    ]);
    expect(layout.learned.root.KeyF).toBe('app:settings');
  });
});

describe('re-optimize does not churn', () => {
  it('moves nothing when use has not changed the cost of any layout', () => {
    const first = layoutTree({ groups: LEADER_GROUPS });
    const again = layoutTree({ groups: LEADER_GROUPS, prefer: first.learned });
    expect(diffLayouts(first.learned, again.learned)).toEqual([]);
  });

  it('after one more use of two rare commands, moves only what lowers the cost', () => {
    const first = layoutTree({ groups: LEADER_GROUPS });
    const usage = { 'leader:cheatsheet': 1, 'leader:reoptimize': 1 };
    const again = layoutTree({ groups: LEADER_GROUPS, usage, prefer: first.learned });
    const kept = layoutTree({ groups: LEADER_GROUPS, usage, learned: first.learned });
    if (diffLayouts(first.learned, again.learned).length > 0) expect(layoutCost(again, usage)).toBeLessThan(layoutCost(kept, usage));
  });
});
