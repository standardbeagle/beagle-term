/**
 * "Take me to this terminal", for every list that can only name one by its daemon process id: the project panel, the
 * dock's Unplaced section, the backlog. One owner, because each list used to give up on its own: a terminal an agent
 * was started in from the backlog is on no desktop, and the panel answered its Show button with "not on a desktop in
 * this window" while the agent waited for an answer nobody could give it.
 *
 *  - on an open desktop: that desktop, that pane, with the keyboard in it;
 *  - on a detached desktop: the desktop comes back as a tab, and then the same;
 *  - on another host's desktop that is no tab here: that desktop is opened, and then the same;
 *  - on no desktop: it is put on the desktop in front (a new one when none is open), and then the same.
 *
 * It never types into the terminal and never answers for the user.
 */
import type { DesktopProcess } from '$lib/types/desktop';
import { FEED_ENDED_EVIDENCE } from '$lib/utils/readonly-terminal';
import { connectionKindFromUri } from '$lib/utils/connection';
import { requestRevealLatest } from '$lib/utils/reveal-latest';
import { centerFocus } from './center-focus.svelte';
import { desktopStore } from './desktop.svelte';
import { hostDesktopsStore } from './host-desktops.svelte';
import { hostLinks } from './host-links.svelte';
import { readonlyTerminals } from './readonly-terminals.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { unplacedStore, type UnplacedHost, type UnplacedProcess } from './unplaced.svelte';

/** What placing needs to know of a terminal: an Unplaced entry, or a daemon's request to show one. */
export type PlaceableTerminal = Pick<UnplacedProcess, 'processId' | 'command'>
  & Partial<Pick<UnplacedProcess, 'sessionManagerId' | 'args' | 'title' | 'readonly' | 'evidence'>>;
/** The host a terminal is on. `uri` is null for this computer. */
export type TerminalHost = Pick<UnplacedHost, 'key' | 'uri' | 'daemonInstanceId'>;

/** The window's session manager for a terminal, when it is connected to it. */
function managerOf(p: PlaceableTerminal) {
  return p.sessionManagerId ? sessionManagerStore.getSessionManager(p.sessionManagerId) : undefined;
}

/**
 * The id to ask a terminal's daemon through, to preview or end it: its own session when the window has it, else its
 * host. Undefined when the window is not connected to that host. An id the window does not know is routed to this
 * computer's daemon, which is right for a terminal here (a `bctl op start` one, in the CLI's own session) and never
 * for another host's.
 */
export function routeToTerminal(p: PlaceableTerminal, host: TerminalHost): string | undefined {
  return managerOf(p)?.id ?? hostLinks.routeTo(host.key) ?? (host.uri === null ? p.sessionManagerId : undefined);
}

/**
 * Puts a terminal no desktop shows on `desktopId`. False when it could not be drawn.
 *
 * Its own session is used when the window has it. One the window never connected to — a terminal started from the
 * backlog or by a CLI has a session of its own — gets a tile that names its HOST: it connects a session there and
 * attaches, the way a reload brings a tile back, and says in the tile when the host cannot be reached. It used to be
 * refused, with advice to open a tab there that could not help: a new tab is a new session, not the terminal's.
 */
