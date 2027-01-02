/**
 * A desktop's processes as the page shows them and as its backend records them: adding one, moving one to another
 * desktop, and what a row remembers (the daemon process of a terminal tile, the place a process last worked in).
 */
import { type DesktopContext, fallbackForegroundProcessId } from './desktop-shared';
import type { DesktopMembership } from './desktop-membership';
import { send } from '$lib/stores/messages';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import type { DesktopProcess } from '$lib/types/desktop';
import type { RepoIdentity } from '$lib/types/terminal';
import { sendLayoutCommand } from './layout-commands';
import { clipName } from '$lib/utils/clip-name';
import { placeJson, samePlace, type ProcessPlace } from '$lib/utils/process-place';
import { dockStore } from './dock.svelte';
import { cliOf } from '$lib/stores/console.svelte';
import { paneTabs } from './pane-tabs.svelte';

export interface DesktopProcessRowsDeps {
  ctx: DesktopContext;
  membership: DesktopMembership;
  panes: { forgetProcess(desktopId: string, processId: string): void };
  /** A process new to this page: its session is opened fresh, not taken for a restored one. */
  noteCreatedThisPage(processId: string): void;
  dockedOn(desktopId: string): (processId: string) => boolean;
  keepFrontOffDock(desktopId: string): void;
}

/** One console on a desktop as its rows change here, by the rule its daemon marks them with (CliRoles.Assign). */
export function withOneConsole(processes: DesktopProcess[]): DesktopProcess[] {
  const cli = cliOf({ processes });
  if (!cli) return processes;
  return processes.map((p) => (p.id === cli.id && p.cliRole !== 'cli' ? { ...p, cliRole: 'cli' } : p));
}

/** Serializes a frontend process to the backend desktop:* process payload. */
function backendProcessPayload(p: DesktopProcess) {
  return {
    id: p.id,
    name: clipName(p.name),
    type: p.type,
    // An agent process's row carries its provider and chat in the two columns it has no other
    // use for, so the layout needs no column that is null for every other process.
    command: p.type === 'agent' ? p.agentKind ?? p.command : p.command,
    connectionProfileId: p.connectionProfileId,
    // A viewer's source columns name the host its file is on (`viewerHost`).
    sourceKind: p.type === 'viewer' ? p.viewerHost?.kind : p.source?.kind,
    sourceUri: p.type === 'viewer' ? p.viewerHost?.uri : p.source?.uri,
    // A desktop-level PTY's row `cwd` is where its program started (restore reads it back as
    // `startCwd`); any other process's is its session's source directory.
    cwd: p.type === 'pty' ? (p.startCwd ?? p.source?.cwd) : p.source?.cwd,
    state: p.state,
    isForeground: true,
    // Desktop-level PTY daemon linkage, when known (see bindDesktopPtyDaemon). Omitted fields
    // never erase what the backend already holds — LayoutService.AddProcess keeps the prior.
    daemonProcessId: p.daemonProcessId,
    daemonInstanceId: p.daemonInstanceId,
    // A viewer's row names the terminal whose host the file is on, in the same column.
    sessionKey: p.type === 'agent' ? p.agentChatId : p.type === 'viewer' ? p.viewerOwnerProcessId
      : p.type === 'panel' ? p.panelHostProcessId : p.sessionKey,
    // A desktop-level PTY's argv, so a restart relaunches it with the same arguments.
    args: p.args,
    waiting: p.waiting,
    // Where the name came from; omitted (an older process) leaves what the row holds.
    nameSource: p.nameSource,
    // Where it was last seen working; omitted leaves what the row holds.
    ...(p.lastPlace ? { place: placeJson(p.lastPlace) } : {})
  };
}

