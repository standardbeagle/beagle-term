/**
 * Ctrl+Shift+D, and the prefix then D: send what is in use to the dock.
 *
 * What is in use is the terminal with the keyboard, else the one in front. A terminal started at a prompt is
 * a block in its shell's transcript, not a process of the desktop, so the chord used to dock the shell around
 * it; its block's own Dock act (inline-pty-dock.ts) is the one that docks it. The chords only ever dock: with
 * nothing to dock they say so, and what is already docked stays where it is.
 */
import type { Desktop } from '$lib/types/desktop';
import type { DockOutcome } from './inline-pty-dock';

export interface DockChordTarget {
  /** The dock card with the keyboard, if one has it. */
  cardProcessId: string | null;
  /** The terminal block with the keyboard, else the live one in front, if there is one. */
  executionId: string | null;
}

export interface DockChordDeps {
  activeDesktop(): Desktop | undefined;
  isDocked(desktopId: string, processId: string): boolean;
  ownerOfExecution(executionId: string): string | undefined;
  dockTerminal(executionId: string): DockOutcome;
  dockProcess(desktopId: string, processId: string): void;
}

/** Docked (the keyboard goes to the desktop's new front), or why nothing was, in words for a toast. */
export type DockChordOutcome = { docked: true; desktopId: string } | { docked: false; title: string; detail: string };

const ALREADY: DockChordOutcome = {
  docked: false, title: 'Already docked', detail: 'It is on the dock. Enter on its card, or a click, brings it back.'
};

export function sendToDock(deps: DockChordDeps, at: DockChordTarget): DockChordOutcome {
  if (at.cardProcessId) return ALREADY;
  const desktop = deps.activeDesktop();
  if (!desktop) return { docked: false, title: 'Nothing to dock', detail: 'No desktop is open.' };

  const owner = at.executionId ? deps.ownerOfExecution(at.executionId) : undefined;
  if (at.executionId && owner && desktop.processes.some((p) => p.id === owner)) {
    // A tile's terminal IS its process, which may be docked while it is in front.
    const tile = desktop.processes.find((p) => p.id === owner && p.type === 'pty');
    if (tile && deps.isDocked(desktop.id, tile.id)) return ALREADY;
    if (tile) { deps.dockProcess(desktop.id, tile.id); return { docked: true, desktopId: desktop.id }; }
    const outcome = deps.dockTerminal(at.executionId);
    return outcome.ok ? { docked: true, desktopId: desktop.id }
      : { docked: false, title: 'Not docked', detail: outcome.reason };
  }

  const front = desktop.foregroundProcessId;
  if (!front) return { docked: false, title: 'Nothing to dock', detail: 'Nothing is in front on this desktop.' };
  if (deps.isDocked(desktop.id, front)) return ALREADY;
  deps.dockProcess(desktop.id, front);
  return { docked: true, desktopId: desktop.id };
}
