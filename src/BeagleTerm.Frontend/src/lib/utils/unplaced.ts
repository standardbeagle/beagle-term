/**
 * The window's pure half of the dock's Unplaced section (stores/unplaced.svelte.ts): the terminals
 * it shows, which it tells each daemon, and how an unplaced terminal is named. Which terminals are
 * unplaced is the daemon's decision (`process.unplaced`).
 */
import type { Desktop } from '$lib/types/desktop';
import { cleanTitle, programOf } from './dock-identity';

/** One terminal a host's daemon reports as shown nowhere. */
export interface UnplacedProcess {
  processId: string;
  sessionManagerId: string;
  command: string;
  args?: string[];
  name: string;
  /** False for a pipes process (/claude): there is no screen to show as a terminal. */
  usePty: boolean;
  /** The daemon's activity verdict: needs-input, working, idle or unknown. */
  state: string;
  evidence?: string | null;
  /** Why it is in that state, as the daemon says it (`activity-why.ts` reads it); absent from an older daemon. */
  why?: unknown;
  /** What the user put away of its asks, as the daemon says it (`ask-attention.ts`); absent when nothing to say. */
  attention?: unknown;
  startedAt: string;
  lastOutputAt?: string | null;
  title?: string | null;
  /** A read-only terminal (process.createReadonly): its feeder streams into it; nobody types. */
  readonly?: boolean;
  /** A service's terminal: listed with the services, not as background work. Absent from an older daemon. */
  service?: boolean;
  /** The agent CLI the daemon found running in it (its process tree: an alias or a wrapper counts); null for none. */
  agent?: string | null;
  /** The window title its program set (OSC 0/2): Claude Code's session title. */
  programTitle?: string | null;
  /** The project it was started in, as its daemon names it. */
  project?: { key?: string; name?: string } | null;
  /** What kind of work it is, whether it is best watched as a miniature, and what a choice of view is kept under
   *  (the daemon's `WorkKindRule`); absent from an older daemon. */
  kind?: string | null;
  view?: string | null;
  commandKey?: string | null;
  /** Where `name` came from when the daemon resolved it (`TerminalNaming`); absent from an older daemon (a spawn name). */
  nameSource?: string | null;
}

/**
 * Every daemon process id this window can see on a desktop: its tabs' terminals and the processes
 * in other hosts' last listings (a detached desktop's included), and the terminals its blocks show
 * (an inline terminal is not a desktop process; one just put back from a tile has no row yet). The daemon subtracts its own rows
 * too; this covers a terminal whose desktop another host owns, and a spawn whose row is not
 * written yet.
 */
export function collectPlaced(
  desktops: readonly Desktop[],
  listingRecords: readonly unknown[],
  inlineTerminals: readonly string[] = []
): string[] {
  const ids = new Set<string>(inlineTerminals);
  for (const d of desktops) for (const p of d.processes) if (p.daemonProcessId) ids.add(p.daemonProcessId);
  for (const record of listingRecords) {
    const processes = (record as { processes?: unknown })?.processes;
    if (!Array.isArray(processes)) continue;
    for (const p of processes) {
      const id = (p as { daemonProcessId?: unknown })?.daemonProcessId;
      if (typeof id === 'string' && id) ids.add(id);
    }
  }
  return [...ids];
}

/**
 * What an unplaced terminal is called in the dock: its pane title (a name someone chose); else, for an agent, what the
 * Desktops rail and the dock card lead with (dock-identity.ts) — the project it was started in, else the session title
 * its program set; else its command line. A bare command line ("claude --dangerously-skip-permissions -c") is the last
 * resort, never ahead of a richer label the daemon knows.
 */
export function unplacedLabel(
  p: Pick<UnplacedProcess, 'title' | 'name' | 'command' | 'args' | 'agent' | 'programTitle' | 'project' | 'nameSource'>
): string {
  // The daemon's name (docs/design/terminal-names.md): what every surface calls it. The rest is for an older daemon.
  if (p.nameSource && p.name?.trim()) return p.name.trim();
  const title = p.title?.trim();
  if (title) return title;
  const agent = p.agent?.trim().toLowerCase();
  if (agent) {
    const project = p.project?.name?.trim();
    if (project) return project;
    const said = cleanTitle(p.programTitle ?? undefined, programOf(p.command) || agent);
    if (said && said.toLowerCase() !== agent) return said.length > 80 ? said.slice(0, 79) + '…' : said;
  }
  // A name that is already a command line (the daemon names a spawn by its whole line) is not given its args twice.
  const base = (p.name || p.command).trim();
  const line = (base.includes(' ') ? base : [base, ...(p.args ?? [])].join(' ')).trim();
  return line.length > 80 ? line.slice(0, 79) + '…' : line || 'terminal';
}