export function createDesktopProcessRows(deps: DesktopProcessRowsDeps) {
  const { ctx, membership, panes, dockedOn, keepFrontOffDock } = deps;
  const { updateDesktop, updateProcess } = ctx;

  /**
   * Records which daemon process a desktop-level PTY tile runs under, so a reload can verify it
   * against the daemon (restore-terminal-tiles.ts) instead of keeping it as an inert tile forever.
   *
   * The same three facts an inline PTY attachment carries — the `process.*` id, the daemon that
   * owns it, and the session it lives in — stamped the same way (`recordInlinePtySession`).
   * Nothing is recorded when the session key is unknown: a verdict asked of the wrong session
   * manager would find the process "missing" on the same daemon and delete a live tile.
   */
  function bindDesktopPtyDaemon(processId: string, daemonProcessId: string, sessionManagerId?: string, spawnedCwd?: string, spawnedRepo?: RepoIdentity) {
    const owner = membership.ownerOf(processId);
    const proc = owner?.process;
    if (!owner || !proc || proc.type !== 'pty') return;
    // A tile restore already verified by id was reconnected under `sessionKey ?? id`
    // (restore-terminal-tiles.ts verifyDesktopPty), so that key is known too.
    const sessionKey = proc.sessionKey ?? (proc.daemonProcessId ? proc.id : undefined);
    if (!sessionKey) return;
    const smId = sessionManagerId ?? proc.sessionManagerId;
    const daemonInstanceId = smId
      ? sessionManagerStore.getSessionManager(smId)?.daemonInstanceId
      : undefined;
    if (proc.daemonProcessId === daemonProcessId && proc.daemonInstanceId === daemonInstanceId && (!spawnedRepo || proc.startRepo)) return;
    // Where the terminal starts: what the daemon says it spawned in (`process:spawned`'s cwd — a
    // restart spawns in the recorded directory, so it says the same). From a daemon too old to say:
    // kept from the FIRST spawn, or the session's directory for a first spawn. A rebind of a tile
    // that already had a process and no recorded directory is a restart, whose session cwd is the
    // fresh session's home, so nothing is recorded rather than that.
    const startCwd = spawnedCwd ?? proc.startCwd ?? (!proc.daemonProcessId && smId ? sessionManagerStore.getCwd(smId) || undefined : undefined);
    // The repository travels with the directory it describes: a spawn elsewhere drops the old one.
    const startRepo = spawnedRepo ?? (startCwd === proc.startCwd ? proc.startRepo : undefined);
    const bind = (p: DesktopProcess) => ({ ...p, daemonProcessId, daemonInstanceId, sessionKey, ...(startCwd ? { startCwd } : {}), ...(startRepo ? { startRepo } : { startRepo: undefined }) });
    // A detached desktop's record is the backend's; the page's memory of it follows so a later
    // lookup (another spawn, a reattach) sees the linkage.
    if (owner.detached) membership.updateDetached(owner.desktopId, processId, bind);
    else updateProcess(owner.desktopId, processId, bind);
    send('desktop:updateProcess', { processId, daemonProcessId, daemonInstanceId, sessionKey, ...(startCwd ? { cwd: startCwd } : {}) });
  }

  /**
   * Records where a process was last seen working (`process-places.svelte.ts` decides when), in the
   * page and on its layout row, so it keeps its project while its host cannot be reached. Nothing
   * is sent when the place is the one already recorded.
   */
  function rememberPlace(processId: string, place: ProcessPlace) {
    const owner = membership.ownerOf(processId);
    if (!owner?.process || samePlace(owner.process.lastPlace, place)) return;
    const set = (p: DesktopProcess) => ({ ...p, lastPlace: place });
    if (owner.detached) membership.updateDetached(owner.desktopId, processId, set);
    else updateProcess(owner.desktopId, processId, set);
    send('desktop:updateProcess', { processId, place: placeJson(place) });
  }

  /**
   * Adds a process to a desktop: optimistic local insert (snappy render, preserves
   * creation-time runtime fields like sessionManagerId/source) + a backend command
   * so the authoritative LayoutService persists the membership for restore.
   */
  function addProcess(desktopId: string, process: DesktopProcess) {
    // A new process whose creator said nothing about its name was named for it (its program, its
    // host, its kind): automatic. One already on a desktop keeps what it has.
    if (!process.nameSource && !membership.ownerOf(process.id)) process = { ...process, nameSource: 'auto' };
    // A command run in its own pane is named by its whole line, which can be longer than a name is kept.
    process = { ...process, name: clipName(process.name) };
    updateDesktop(desktopId, (d) => ({
      ...d,
      processes: withOneConsole([...d.processes, process]),
      foregroundProcessId: process.id
    }));
    ctx.initProcessState(process.id);
    deps.noteCreatedThisPage(process.id);
    sendLayoutCommand('desktop:addProcess', { desktopId, process: backendProcessPayload(process) });
  }

  /**
   * Moves a process to another open desktop with its terminal still running (tmux break-pane /
   * join-pane). Its pane leaves the old layout; the backend's AddProcess moves the row.
   */
  function moveProcessToDesktop(processId: string, toDesktopId: string): boolean {
    const owner = membership.ownerOf(processId);
    if (!owner || owner.detached || owner.desktopId === toDesktopId) return false;
    if (!ctx.getDesktops().some((d) => d.id === toDesktopId)) return false;
    // A desktop's console stays on it, and where it goes there is one already (docs/features/cli.md, Decision 7).
    if (owner.process.type === 'powershell') return false;
    const process = owner.process;
    panes.forgetProcess(owner.desktopId, processId);
    paneTabs.processLeft(owner.desktopId, processId);
    let fallback: string | null = null;
    updateDesktop(owner.desktopId, (d) => {
      const processes = withOneConsole(d.processes.filter((p) => p.id !== processId));
      if (d.foregroundProcessId !== processId) return { ...d, processes };
      fallback = fallbackForegroundProcessId(processes, dockedOn(owner.desktopId));
      return { ...d, processes, foregroundProcessId: fallback };
    });
    updateDesktop(toDesktopId, (d) => ({
      ...d, processes: withOneConsole([...d.processes, process]), foregroundProcessId: d.foregroundProcessId ?? process.id
    }));
    sendLayoutCommand('desktop:addProcess', { desktopId: toDesktopId, process: backendProcessPayload(process) });
    if (fallback) send('desktop:setForeground', { desktopId: owner.desktopId, processId: fallback });
    // A docked process stays docked where it goes, as its row does: shown as a pane here, it was docked
    // again by the next reload, and an undock after the move had nothing to undo and told no one.
    if (dockStore.isDocked(owner.desktopId, processId)) dockStore.applyPlacement(toDesktopId, processId, 'drawer');
    // The add records what arrives as the target's front. What was in front there stays, unless it is on
    // the dock and this is not.
    const front = ctx.getDesktops().find((d) => d.id === toDesktopId)?.foregroundProcessId;
    if (front && front !== processId) send('desktop:setForeground', { desktopId: toDesktopId, processId: front });
    keepFrontOffDock(toDesktopId);
    return true;
  }

  return { addProcess, moveProcessToDesktop, bindDesktopPtyDaemon, rememberPlace };
}
