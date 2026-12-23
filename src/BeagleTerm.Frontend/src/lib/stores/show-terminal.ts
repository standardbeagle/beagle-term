/**
 * "Take me to this terminal", for every list that can only name one by its daemon process id: the project panel, the
 * dock's Unplaced section, the backlog. One owner, because each list used to give up on its own: a terminal an agent
 * was started in from the backlog is on no desktop, and the panel answered its Show button with "not on a desktop in
 * this window" while the agent waited for an answer nobody could give it.
 *
 *  - on an open desktop: that desktop, that pane, with the keyboard in it;
 *  - on a detached desktop: the desktop comes back as a tab, and then the same;
 *  - on no desktop: it is put on the desktop in front, and then the same.
 *
 * It never types into the terminal and never answers for the user.
 */
import type { DesktopProcess } from '$lib/types/desktop';
import { FEED_ENDED_EVIDENCE } from '$lib/utils/readonly-terminal';
import { hostLabelOf } from '$lib/utils/host-name';
import { requestRevealLatest } from '$lib/utils/reveal-latest';
import { centerFocus } from './center-focus.svelte';
import { desktopStore } from './desktop.svelte';
import { readonlyTerminals } from './readonly-terminals.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { unplacedStore, type UnplacedHost, type UnplacedProcess } from './unplaced.svelte';

/** The window's session manager for a terminal, when it is connected to it. */
function managerOf(p: UnplacedProcess) {
  return sessionManagerStore.getSessionManager(p.sessionManagerId);
}

/**
 * Whether the window can reach a terminal to show or end it. A request names its session manager, and one the window
 * does not know is routed to this computer's daemon — right for a terminal here (a `bctl op start` one, in the CLI's
 * own session), never for another host's.
 */
export function canReachUnplaced(p: UnplacedProcess, host: UnplacedHost): boolean {
  return host.uri === null || !!managerOf(p);
}

/** Puts a terminal no desktop shows on `desktopId`. False when the window cannot reach it or it could not be drawn. */
export function placeTerminal(desktopId: string, p: UnplacedProcess, host: UnplacedHost): boolean {
  if (!canReachUnplaced(p, host)) return false;
  const sm = managerOf(p);
  // On its own host, the way a session's own terminals are (process-state.svelte.ts).
  const source: DesktopProcess['source'] = sm?.connectionKind && sm.connectionKind !== 'local' && sm.connectionUri
    ? { kind: sm.connectionKind, uri: sm.connectionUri } : undefined;
  // Into the desktop's main panel when a shell there runs in its session; a tile otherwise.
  if (!p.readonly && desktopStore.showTerminalInline(desktopId, {
    processId: p.processId, sessionManagerId: p.sessionManagerId, command: p.command, args: p.args ?? []
  })) {
    unplacedStore.forget(p.processId);
    return true;
  }
  const shown = desktopStore.adoptTerminal(desktopId, {
    processId: p.processId, sessionManagerId: p.sessionManagerId, command: p.command,
    args: p.args ?? [], title: p.title ?? null, ...(p.readonly ? { readonly: true } : {})
  }, source);
  if (!shown) return false;
  if (p.readonly) readonlyTerminals.note(p.processId, p.evidence === FEED_ENDED_EVIDENCE);
  unplacedStore.forget(p.processId);
  return true;
}

function unplaced(processId: string): { process: UnplacedProcess; host: UnplacedHost } | undefined {
  for (const host of unplacedStore.hosts) {
    const process = host.processes.find((p) => p.processId === processId);
    if (process) return { process, host };
  }
  return undefined;
}

/** Brings the pane that shows it to the front with the keyboard in it. */
function goTo(processId: string): boolean {
  const pane = desktopStore.locateDaemonProcessPane(processId);
  if (!pane) return false;
  desktopStore.setActiveDesktop(pane.desktopId);
  desktopStore.foregroundProcess(pane.desktopId, pane.processId);
  // A console can show several terminals: this one gets the keyboard, and its latest output is scrolled into view.
  if (pane.executionId) requestRevealLatest(pane.desktopId, pane.processId, pane.executionId);
  centerFocus.request(pane.desktopId, { executionId: pane.executionId });
  return true;
}

/** Brings a terminal in front of the user, wherever it is. False when this window cannot, and nothing changed. */
export function showTerminal(processId: string): boolean {
  if (goTo(processId)) return true;
  const away = desktopStore.detachedDesktopShowing(processId);
  if (away) {
    desktopStore.reattachDesktop(away.desktopId, () => { goTo(processId); });
    return true;
  }
  const found = unplaced(processId);
  const desktopId = desktopStore.activeDesktopId;
  if (!found || !desktopId || !placeTerminal(desktopId, found.process, found.host)) return false;
  goTo(processId);
  return true;
}

/** Why {@link showTerminal} could not, in the user's words. */
export function whyNotShown(processId: string): string {
  const found = unplaced(processId);
  if (found && !canReachUnplaced(found.process, found.host)) {
    return `This window has no session open on ${hostLabelOf(found.host.key, found.host.label)}. Open a tab there, then press again.`;
  }
  return 'It is on no desktop open in this window. Its desktop may be closed: open it from the sidebar. Or it has just ended.';
}

/**
 * The press of a "show it" button: `show` (a panel's own, which also closes the panel), then once more after asking
 * the hosts — a terminal started seconds ago is not in the list this window last read. Null when it worked, otherwise
 * what to tell the user.
 */
export async function pressShowTerminal(processId: string, show: () => boolean): Promise<string | null> {
  if (show()) return null;
  await unplacedStore.refresh();
  return show() ? null : whyNotShown(processId);
}

/** The desktop a terminal on none would be put on, by name; null when a desktop already shows it. */
export function wouldPlaceOn(processId: string): string | null {
  if (desktopStore.locateDaemonProcessPane(processId) || desktopStore.detachedDesktopShowing(processId)) return null;
  if (!unplaced(processId)) return null;
  return desktopStore.desktops.find((d) => d.id === desktopStore.activeDesktopId)?.name ?? null;
}

/** The open desktop that shows a terminal, by name. */
export function shownOn(processId: string): string | null {
  return desktopStore.locateDaemonProcess(processId)?.desktopName ?? null;
}
