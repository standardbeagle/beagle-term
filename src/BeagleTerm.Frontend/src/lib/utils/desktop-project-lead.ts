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
      kind: 'project'
    };
  }
  const said = new Set(alreadySaid.map(norm).filter(Boolean));
  for (const t of ordered) {
    const folder = t.place?.folder;
    if (folder && !said.has(norm(folder))) return { text: folder, title: folder, kind: 'folder' };
  }
  return null;
}
