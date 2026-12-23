/**
 * The project a desktop row leads its summary with (the user's rule: "the summary text should never bury the project
 * name in sessions"). Pure: the caller hands the places of the desktop's terminals, as the daemon reads them
 * (`processActivity.placeOf`, the same per-terminal `place` the Projects tree and the rail's own rows use), foreground
 * first.
 *
 * - The foreground terminal's project leads; a desktop whose terminals work in several projects says how many more:
 *   `agnt +2`.
 * - With no project anywhere, the foreground's folder (else the first folder known), never a host name: a folder label
 *   that only repeats what the row already says (its host, its own name) is dropped, so the host tag after the counts
 *   is the one place the host is said.
 * - Nothing known: no lead at all. The counts and the host follow it either way.
 */
import type { TerminalPlace } from '$lib/stores/terminal-places.svelte';

export interface ProjectLead {
  /** What the row shows: `agnt`, `agnt +2`, or a folder label. */
  text: string;
  /** Every project named in full, for the tooltip. */
  title: string;
  kind: 'project' | 'folder';
  /** The leading project (or folder) alone, and how many more projects there are. */
  name: string;
  more: number;
}

export interface LeadTerminal {
  place: TerminalPlace | undefined;
  foreground?: boolean;
}

/** The project a place is in for the row: the one the Projects tree files it under, so the two never disagree. */
function projectOf(place: TerminalPlace | undefined): { key: string; name: string } | null {
  if (!place) return null;
  const filed = place.filed !== undefined ? place.filed : place.project;
  return filed?.name ? { key: filed.key, name: filed.name } : null;
}

const norm = (s: string | null | undefined): string => (s ?? '').trim().toLowerCase();

const words = (s: string): string[] => s.toLowerCase().split(/[^\p{L}\p{N}]+/u).filter(Boolean);

/** The desktop's name already begins with the project, word for word (`Beagle Term releases` over `beagle-term`): said once is enough. */
export function nameLeadsWithProject(name: string, project: string): boolean {
  const said = words(name);
  const wanted = words(project);
  return wanted.length > 0 && wanted.every((w, i) => said[i] === w);
}

/**
 * Such a name in two: the words that say the project, as the desktop writes them, and what it adds (`Beagle Term` and
 * `releases`). The mark between them stays with the project (`mapkit-` and `labels`), so names that differ in it still do.
 * Nothing added is `''`.
 */
export function splitAfterProject(name: string, project: string): [string, string] {
  let end = 0;
  for (const _ of words(project)) end += /^[^\p{L}\p{N}]*[\p{L}\p{N}]+/u.exec(name.slice(end))?.[0].length ?? 0;
  end += /^(?:\s*[-:;,./\\_|·–—]+\s+|\s+|[-:;,./\\_|·–—])/.exec(name.slice(end))?.[0].length ?? 0;
  const own = name.slice(end).trim();
  return /[\p{L}\p{N}]/u.test(own) ? [name.slice(0, end).trimEnd(), own] : [name, ''];
}

export function desktopProjectLead(terminals: readonly LeadTerminal[], alreadySaid: readonly (string | null | undefined)[] = []): ProjectLead | null {
  const ordered = [...terminals.filter((t) => t.foreground), ...terminals.filter((t) => !t.foreground)];
  const projects = new Map<string, string>();
  for (const t of ordered) {
    const p = projectOf(t.place);
    if (p && !projects.has(p.key)) projects.set(p.key, p.name);
  }
  if (projects.size > 0) {
    const names = [...projects.values()];
    return {
      text: names.length > 1 ? `${names[0]} +${names.length - 1}` : names[0],
      title: names.join(', '),
      kind: 'project',
      name: names[0],
      more: names.length - 1
    };
  }
  const said = new Set(alreadySaid.map(norm).filter(Boolean));
  for (const t of ordered) {
    const folder = t.place?.folder;
    if (folder && !said.has(norm(folder))) return { text: folder, title: folder, kind: 'folder', name: folder, more: 0 };
  }
  return null;
}
