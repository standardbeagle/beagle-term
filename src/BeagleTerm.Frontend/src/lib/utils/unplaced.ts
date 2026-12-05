/**
 * The window's pure half of the dock's Unplaced section (stores/unplaced.svelte.ts): the terminals
 * it shows, which it tells each daemon, and how an unplaced terminal is named. Which terminals are
 * unplaced is the daemon's decision (`process.unplaced`).
 */
import type { Desktop } from '$lib/types/desktop';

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
  startedAt: string;
  lastOutputAt?: string | null;
  title?: string | null;
  /** A read-only terminal (process.createReadonly): its feeder streams into it; nobody types. */
  readonly?: boolean;
}

/**
 * Every daemon process id this window can see on a desktop: its tabs' terminals and the processes
 * in other hosts' last listings (a detached desktop's included). The daemon subtracts its own rows
 * too; this covers a terminal whose desktop another host owns, and a spawn whose row is not
 * written yet.
 */
export function collectPlaced(desktops: readonly Desktop[], listingRecords: readonly unknown[]): string[] {
  const ids = new Set<string>();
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

/** What an unplaced terminal is called in the dock: its pane title, else its command line. */
export function unplacedLabel(p: Pick<UnplacedProcess, 'title' | 'name' | 'command' | 'args'>): string {
  const title = p.title?.trim();
  if (title) return title;
  const line = [p.name || p.command, ...(p.args ?? [])].join(' ').trim();
  return line.length > 80 ? line.slice(0, 79) + '…' : line || 'terminal';
}

