/**
 * What the project picker lists, in which order, and what typing finds (`ProjectPicker.svelte` draws it). Pure, with
 * nothing of a store in it: the desktop and the phone both hand it their own hosts and projects.
 *
 * Which projects are worth offering is the host's daemon's decision (`offered` on `project.list`, ProjectOffer.cs). One
 * it does not offer is still found by typing part of its name, after everything offered.
 */
import { ANY_HOST } from './backlog';
import { compareNames } from './formats.svelte';

export interface PickerHost {
  key: string;
  label: string;
  /** False when it can't be reached now: it stays chosen, and says so. */
  reachable: boolean;
}

export interface PickerProject {
  hostKey: string;
  /** The daemon's key for it on that host. */
  project: string;
  name: string;
  /** Its folder on the host, or null. */
  path: string | null;
  pinned: boolean;
  /** Epoch ms the user last chose it, 0 when never. */
  usedAt: number;
  /** Epoch ms something last ran in it, 0 when unknown. */
  lastActive: number;
  /** The daemon's flag. */
  offered: boolean;
}

/** `project` is empty while none is chosen on the host. */
export interface PickerChoice {
  hostKey: string;
  project: string;
}

export interface PickerRow {
  item: PickerProject;
  /** Set when it is on another host than the chosen one: that host's label. */
  elsewhere: string | null;
  showPath: boolean;
}

/** Rows drawn at once; the picker says how many more there are. */
export const MAX_PICKER_ROWS = 100;

/** Last used first, then pinned, then the most recently active, then by name. */
export function comparePicker(a: PickerProject, b: PickerProject): number {
  return b.usedAt - a.usedAt
    || Number(b.pinned) - Number(a.pinned)
    || b.lastActive - a.lastActive
    || compareNames(a.name, b.name)
    || (a.project < b.project ? -1 : a.project > b.project ? 1 : 0);
}

/** Lower is better, null is no match: the name's start, a word's start in it, anywhere in it, then the path. */
export function matchRank(p: Pick<PickerProject, 'name' | 'path'>, query: string): number | null {
  const q = query.trim().toLowerCase();
  if (!q) return 0;
  const name = p.name.toLowerCase();
  const at = name.indexOf(q);
  if (at === 0) return 0;
  if (at > 0) return /[^\p{L}\p{N}]/u.test(name[at - 1]) ? 1 : 2;
  return (p.path ?? '').toLowerCase().includes(q) ? 3 : null;
}

/**
 * The rows for a host and what is typed. Nothing typed: the host's offered projects. Typed: its offered matches, best
 * match first; then matches on the other hosts, which say where they are; then what the daemons do not offer.
 */
export function pickerRows(
  projects: readonly PickerProject[],
  hosts: readonly PickerHost[],
  hostKey: string,
  query: string
): PickerRow[] {
  const typed = query.trim() !== '';
  const labels = new Map(hosts.map((h) => [h.key, h.label]));
  const found: Array<{ item: PickerProject; rank: number }> = [];
  for (const item of projects) {
    if (!labels.has(item.hostKey)) continue;
    if (!typed && (!item.offered || item.hostKey !== hostKey)) continue;
    const rank = matchRank(item, query);
    if (rank !== null) found.push({ item, rank });
  }
  const group = (p: PickerProject) => (p.offered ? 0 : 2) + (p.hostKey === hostKey ? 0 : 1);
  found.sort((a, b) => group(a.item) - group(b.item) || a.rank - b.rank || comparePicker(a.item, b.item));

  const names = new Map<string, number>();
  const nameOn = (p: PickerProject) => `${p.hostKey}\n${p.name.toLowerCase()}`;
  for (const { item } of found) names.set(nameOn(item), (names.get(nameOn(item)) ?? 0) + 1);
  return found.map(({ item, rank }) => ({
    item,
    elsewhere: item.hostKey === hostKey ? null : (labels.get(item.hostKey) ?? null),
    // Two of one name, one found by its path, or one the daemon would not offer: the folder says which it is.
    showPath: item.path !== null && ((names.get(nameOn(item)) ?? 0) > 1 || rank === 3 || !item.offered)
  }));
}

/**
 * The projects of all hosts as one list, for a choice without a host: one that several hosts have is there once, under `ANY_HOST`. Its
 * folder is said only where a single host has it.
 */
export function onAnyHost(projects: readonly PickerProject[]): PickerProject[] {
  const byKey = new Map<string, PickerProject>();
  for (const p of projects) {
    const one = byKey.get(p.project);
    byKey.set(p.project, !one ? { ...p, hostKey: ANY_HOST } : {
      ...one, path: null, pinned: one.pinned || p.pinned, offered: one.offered || p.offered,
      usedAt: Math.max(one.usedAt, p.usedAt), lastActive: Math.max(one.lastActive, p.lastActive)
    });
  }
  return [...byKey.values()];
}

/** The chosen host after a change of host: the same project when that host has it, else none, for the user to choose. */
export function choiceOnHost(projects: readonly PickerProject[], hostKey: string, project: string): PickerChoice {
  return { hostKey, project: projects.some((p) => p.hostKey === hostKey && p.project === project) ? project : '' };
}
