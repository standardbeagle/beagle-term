/**
 * Which key each command of the leader menu gets (docs/features/leader-key.md, "How keys are chosen").
 *
 * The cost of a key layout is Σ weight(command) × effort(key): the most used commands on the easiest
 * keys, strong fingers before pinkies, and one key before two (a nested command pays for its group's
 * key, its own and NESTING_PENALTY). Weights are a reasoned seed ranking plus the user's own counts.
 * Among layouts of equal cost — commands used about equally often (same weight band), or twin keys of
 * equal effort (f/j, d/k) — the mnemonic decides: `split` on s rather than l.
 *
 * Each level is an assignment problem solved exactly (Hungarian, O(n³) on n ≤ 26). Pure: no store,
 * no DOM, no clock. Stability is the caller's: a learned layout is passed back in as pins, and only
 * what it does not place (a command added since) is assigned. Re-optimizing is the same call with no
 * pins, and `diffLayouts` says what would move.
 */
import { NESTING_PENALTY, SELECTOR_KEYS, effortOf } from './keys';
import { ROOT_FIXED, type FixedKey, type LeaderGroupSpec, type LeaderLeafSpec } from './tree';

/** Seeds are uses per hundred commands; this many real uses outweigh a seed of 100. */
export const SEED_SCALE = 0.5;
/** At most this many single-key commands at the top level, beside the groups: the root stays scannable. */
export const MAX_ROOT_LEAVES = 8;
/** A command used less than this (seed + uses) is never promoted to a single key on its own. */
export const MIN_PROMOTE_WEIGHT = 10;

export const GROUP_PREFIX = '+';

// ---------------------------------------------------------------------------
// One level: the assignment problem
// ---------------------------------------------------------------------------

export interface AssignItem {
  id: string;
  weight: number;
  /** Characters that would make a good key, best first. */
  mnemonic: string;
}

/** Weights within one band count as equal, so the mnemonic decides between them. Half an octave. */
export function weightBand(weight: number): number {
  return Math.round(2 * Math.log2(1 + Math.max(0, weight)));
}

/** How far down an item's mnemonic a key's label is: 0 is its first choice, 9 none of them. */
function mnemonicRank(mnemonic: string, label: string): number {
  const i = mnemonic.toLowerCase().indexOf(label.toLowerCase());
  return i < 0 ? 9 : Math.min(i, 8);
}

/**
 * Hungarian algorithm (shortest augmenting path, potentials), rows ≤ columns. Returns for each row the
 * column it is assigned. `cost[r][c]` must be finite.
 */
export function hungarian(cost: number[][]): number[] {
  const n = cost.length;
  if (n === 0) return [];
  const m = cost[0].length;
  if (m < n) throw new Error('hungarian: more rows than columns');
  const INF = Number.POSITIVE_INFINITY;
  const u = new Array<number>(n + 1).fill(0);
  const v = new Array<number>(m + 1).fill(0);
  const p = new Array<number>(m + 1).fill(0);
  const way = new Array<number>(m + 1).fill(0);
  for (let i = 1; i <= n; i++) {
    p[0] = i;
    let j0 = 0;
    const minv = new Array<number>(m + 1).fill(INF);
    const used = new Array<boolean>(m + 1).fill(false);
    do {
      used[j0] = true;
      const i0 = p[j0];
      let delta = INF;
      let j1 = 0;
      for (let j = 1; j <= m; j++) {
        if (used[j]) continue;
        const cur = cost[i0 - 1][j - 1] - u[i0] - v[j];
        if (cur < minv[j]) { minv[j] = cur; way[j] = j0; }
        if (minv[j] < delta) { delta = minv[j]; j1 = j; }
      }
      for (let j = 0; j <= m; j++) {
        if (used[j]) { u[p[j]] += delta; v[j] -= delta; } else minv[j] -= delta;
      }
      j0 = j1;
    } while (p[j0] !== 0);
    do {
      const j1 = way[j0];
      p[j0] = p[j1];
      j0 = j1;
    } while (j0 !== 0);
  }
  const rowToCol = new Array<number>(n).fill(-1);
  for (let j = 1; j <= m; j++) if (p[j] !== 0) rowToCol[p[j] - 1] = j - 1;
  return rowToCol;
}

export interface AssignOptions {
  /** The keys this level may use (codes). Default: every selector key. */
  keys?: readonly string[];
  /** Items already placed: id → code. Kept as they are; their keys are not offered to the others. */
  pins?: ReadonlyMap<string, string>;
  /** The label a key shows on this layout, for the mnemonic. Default: the US character. */
  labelOf?: (code: string) => string;
  /** Keys held now (id → code): among layouts of equal cost the one that moves the least. */
  prefer?: ReadonlyMap<string, string>;
}

