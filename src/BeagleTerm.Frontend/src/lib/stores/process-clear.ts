/**
 * The one "clear what is already gone" action for a desktop process, shared by the dock card, the
 * left rail's process menu and the pane of the process itself — so the three never disagree about what can
 * be cleared or what clearing does.
 *
 * Never a stop. A process that exited, or a tile whose own terminal a daemon restart took, is
 * removed from the desktop (desktopStore.dismissProcess — it sends no kill and refuses anything
 * still running). A live process whose inline terminals a restart took keeps running; only those
 * losses are dismissed. A chat with nothing behind it any more leaves the desktop, and its
 * conversation stays on its host. Anything else has nothing to clear, and gets no control.
 */
import { agentProcesses } from '$lib/stores/agent-processes.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { interruptions } from '$lib/stores/interruptions.svelte';

export interface ClearAction {
  run: () => void;
  /** What it does, for a tooltip. */
  label: string;
  /** True when it removes the process itself (vs. dismissing losses inside a live one). */
  removesProcess: boolean;
}

export function clearActionFor(desktopId: string, processId: string): ClearAction | null {
  if (desktopStore.canDismissProcess(desktopId, processId)) {
    return {
      run: () => { desktopStore.dismissProcess(desktopId, processId); },
      label: 'Close — remove this ended process from the desktop',
      removesProcess: true
    };
  }
  if (agentProcesses.isChatDead(desktopId, processId)) {
    return {
      run: () => { agentProcesses.dismissChat(desktopId, processId); },
      label: 'Close — remove this disconnected chat from the desktop; its conversation is kept',
      removesProcess: true
    };
  }
  const lost = interruptions.restartCasualtiesFor(processId);
  if (lost.length === 0) return null;
  return {
    run: () => { for (const id of lost) interruptions.dismissSession(id); },
    label: lost.length === 1 ? 'Dismiss the lost terminal' : `Dismiss ${lost.length} lost terminals`,
    removesProcess: false
  };
}
