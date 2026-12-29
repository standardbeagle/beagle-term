/**
 * Commands `bctl window …` sends to the running window over the control socket
 * (`window:command`). The names and the split are GUI state, not the daemon's, so they have to be
 * applied here. Pure over small deps so the routing is testable without the stores.
 */
import type { Desktop } from '$lib/types/desktop';

export type WindowCommand =
  | { cmd: 'rename'; process: string; name: string }
  | { cmd: 'report' }
  | { cmd: 'feedback'; text?: string }
  | { cmd: 'split'; process?: string; desktop?: string; off?: boolean };

export interface WindowCommandDeps {
  desktops: () => readonly Desktop[];
  activeDesktopId: () => string | null;
  renameProcess: (desktopId: string, processId: string, name: string) => void;
  splitWith: (desktopId: string, processId: string) => void;
  closeSplit: (desktopId: string) => void;
  openReport: () => void;
  /** Opens Send feedback with the CLI's text filled in (`bctl feedback <text>`). Optional for callers with no window. */
  openFeedback?: (text: string) => void;
}

/** A process is addressed by the daemon's id (what `term list` prints) or the desktop's own id. */
export function locateProcess(
  desktops: readonly Desktop[],
  id: string
): { desktopId: string; processId: string } | undefined {
  // An empty id must match nothing: `daemonProcessId === undefined` is true for every process that
  // has no daemon id, so a command naming no terminal would act on the first such one.
  if (!id) return undefined;
  for (const d of desktops) {
    const p = d.processes.find((x) => x.id === id || x.daemonProcessId === id);
    if (p) return { desktopId: d.id, processId: p.id };
  }
  return undefined;
}

/** Returns a reason when the command could not be applied, else undefined. */
export function applyWindowCommand(c: WindowCommand, deps: WindowCommandDeps): string | undefined {
  if (c.cmd === 'report') {
    deps.openReport();
    return undefined;
  }
  if (c.cmd === 'feedback') {
    if (!deps.openFeedback) return 'feedback needs a window';
    deps.openFeedback(typeof c.text === 'string' ? c.text.slice(0, 4000) : '');
    return undefined;
  }
  if (c.cmd === 'rename') {
    const name = (c.name ?? '').trim().slice(0, 80); // a tab title, not a document
    if (!name) return 'rename needs a non-empty name';
    const at = locateProcess(deps.desktops(), c.process);
    if (!at) return `no terminal ${c.process}`;
    if (deps.desktops().some((d) => d.processes.some((p) => p.id === at.processId && p.cliRole === 'cli'))) return 'the console cannot be renamed';
    deps.renameProcess(at.desktopId, at.processId, name);
    return undefined;
  }
  if (c.cmd === 'split') {
    // A terminal that was named and is not here is an error, never "then the active desktop".
    if (c.process != null && !locateProcess(deps.desktops(), c.process)) return `no terminal ${c.process}`;
    const desktopId = c.desktop ?? (c.process ? locateProcess(deps.desktops(), c.process)?.desktopId : undefined) ?? deps.activeDesktopId();
    if (!desktopId) return 'no desktop to split';
    if (c.off) {
      deps.closeSplit(desktopId);
      return undefined;
    }
    if (!c.process) return 'split needs a terminal to show beside the foreground one';
    const at = locateProcess(deps.desktops(), c.process);
    if (!at || at.desktopId !== desktopId) return `no terminal ${c.process} on that desktop`;
    deps.splitWith(desktopId, at.processId);
    return undefined;
  }
  return `unknown window command`;
}