/**
 * The cheapest key for each item: minimises Σ band(weight) × effort(key), then mnemonic misses.
 * Items that do not fit (more items than free keys) are left out of the result, lightest first.
 */
export function assignLevel(items: readonly AssignItem[], opts: AssignOptions = {}): Map<string, string> {
  const pins = opts.pins ?? new Map<string, string>();
  const labelOf = opts.labelOf ?? ((code: string) => SELECTOR_KEYS.find((k) => k.code === code)?.us ?? code);
  const result = new Map<string, string>();
  const taken = new Set<string>();
  for (const item of items) {
    const code = pins.get(item.id);
    if (code && !taken.has(code)) { result.set(item.id, code); taken.add(code); }
  }
  const free = (opts.keys ?? SELECTOR_KEYS.map((k) => k.code)).filter((c) => !taken.has(c) && Number.isFinite(effortOf(c)));
  // Heaviest first, then by id, so the cut (and every tie the solver has to break) is deterministic.
  const open = items
    .filter((i) => !result.has(i.id))
    .sort((a, b) => b.weight - a.weight || (a.id < b.id ? -1 : a.id > b.id ? 1 : 0))
    .slice(0, free.length);
  if (open.length === 0) return result;
  // Primary: band × effort (in thousandths, so it is an integer); secondary: the mnemonic rank, worth
  // less than the smallest primary step; tertiary: the key's order, so equal costs break the same way
  // every time.
  const cost = open.map((item) => {
    const band = Math.max(1, weightBand(item.weight));
    return free.map((code, k) => {
      const primary = Math.round(band * effortOf(code) * 1000);
      const moved = opts.prefer && opts.prefer.get(item.id) !== code ? 500 : 0;
      return primary * 1000 + moved + mnemonicRank(item.mnemonic, labelOf(code)) * 10 + k / free.length;
    });
  });
  const cols = hungarian(cost);
  open.forEach((item, r) => result.set(item.id, free[cols[r]]));
  return result;
}

// ---------------------------------------------------------------------------
// The whole tree
// ---------------------------------------------------------------------------

/** What the user taught the layout: per level, code → id (`+pane` for a group at the root). */
export interface LearnedKeys {
  v: 1;
  root: Record<string, string>;
  groups: Record<string, Record<string, string>>;
}

/** A binding from the user's KDL config, its key already a code. `in`: the group it binds inside. */
export interface KeyOverride {
  code: string;
  /** A leaf id (`pane:split`) or, at the root, a group id (`pane`). */
  id: string;
  in?: string;
  /** Where it came from, for its error (`keys.kdl:4`). */
  source?: string;
}

export type LeaderEntry =
  | { code: string; kind: 'group'; group: LeaderLevel; overridden: boolean }
  | { code: string; kind: 'leaf'; leaf: LeaderLeafSpec; overridden: boolean };

export interface LeaderLevel {
  id: string;
  label: string;
  /** Easiest key first: the order the menu prints. */
  entries: LeaderEntry[];
  fixed: readonly FixedKey[];
  /** Commands of this group that did not fit on a key (the palette still has them). */
  overflow: LeaderLeafSpec[];
}

export interface LeaderLayout {
  root: LeaderLevel;
  learned: LearnedKeys;
  /** A KDL binding that could not be applied, said in words. */
  problems: string[];
}

export interface LayoutInput {
  groups: readonly LeaderGroupSpec[];
  /** Real uses per id (usage.svelte.ts). */
  usage?: Readonly<Record<string, number>>;
  /** The layout as learned; null computes a fresh one (first run, or Re-optimize). */
  learned?: LearnedKeys | null;
  overrides?: readonly KeyOverride[];
  labelOf?: (code: string) => string;
  /** The keys held now, for a re-optimize: nothing moves without lowering the cost. */
  prefer?: LearnedKeys | null;
}

export function weightOf(leaf: LeaderLeafSpec, usage: Readonly<Record<string, number>>): number {
  return leaf.seed * SEED_SCALE + (usage[leaf.id] ?? 0);
}

function byEffort(a: { code: string }, b: { code: string }): number {
  return effortOf(a.code) - effortOf(b.code) || (a.code < b.code ? -1 : 1);
}

