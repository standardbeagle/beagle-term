/**
 * The CLI's live items (docs/features/cli.md): once a strip between the entry and the list, now the console
 * header's needs-you buttons (ConsoleHeader.svelte) and the live list. Everything alive the CLI started, where it is and whether it
 * needs you, in five fixed zones — the needs-you cluster, live chips grouped by machine, `⊘ N` disconnected, `+N
 * more`, then the `All │ Live` filter and the count. Pure layout; the states come from the activity vocabulary.
 */
import type { ActivityState } from './activity-state';

export interface StripItem {
  key: string;
  name: string;
  /** Its project, when known: said beside the name, and part of what makes two items the same or not. */
  project?: string | null;
  state: ActivityState;
  /** The machine's sticky number (group order) and label. */
  machineNumber: number;
  machineLabel: string;
  /** Where it is when it moved: `pane`, `dock`, `Desktop 4`. */
  place?: string;
  startedAt: number;
}

export interface StripLayout {
  needsYou: StripItem[];
  /** Needs-you items not shown when the cluster alone does not fit: `+N need you`. */
  needsYouMore: number;
  groups: { machineNumber: number; machineLabel: string; items: StripItem[] }[];
  disconnected: number;
  overflow: number;
  live: number;
  needsYouCount: number;
  /** Two or more machines: group labels (or a machine on each chip) are shown. */
  multiMachine: boolean;
}

const RANK: Partial<Record<ActivityState, number>> = { working: 0, stalled: 1, ready: 2 };

/**
 * Lays the strip out for `slots` chips of room. A needs-you chip never overflows into `+N`; when the cluster alone
 * is too wide, `+N need you` takes the place of its last chip. `+N more` counts only working, quiet and idle items.
 */
export function layoutStrip(items: StripItem[], slots: number): StripLayout {
  const needs = items.filter((i) => i.state === 'needs-input');
  const disconnected = items.filter((i) => i.state === 'disconnected').length;
  const live = items.filter((i) => i.state !== 'disconnected');
  const rest = items
    .filter((i) => i.state === 'working' || i.state === 'stalled' || i.state === 'ready')
    .sort((a, b) => a.machineNumber - b.machineNumber || (RANK[a.state]! - RANK[b.state]!) || a.startedAt - b.startedAt);
  const multiMachine = new Set(items.map((i) => i.machineNumber)).size > 1;

  let room = Math.max(1, slots);
  let needsShown = needs;
  let needsYouMore = 0;
  if (needs.length > room) {
    needsShown = needs.slice(0, Math.max(1, room - 1));
    needsYouMore = needs.length - needsShown.length;
    room = 0;
  } else {
    room -= needs.length;
  }
  const shown = rest.slice(0, Math.max(0, room));
  const groups: StripLayout['groups'] = [];
  for (const item of shown) {
    const last = groups.at(-1);
    if (last && last.machineNumber === item.machineNumber) last.items.push(item);
    else groups.push({ machineNumber: item.machineNumber, machineLabel: item.machineLabel, items: [item] });
  }
  return {
    needsYou: needsShown,
    needsYouMore,
    groups,
    disconnected,
    overflow: rest.length - shown.length,
    live: live.length,
    needsYouCount: needs.length,
    multiMachine
  };
}

/** What the console header's row has room for at `width` px: how many needs-you buttons, and whether its count and its
 *  filter say the short form. At 400 px the long forms alone pushed the filter and the ⋯ out of the pane. Under 340 px (a
 *  phone with the dock open leaves 212) `tiny` also leaves out the machine names and draws the rest closer. */
export function headerRoom(width: number): { needsYou: number; short: boolean; tiny: boolean } {
  return { needsYou: width >= 900 ? 3 : width >= 640 ? 2 : 1, short: width < 760, tiny: width < 340 };
}

/** `5 live · 1 needs you`: the one count vocabulary (live counts every alive item; disconnected apart). */
export function countText(layout: Pick<StripLayout, 'live' | 'needsYouCount'>): string {
  return layout.needsYouCount > 0 ? `${layout.live} live · ${layout.needsYouCount} needs you` : `${layout.live} live`;
}

/** Two items with one name get a per-console ordinal, so every surface names them the same: `claude #2`. */
export function distinctNames<T extends { key: string; name: string; project?: string | null }>(items: T[]): Map<string, string> {
  const seen = new Map<string, number>();
  const out = new Map<string, string>();
  for (const item of items) {
    // One name on two projects is told apart by the project, which every surface shows beside it.
    const same = `${item.name}\u001f${item.project ?? ''}`;
    const n = (seen.get(same) ?? 0) + 1;
    seen.set(same, n);
    out.set(item.key, n === 1 ? item.name : `${item.name} #${n}`);
  }
  return out;
}

/** Running time, once past a minute: `6m`, `1h 4m`. */
export function runningFor(startedAt: number, now: number): string {
  const mins = Math.floor((now - startedAt) / 60_000);
  if (mins < 1) return '';
  return mins < 60 ? `${mins}m` : `${Math.floor(mins / 60)}h ${mins % 60}m`;
}
