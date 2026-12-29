/**
 * The one Close of a desktop process, for every place that offers it: the left rail's menu and
 * middle-click, a tile's × and its ⋯ menu, and a docked card's ×. Each used to wire its own
 * `desktopStore.killProcess`, and they disagreed — the dock card asked first, the rail did not.
 *
 * What it is called and which act it performs is `closeItem` (process-menu.ts), from the same
 * facts the rail's menu reads (`processMenuFacts`). A process already gone is cleared
 * (process-clear.ts — never a kill). A process that still holds running work
 * (`desktopStore.processHoldsRunningWork`: an agent, a live terminal, a shell with a command or
 * terminal still going) is NOT ended by Close: its view closes and the work keeps running on the dock,
 * with nothing asked (panel-close.ts — closing a view detaches, ownership is not lifetime). A browser
 * page, a connect still in flight and an idle shell close without asking — closing them stops
 * nothing that is running. Ending running work is `endProcess`, the named act of the rail menu's
 * "Close (ends the agent)" and the dock card's Shut down, which asks once and names what ends.
 */
import { desktopStore } from '$lib/stores/desktop.svelte';
import { dockStore } from '$lib/stores/dock.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { clearActionFor } from '$lib/stores/process-clear';
import { processTitle } from '$lib/stores/process-title';
import { closeItem, type ProcessMenuFacts } from '$lib/utils/process-menu';

/** Asks the user a yes/no question; the browser's `confirm` unless a test supplies one. */
export type Confirm = (question: string) => boolean;

const browserConfirm: Confirm = (q) => (typeof globalThis.confirm === 'function' ? globalThis.confirm(q) : true);

/** The facts the process menu and Close read, gathered from the stores. Null when it is not there. */
export function processMenuFacts(desktopId: string, processId: string): ProcessMenuFacts | null {
  const proc = desktopStore.desktops.find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId);
  if (!proc) return null;
  const smState = sessionManagerStore.getStateForProcess(proc);
  const clear = clearActionFor(desktopId, processId);
  return {
    type: proc.type,
    ...(proc.cliRole === 'cli' ? { console: true } : {}),
    docked: dockStore.isDocked(desktopId, processId),
    remote: sessionManagerStore.isRemoteProcess(proc),
    disconnected: smState === 'disconnected' || smState === 'failed',
    connecting: proc.connectionStatus === 'Connecting...',
    ...(clear ? { clear: { label: clear.label, removesProcess: clear.removesProcess } } : {})
  };
}

/** The question Close asks before it ends running work. */
export function closeQuestion(title: string, type: string): string {
  return type === 'agent'
    ? `Close "${title}"? This ends the agent.`
    : `Close "${title}"? This ends what it is running.`;
}

/**
 * Ends a process that is still there — the stop half of Close. Asks first when it holds running
 * work; returns false when the user said no (nothing is ended).
 */
export function endProcess(desktopId: string, processId: string, confirm: Confirm = browserConfirm): boolean {
  const proc = desktopStore.desktops.find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId);
  if (!proc) return false;
  if (desktopStore.processHoldsRunningWork(desktopId, processId)
    && !confirm(closeQuestion(processTitle(proc), proc.type))) return false;
  desktopStore.killProcess(desktopId, processId);
  return true;
}

export interface CloseAct {
  /** The menu line: `Close`, `Close (ends the agent)`, `Cancel connection and close`. */
  label: string;
  /** What it does, for a tooltip. */
  title: string;
  run: () => void;
}

/**
 * Close for a running terminal block in a shell's transcript (a `claude` typed at a prompt). Its ×
 * closes the VIEW, never the work (panel-close.ts): the terminal is promoted to a tile and docked,
 * still running, as a tile's × docks a running process. Only a block that cannot be docked falls
 * back to ending it, behind the one question that names it.
 */
export function closeTerminalBlockAct(executionId: string, title: string, confirm: Confirm = browserConfirm,
  dock: (executionId: string) => { ok: boolean } = desktopStore.dockTerminal): CloseAct {
  return {
    label: 'Close (keeps running on the dock)',
    title: 'Close this view: the terminal keeps running, as a card on the dock. Shut it down from the card.',
    run: () => {
      if (dock(executionId).ok) return;
      if (!confirm(closeQuestion(title, 'pty'))) return;
      desktopStore.closeTerminalBlock(executionId);
    }
  };
}

/** Close for one process, or null when the process is not there. */
export function closeActFor(desktopId: string, processId: string, confirm: Confirm = browserConfirm): CloseAct | null {
  const facts = processMenuFacts(desktopId, processId);
  if (!facts) return null;
  const clear = clearActionFor(desktopId, processId);
  // Already on the dock, the view is already closed: its Close is the dock card's Shut down (one named question).
  if (!facts.docked && !facts.clear?.removesProcess && !facts.connecting && desktopStore.processHoldsRunningWork(desktopId, processId)) {
    return {
      label: 'Close (keeps running on the dock)',
      title: 'Close this view: what it runs keeps running, as a card on the dock. Shut it down from the card or the rail menu.',
      run: () => desktopStore.dockProcess(desktopId, processId)
    };
  }
  const item = closeItem(facts, {
    clear: () => clear?.run(),
    close: () => { endProcess(desktopId, processId, confirm); }
  });
  const title = facts.clear?.removesProcess ? facts.clear.label
    : facts.type === 'agent' ? 'Close: ends the agent'
      : facts.connecting ? 'Cancel the connection and close'
        : 'Close: ends this process (asks first if it is still running something)';
  return { label: item.label, title, run: item.action };
}