/** The menu tree: every group on a key at the root, the most used commands promoted beside them. */
export function layoutTree(input: LayoutInput): LeaderLayout {
  const usage = input.usage ?? {};
  const learned = input.learned ?? null;
  const problems: string[] = [];
  const leaves = new Map<string, { leaf: LeaderLeafSpec; group: string }>();
  for (const g of input.groups) for (const leaf of g.items) leaves.set(leaf.id, { leaf, group: g.id });
  const groupIds = new Set(input.groups.map((g) => g.id));
  const validCode = (code: string) => Number.isFinite(effortOf(code));

  // The user's KDL bindings, sorted into levels; an impossible one is said and skipped.
  const rootOverrides = new Map<string, string>();   // id → code
  const groupOverrides = new Map<string, Map<string, string>>();
  for (const o of input.overrides ?? []) {
    const where = o.source ? `${o.source}: ` : '';
    if (!validCode(o.code)) { problems.push(`${where}not a key the menu uses`); continue; }
    if (o.in) {
      const target = leaves.get(o.id);
      if (!groupIds.has(o.in)) { problems.push(`${where}no group "${o.in}"`); continue; }
      if (!target || target.group !== o.in) { problems.push(`${where}"${o.id}" is not in the ${o.in} group`); continue; }
      const level = groupOverrides.get(o.in) ?? new Map<string, string>();
      if ([...level.values()].includes(o.code)) { problems.push(`${where}that key is bound twice in ${o.in}`); continue; }
      level.set(o.id, o.code);
      groupOverrides.set(o.in, level);
    } else {
      const known = groupIds.has(o.id) || leaves.has(o.id);
      if (!known) { problems.push(`${where}no command or group "${o.id}"`); continue; }
      if ([...rootOverrides.values()].includes(o.code)) { problems.push(`${where}that key is bound twice at the top level`); continue; }
      rootOverrides.set(groupIds.has(o.id) ? GROUP_PREFIX + o.id : o.id, o.code);
    }
  }

  // --- The root: groups, and the promoted commands ---
  let promoted: string[];
  if (learned) {
    promoted = Object.values(learned.root).filter((id) => !id.startsWith(GROUP_PREFIX) && leaves.has(id));
  } else {
    promoted = [...leaves.values()]
      .filter(({ leaf }) => !leaf.confirm && weightOf(leaf, usage) >= MIN_PROMOTE_WEIGHT)
      .sort((a, b) => weightOf(b.leaf, usage) - weightOf(a.leaf, usage) || (a.leaf.id < b.leaf.id ? -1 : 1))
      .slice(0, MAX_ROOT_LEAVES)
      .map(({ leaf }) => leaf.id);
  }
  for (const id of rootOverrides.keys()) if (!id.startsWith(GROUP_PREFIX) && !promoted.includes(id)) promoted.push(id);
  const promotedSet = new Set(promoted);

  const rootItems: AssignItem[] = [
    ...input.groups.map((g) => ({
      id: GROUP_PREFIX + g.id,
      // Reaching a command through its group costs the group's key: the group weighs what goes through it.
      weight: g.items.filter((i) => !promotedSet.has(i.id)).reduce((s, i) => s + weightOf(i, usage), 0),
      mnemonic: g.mnemonic + g.label,
    })),
    ...promoted.map((id) => {
      const leaf = leaves.get(id)!.leaf;
      return { id, weight: weightOf(leaf, usage), mnemonic: leaf.mnemonic };
    }),
  ];
  const rootPins = pinsFor(rootItems, learned?.root, rootOverrides);
  const held = (level?: Readonly<Record<string, string>>) =>
    level ? new Map(Object.entries(level).map(([code, id]) => [id, code])) : undefined;
  const rootKeys = assignLevel(rootItems, { pins: rootPins, labelOf: input.labelOf, prefer: held(input.prefer?.root) });

  // --- Each group ---
  const learnedOut: LearnedKeys = { v: 1, root: {}, groups: {} };
  const rootEntries: LeaderEntry[] = [];
  for (const g of input.groups) {
    const items = g.items.map((leaf) => ({ id: leaf.id, weight: weightOf(leaf, usage), mnemonic: leaf.mnemonic }));
    const overrides = groupOverrides.get(g.id) ?? new Map<string, string>();
    const keys = assignLevel(items, { pins: pinsFor(items, learned?.groups[g.id], overrides), labelOf: input.labelOf, prefer: held(input.prefer?.groups[g.id]) });
    const entries: LeaderEntry[] = [];
    const level: Record<string, string> = {};
    for (const leaf of g.items) {
      const code = keys.get(leaf.id);
      if (!code) continue;
      entries.push({ code, kind: 'leaf', leaf, overridden: overrides.get(leaf.id) === code });
      level[code] = leaf.id;
    }
    entries.sort(byEffort);
    learnedOut.groups[g.id] = level;
    const groupLevel: LeaderLevel = {
      id: g.id, label: g.label, entries, fixed: [...(g.fixed ?? []), ...ROOT_FIXED.filter((f) => f.key === '?')],
      overflow: g.items.filter((leaf) => !keys.has(leaf.id)),
    };
    const code = rootKeys.get(GROUP_PREFIX + g.id);
    if (code) {
      rootEntries.push({ code, kind: 'group', group: groupLevel, overridden: rootOverrides.get(GROUP_PREFIX + g.id) === code });
      learnedOut.root[code] = GROUP_PREFIX + g.id;
    } else {
      problems.push(`the ${g.label} group has no key left at the top level`);
    }
  }
  for (const id of promoted) {
    const code = rootKeys.get(id);
    if (!code) continue;
    rootEntries.push({ code, kind: 'leaf', leaf: leaves.get(id)!.leaf, overridden: rootOverrides.get(id) === code });
    learnedOut.root[code] = id;
  }
  rootEntries.sort(byEffort);

  return {
    root: { id: 'root', label: 'leader', entries: rootEntries, fixed: ROOT_FIXED, overflow: [] },
    learned: learnedOut,
    problems,
  };
}