export function placeTerminal(desktopId: string, p: PlaceableTerminal, host: TerminalHost, o: { tile?: boolean } = {}): boolean {
  const sm = managerOf(p);
  const source: DesktopProcess['source'] = sm
    ? sm.connectionKind && sm.connectionKind !== 'local' && sm.connectionUri
      ? { kind: sm.connectionKind, uri: sm.connectionUri } : undefined
    : host.uri ? { kind: connectionKindFromUri(host.uri), uri: host.uri } : undefined;
  // Into the desktop's main panel when a shell there runs in its session; a tile otherwise.
  if (sm && !p.readonly && !o.tile && desktopStore.showTerminalInline(desktopId, {
    processId: p.processId, sessionManagerId: sm.id, command: p.command, args: p.args ?? []
  })) {
    unplacedStore.forget(p.processId);
    return true;
  }
  const onHost = sm ? undefined : hostLinks.managerOn(host.key);
  const daemonInstanceId = sm ? undefined
    : host.daemonInstanceId ?? (onHost ? sessionManagerStore.getSessionManager(onHost)?.daemonInstanceId : undefined);
  const shown = desktopStore.adoptTerminal(desktopId, {
    processId: p.processId, sessionManagerId: sm?.id, command: p.command,
    args: p.args ?? [], title: p.title ?? null, ...(p.readonly ? { readonly: true } : {}),
    // Which daemon runs it: what tells "it ended meanwhile" from "its daemon restarted" when the tile asks.
    ...(daemonInstanceId ? { daemonInstanceId } : {})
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

/** `stay`: the terminal comes to the front, and the keyboard stays where it is (Ctrl+Enter in the sidebar). */
interface ShowOptions { stay?: boolean }

/** Brings the pane that shows it to the front with the keyboard in it. */
function goTo(processId: string, { stay = false }: ShowOptions = {}): boolean {
  const pane = desktopStore.locateDaemonProcessPane(processId);
  if (!pane) return false;
  desktopStore.goToTerminal(pane.desktopId, pane.processId);
  // A console can show several terminals: this one gets the keyboard, and its latest output is scrolled into view.
  if (pane.executionId) requestRevealLatest(pane.desktopId, pane.processId, pane.executionId);
  if (!stay) centerFocus.request(pane.desktopId, { executionId: pane.executionId });
  return true;
}

/** Puts a terminal no desktop shows on `desktopId`, in front with the keyboard in it. False when it could not be drawn. */
export function placeAndGo(desktopId: string, p: PlaceableTerminal, host: TerminalHost, opts: ShowOptions = {}): boolean {
  if (!placeTerminal(desktopId, p, host)) return false;
  goTo(p.processId, opts);
  return true;
}

/** Brings a terminal in front of the user, wherever it is. False when this window cannot, and nothing changed. */
export function showTerminal(processId: string, opts: ShowOptions = {}): boolean {
  if (goTo(processId, opts)) return true;
  const away = desktopStore.detachedDesktopShowing(processId);
  if (away) {
    desktopStore.reattachDesktop(away.desktopId, () => { goTo(processId, opts); }, { keepKeyboard: opts.stay });
    return true;
  }
  const found = unplaced(processId);
  const desktopId = desktopStore.activeDesktopId;
  return !!found && !!desktopId && placeAndGo(desktopId, found.process, found.host, opts);
}

/** Why {@link pressShowTerminal} could not, in the user's words. */
function whyNotShown(processId: string, name = 'It'): string {
  if (unplaced(processId)) return `${name} could not be put on this desktop. Open a new tab, then press again.`;
  return `${name} is on no desktop, and no connected host lists it as running. It has probably just ended.`;
}

/** Presses that are still looking, by terminal. */
const opening = new Map<string, Promise<string | null>>();

/**
 * The press of a "show it" button: `show` (a panel's own, which also closes the panel), then what `show` cannot do at
 * once: ask the hosts (a terminal started a moment ago is not in the list this window last read), open the desktop it is
 * recorded on, or make one to put it on. Pressed again meanwhile, it is the same press. Null when it worked, otherwise
 * what to tell the user.
 */
export function pressShowTerminal(processId: string, show: () => boolean, name?: string): Promise<string | null> {
  const same = opening.get(processId);
  if (same) return same;
  if (show()) return Promise.resolve(null);
  const looking = lookAndShow(processId, show, name).finally(() => opening.delete(processId));
  opening.set(processId, looking);
  return looking;
}

async function lookAndShow(processId: string, show: () => boolean, name?: string): Promise<string | null> {
  await unplacedStore.refresh();
  if (show()) return null;
  if (unplaced(processId) && !desktopStore.activeDesktopId) {
    desktopStore.createDesktop();
    if (show()) return null;
  }
  // No host lists it as unplaced, so a desktop has it: one made since the hosts' desktops were last read, perhaps.
  if (!unplaced(processId) && !hostDesktopsStore.notOpenWith(processId)) {
    await hostDesktopsStore.refreshConnected();
    if (show()) return null;
  }
  const away = hostDesktopsStore.notOpenWith(processId);
  if (!away) return whyNotShown(processId, name);
  if (!await hostDesktopsStore.attach(away.key, away.id)) {
    const why = hostDesktopsStore.listingFor(away.key)?.attachError?.message;
    return `${name ?? 'It'} is on “${away.name}”, which could not be opened${why ? `: ${why.replace(/\.$/, '')}` : ''}. Press again, or open it from the sidebar.`;
  }
  show();
  return null;
}

/** Whether {@link pressShowTerminal} has a place to go to, as this window knows it now. */
export const canShowTerminal = (processId: string): boolean =>
  !!desktopStore.locateDaemonProcessPane(processId) || !!desktopStore.detachedDesktopShowing(processId) || !!unplaced(processId)
  || !!hostDesktopsStore.notOpenWith(processId);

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