/** Overrides first (they always win), then what was learned, minus anything an override displaced. */
function pinsFor(
  items: readonly AssignItem[],
  learnedLevel: Readonly<Record<string, string>> | undefined,
  overrides: ReadonlyMap<string, string>,
): Map<string, string> {
  const ids = new Set(items.map((i) => i.id));
  const pins = new Map<string, string>();
  const used = new Set<string>();
  for (const [id, code] of overrides) {
    if (!ids.has(id)) continue;
    pins.set(id, code);
    used.add(code);
  }
  for (const [code, id] of Object.entries(learnedLevel ?? {})) {
    if (!ids.has(id) || pins.has(id) || used.has(code) || !Number.isFinite(effortOf(code))) continue;
    pins.set(id, code);
    used.add(code);
  }
  return pins;
}

// ---------------------------------------------------------------------------
// Re-optimize: what would move
// ---------------------------------------------------------------------------

export interface KeyMove {
  id: string;
  /** Key path before, as codes (`['KeyP', 'KeyS']`), or null when it had none. */
  from: string[] | null;
  to: string[] | null;
}

/** Every id → its key path, groups' own ids included (`+pane`). */
export function pathsOf(learned: LearnedKeys): Map<string, string[]> {
  const out = new Map<string, string[]>();
  const groupKey = new Map<string, string>();
  for (const [code, id] of Object.entries(learned.root)) {
    out.set(id, [code]);
    if (id.startsWith(GROUP_PREFIX)) groupKey.set(id.slice(GROUP_PREFIX.length), code);
  }
  for (const [gid, level] of Object.entries(learned.groups)) {
    const g = groupKey.get(gid);
    if (!g) continue;
    for (const [code, id] of Object.entries(level)) {
      // A promoted command keeps its single key as its path; its place in the group is the second way.
      if (!out.has(id)) out.set(id, [g, code]);
    }
  }
  return out;
}

/** What would change from `current` to `proposed`, ids that keep their keys left out. Stable order. */
export function diffLayouts(current: LearnedKeys, proposed: LearnedKeys): KeyMove[] {
  const a = pathsOf(current);
  const b = pathsOf(proposed);
  const ids = [...new Set([...a.keys(), ...b.keys()])].sort();
  const moves: KeyMove[] = [];
  for (const id of ids) {
    const from = a.get(id) ?? null;
    const to = b.get(id) ?? null;
    if (from && to && from.join(' ') === to.join(' ')) continue;
    moves.push({ id, from, to });
  }
  return moves;
}

/** Σ weight × path effort over every command: lower is better. For tests and the re-optimize summary. */
export function layoutCost(layout: LeaderLayout, usage: Readonly<Record<string, number>>): number {
  let total = 0;
  const seen = new Set<string>();
  // Root leaves first: a command on the root and in its group is reached by its single key.
  for (const e of layout.root.entries) {
    if (e.kind !== 'leaf') continue;
    total += weightOf(e.leaf, usage) * effortOf(e.code);
    seen.add(e.leaf.id);
  }
  for (const g of layout.root.entries) {
    if (g.kind !== 'group') continue;
    for (const e of g.group.entries) {
      if (e.kind !== 'leaf' || seen.has(e.leaf.id)) continue;
      total += weightOf(e.leaf, usage) * (effortOf(g.code) + effortOf(e.code) + NESTING_PENALTY);
      seen.add(e.leaf.id);
    }
  }
  return total;
}
