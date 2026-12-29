/**
 * Desktop store facade — composes sub-stores and re-exports the same public API.
 *
 * IMPORTANT: Component render state that must survive desktop switches MUST be
 * stored here via ExecutionRenderState, NOT in DOM attributes (dataset, inline
 * styles) or component-local variables. Svelte destroys all components for a
 * hidden desktop and recreates them when the user switches back — DOM state is
 * lost on every switch. Use updateExecutionRenderState() / getExecutionRenderState()
 * to persist and restore visual state like shrunk heights, scroll positions, etc.
 */
import { liveUpgradeStore } from './live-upgrade.svelte';
import { flushSync } from 'svelte';
import { reportedExitCode, type ExitReport } from '$lib/utils/exit-status';
import { send, on, onConnectionChange } from '$lib/stores/messages';
import { attentionStore } from '$lib/stores/attention.svelte';
import { environmentStore } from '$lib/stores/environment.svelte';
import { processConnectionKey } from '$lib/stores/connection.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { hostLinks, hostKeyOfRoute } from '$lib/stores/host-links.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { summarizeLost, summarizeReconnected } from '$lib/utils/restart-messages';
import { hostLabelOf } from '$lib/utils/host-name';
import type { Desktop, DesktopProcess } from '$lib/types/desktop';
import { isViewProcess } from '$lib/types/desktop';
import type { FailedLaunch, RepoIdentity, TileStart } from '$lib/types/terminal';
import type { TerminalOutput, PtyCreatedPayload, PtyExitedPayload, PtyBackgroundedPayload, PtyForegroundedPayload } from '$lib/types';
import { frontKindOf, type FrontKind } from '$lib/utils/placeholder';
import { createDefaultTabState, type DesktopContext, type PendingAgentRestore,
  type PendingOverlayRestore, type DetachedDesktop, type DesktopCloseSummary, type TabState,
  fallbackForegroundProcessId, successorForegroundProcessId, endExecution } from './desktop-shared';
import { turnIndex, ptyWorkKey } from './turn-index.svelte';
import { restoreResults } from './restore-results.svelte';
import { createDesktopCore } from './desktop-core.svelte';
import { createProcessState } from './process-state.svelte';
import { createExecutionActions } from './execution-actions.svelte';
import { createHistoryStore } from './history-store.svelte';
import { createDesktopRestore, insertBySortOrder } from './desktop-restore';
import { createPtyUnverified } from './pty-unverified';
import { widgetPanelStore } from './widget-panels.svelte';
import { browserPanelStore, panelLabel } from './browser-panels.svelte';
import { restoreStatus } from './restore-status.svelte';
import { tryRequest, silenceDeadline } from './rpc';
import { noteDesktopEdit } from './desktop-edits';
import type { ShutdownFailure, ShutdownOptions, ShutdownResult } from '$lib/utils/desktop-shutdown';
import { sendToDock, type DockChordTarget } from './dock-chord';
import { processStore, type SpawnPlacement } from './process.svelte';
import { HELD_STARTED_NOTE } from '$lib/utils/replace-flow';
import { createProcessSessions } from './process-session';
import { createDesktopMembership } from './desktop-membership';
import { createProcessRuntime } from './process-runtime';
import type { DaemonProcessLocation } from './process-attention';
import { resolveNotificationTarget as resolveTarget, type NotificationTarget, type NotificationTargetDeps } from './notification-target';
import type { FrontendNotification } from '$lib/types/notification-types';
import { createInlinePtyDock } from './inline-pty-dock';
import { createTmuxPanes } from './tmux-panes';
import { processSuspension } from './process-suspension.svelte';
import { ownEditId, sendLayoutCommand } from './layout-commands';
import { createInlinePtyInterruption, type ProcessInterruptedPayload } from './inline-pty-interruption';
import { interruptions } from './interruptions.svelte';
import { createHeldElsewhereWatch, type HolderFact } from './held-elsewhere-watch';
import { DAEMON_RESTARTED_CODE, UNMEASURED_SPAWN } from '$lib/utils/pty-attach';
import { createInlineAttachFailure } from './inline-attach-failure';
import { ptyReattach } from './pty-reattach';
import { terminalFiles } from './terminal-files.svelte';
import { exitResumeHint } from './exit-resume-hints.svelte';
import { tileArgv } from '$lib/utils/desktop-pty-tile';
import { claudeSessionIdIn, recordArgv, type RestartChoice, type RestartRecord, type RestartResult, type ResumeCommand } from '$lib/utils/process-resume';
import { restartInlinePty, resumeInlinePty, RESTART_OWNER_GONE } from './inline-pty-restart';
import { clipName } from '$lib/utils/clip-name';
import { placeJson, samePlace, type ProcessPlace } from '$lib/utils/process-place';
import { restartNeedsChoice, suggestRestartCwd } from './restart-cwd';
import { createRecoveredTerminals } from './recovered-terminals';
import { spawnedLaunch, type SpawnedLaunch } from './launch';
import { settingsStore } from './settings.svelte';
import { dockStore } from './dock.svelte';
import { consoleStore } from '$lib/stores/console.svelte';
import { findSessionProcess } from '$lib/utils/object-actions';
import type { ExecutionTarget } from '$lib/stores/execution-actions.svelte';
import { paneTabs } from './pane-tabs.svelte';
import { agentProcesses } from './agent-processes.svelte';
import { CLI_TAB, processTabKey } from '$lib/utils/pane-tabs';
import { taskOrderStore } from './task-order.svelte';
import { taskStore } from './tasks.svelte';
import { appendCappedOutputs } from './execution-output-cap';
import { produce } from '$lib/utils/copy-on-write';
import { renderableExecutions } from './desktop-executions';
import { createDesktopPanes } from './desktop-panes';
import { hasPane, leaves, type SplitOptions } from '$lib/utils/pane-layout';
import { railSources } from './rail-sources';
import { forgetPayload } from './continued-terminals';
import { parseRunOutcome, type RunOutcome } from '../utils/run-outcome';

// The restore pipeline lives in desktop-restore.ts; the helper stays exported from here for its
// existing importers.
export { insertBySortOrder };

/** What an inline terminal spawned — enough to send the same spawn again (see registerInlineSpawn). */
export interface InlineSpawnRequest {
  command: string;
  args?: string[];
  cols: number;
  rows: number;
  cwd?: string;
  /** A "Start again": the daemon's kept request (see the pty output's `respawnOf`). */
  respawnOf?: string;
  /** A restart of a terminal a stop or replace cut off (see the pty output's `continueOf`). */
  continueOf?: string;
  /** A terminal opened beside another (see the pty output's `cwdOf`). */
  cwdOf?: string;
}

/** The `code` the backend puts on a refusal from a daemon that no longer knows the manager. */
const SESSION_MANAGER_GONE = 'session-manager-gone';
/** The `code` on a spawn refusal after the user cancelled its wait for an agent slot. */
const SLOT_CANCELLED = 'slot-cancelled';
/** The `code` on a refusal that asks the user: may the terminal's helper be compiled on the other computer. */
const REMOTE_COMPILE = 'remote-compile';

const inlinePtyCorrelations = new Set<string>();

/** The note on a terminal that another window started, and that was over before this window asked. */
const ENDED_ELSEWHERE_NOTE = 'Another window started this, and it has ended.';

/** The note a block ends with when its agent-slot wait ended without starting, by how it ended. */
export function slotCancelledNote(why: string | undefined, program: string): string {
  switch (why) {
    case 'expired':
      return `The wait for an agent slot ran out; ${program} did not start`;
    default:
      return `Cancelled while waiting for an agent slot; ${program} did not start`;
  }
}

/**
 * Agent chats that survived a reload, keyed by the desktop that owned them, waiting for that
 * desktop's overlay to reopen them. See DesktopContext.setPendingAgentRestore.
 *
 * REACTIVE, and replaced rather than mutated on every write. It is filled asynchronously — the
 * restore first asks the host which recorded sessions are still alive — so it lands well after
 * the desktop list has settled. The OverlayManager consumes it from an `$effect`; with a plain
 * Map that effect had nothing to re-run on, and the chats stayed queued forever while the panel
 * never reappeared. In-place `set`/`delete` on a $state Map would have the same problem.
 */
let pendingAgentRestores = $state<Map<string, PendingAgentRestore[]>>(new Map());

/**
 * Editor/viewer overlays recorded against a desktop, waiting for its overlay state to reopen
 * them. Reactive for the same reason as pendingAgentRestores — the OverlayManager consumes from
 * an `$effect` — but filled synchronously during restore: a binding needs no liveness check.
 */
let pendingOverlayRestores = $state<Map<string, PendingOverlayRestore[]>>(new Map());

function createDesktopStore() {
  let desktops = $state<Desktop[]>([]);
  let activeDesktopId = $state<string | null>(null);
  // Desktops that are detached rather than closed: still there, still running, just not tabs.
  let detachedDesktops = $state<DetachedDesktop[]>([]);

  const activeDesktop = $derived(
    activeDesktopId ? desktops.find((d) => d.id === activeDesktopId) : undefined
  );

  const unsubscribes: (() => void)[] = [];

  /**
   * Tracks a one-shot subscription so cleanup() can drop it if its reply never comes, and drops
   * the tracking entry itself the moment it fires. Restore issues several of these per desktop
   * (sm:processes, acp:sessions, sm:history ...); pushing the raw unsub and never removing it
   * grew `unsubscribes` by a handful of dead closures on every reload and reattach.
   */
  function trackUntilFired(unsub: () => void): () => void {
    const tracked = () => {
      unsub();
      const idx = unsubscribes.indexOf(tracked);
      if (idx !== -1) unsubscribes.splice(idx, 1);
    };
    unsubscribes.push(tracked);
    return tracked;
  }

  /**
   * Execution routes, live inline terminals, and the one retire path for everything the page
   * holds per execution (process-runtime.ts).
   */
  const runtime = createProcessRuntime();
  // The turn index forgets a turn whose block or process the page retires (turn-index.svelte.ts).
  turnIndex.register(runtime);
  runtime.onRetireProcess((processId) => restoreResults.forget(processId));

  let processStates = $state<Map<string, TabState>>(new Map());
  let desktopUnreadCounts = $state<Map<string, number>>(new Map());

  // --- Foreground process derived state ---

  const foregroundProcessId = $derived(activeDesktop?.foregroundProcessId ?? null);
  const activeForegroundProc = $derived(
    foregroundProcessId
      ? activeDesktop?.processes.find((p) => p.id === foregroundProcessId) ?? null
      : null
  );
  const activeSessionId = $derived(activeForegroundProc?.sessionId ?? null);
  const ptyProcesses = $derived(
    desktops.flatMap((d) => d.processes.filter((p) => p.type === 'pty'))
  );
  const activePtyProcess = $derived(
    activeForegroundProc?.type === 'pty' ? activeForegroundProc : null
  );
  const activePtySessionId = $derived(activePtyProcess?.sessionId ?? null);
  const backgroundedPtyProcesses = $derived(
    desktops.flatMap((d) => d.processes.filter((p) => p.type === 'pty' && p.state === 'backgrounded'))
  );
  const detachedPtyProcesses = $derived(
    desktops.flatMap((d) => d.processes.filter((p) => p.type === 'pty' && p.state === 'detached'))
  );
  const foregroundState = $derived(
    foregroundProcessId ? processStates.get(foregroundProcessId) ?? null : null
  );
  const executions = $derived(foregroundState?.executions ?? []);
  const activeExecutionIds = $derived(foregroundState?.activeExecutionIds ?? []);
  const isExecuting = $derived(activeExecutionIds.length > 0);
  const isSessionReady = $derived(activeSessionId !== null);
  const foregroundKind = $derived<FrontKind>(frontKindOf(activeForegroundProc));
  const currentExecution = $derived(
    activeExecutionIds.length > 0
      ? foregroundState?.executions.find((e) => e.id === activeExecutionIds[activeExecutionIds.length - 1]) ?? null
      : null
  );
  const inputBuffer = $derived(foregroundState?.inputBuffer ?? '');
  // Scoped to THIS tab's session. The fallback used to be one global string written by every
  // `sm:connecting` from every host, so two tabs connecting to different hosts each showed the
  // other's stage message; `connectingMessageFor` answers for one session, and refuses to answer
  // at all when it cannot tell which connect a message belongs to.
  const connectionStatus = $derived(
    activeForegroundProc?.connectionStatus
    ?? sessionManagerStore.connectingMessageFor(activeForegroundProc?.sessionManagerId)
    ?? null
  );
  const history = $derived(foregroundState?.history ?? []);

  /**
   * Executions for a SPECIFIC desktop's foreground process.
   *
   * Unlike the global `executions` derived (which follows `activeDesktopId`),
   * this reads only `desktops` + `processStates` — neither depends on which
   * desktop is active. Each desktop's `Terminal` renders its OWN list, so
   * switching desktops does NOT change another desktop's list and therefore
   * does NOT destroy its keyed execution blocks. That is what keeps a live PTY
   * (e.g. `claude`) mounted and alive across tab switches instead of being
   * torn down and respawned. It also stops every mounted desktop's Terminal
   * from rendering the active desktop's executions (a latent duplicate-render).
   */
  /** The active desktop, read straight from state — see the note on `getActiveDesktop` below. */
  function currentDesktop(): Desktop | undefined {
    return activeDesktopId ? desktops.find((d) => d.id === activeDesktopId) : undefined;
  }

  function executionsForDesktop(desktopId: string) {
    const d = desktops.find((x) => x.id === desktopId);
    const fg = d?.foregroundProcessId ?? null;
    return fg ? processStates.get(fg)?.executions ?? [] : [];
  }

  /** Blocks to mount for a desktop: the foreground process's, plus other processes' live terminals, parked. */
  function renderableExecutionsForDesktop(desktopId: string) {
    const d = desktops.find((x) => x.id === desktopId);
    if (!d) return [];
    return renderableExecutions(
      d.processes.map((p) => p.id),
      d.foregroundProcessId ?? null,
      (id) => processStates.get(id)?.executions,
      panes.visiblePanes(desktopId)
    );
  }

  // The desktop's live panes — a layout tree per desktop, persisted with it (desktop-panes.ts).
  const panes = createDesktopPanes({
    getDesktops: () => desktops,
    updateDesktop: (id, updater) => updateDesktop(id, updater),
    send: (type, payload) => send(type, payload),
    // A process folded into a pane's tab group (pane-tabs) is drawn as that pane's tab, never as a pane.
    isDocked: (desktopId, processId) => dockStore.isDocked(desktopId, processId) || foldHost(desktopId, processId) !== null
  });

  /**
   * The dock is a drawer for the processes that are NOT panes. Docking one (here, from the daemon,
   * or from another window) takes it out of the pane tree. This window undocking one drops it at the
   * END of the desktop's process list — the daemon's SetPlacement moves its row there too, so a
   * reload agrees — and adds no pane: whoever undocked it says where it shows (a dock card's click
   * brings it to the front; tileProcess and a tmux split lay it out). A placement applied from the
   * daemon never touches the list or the panes here: a restore row saying "pane" is every ordinary
   * process, and the rows and the stored tree already say where each one is. One another client just
   * made does move in the list (`remote.settlePlacements`).
   */
  function onPlacement(desktopId: string, processId: string, kind: 'drawer' | 'pane', origin: 'local' | 'applied') {
    if (kind === 'drawer') {
      // The front goes to a neighbouring pane first, so the rest of the layout stays on screen.
      // The stored tree, not the drawn one: the dock already prunes this process from what is drawn.
      const d = desktops.find((x) => x.id === desktopId);
      const shown = leaves(d?.paneLayout?.root).filter((id) => d?.processes.some((p) => p.id === id));
      const at = shown.indexOf(processId);
      // A process shown alone, outside the tree, has no neighbour there: the ordinary rule picks.
      if (d?.foregroundProcessId === processId && shown.length >= 2 && at >= 0) {
        const next = shown[at > 0 ? at - 1 : 1];
        if (next && next !== processId) setForeground(desktopId, next);
      }
      panes.forgetProcess(desktopId, processId);
      // Whatever docked it here: the header, the rail's menu, a column move asked for by a window call.
      if (origin === 'local') keepFrontOffDock(desktopId);
      return;
    }
    if (origin === 'local') moveToEnd(desktopId, processId);
  }

  /** Where a process that left the dock goes in its desktop's list; the daemon's SetPlacement does the same. */
  function moveToEnd(desktopId: string, processId: string) {
    updateDesktop(desktopId, (d) => {
      const moving = d.processes.find((p) => p.id === processId);
      if (!moving || d.processes[d.processes.length - 1] === moving) return d;
      return { ...d, processes: [...d.processes.filter((p) => p !== moving), moving] };
    });
  }

  /**
   * A docked process is not what its desktop shows while anything undocked is there to show: hands the
   * front to the process that would take it if the docked one left (successorForegroundProcessId).
   * With everything docked the front stays, so the desktop keeps something to type into.
   *
   * For a placement another client made, desktop-sync.ts asks once ALL the rows of a change are
   * applied: asked row by row, the front would hop along a desktop whose processes are all docked.
   */
  function keepFrontOffDock(desktopId: string) {
    const d = desktops.find((x) => x.id === desktopId);
    const front = d?.foregroundProcessId;
    if (!d || !front || !dockStore.isDocked(desktopId, front)) return;
    const next = successorForegroundProcessId(d.processes, front, dockedOn(desktopId));
    if (next === front) return;
    setForeground(desktopId, next);
    const shown = d.processes.find((p) => p.id === next);
    if (shown?.sessionId) environmentStore.refresh(shown.sessionId);
  }
  const { splitWith, closeSplit, toggleSplit, splitPairFor, splitRatio, setSplitRatio } = panes;

  /**
   * Shows a process as a pane beside what is in front, taking it off the dock first. With nothing
   * else in front — or past the pane limit — it takes the front instead, so it is on screen either way.
   */
  function tileProcess(desktopId: string, processId: string) {
    const d = desktops.find((x) => x.id === desktopId);
    if (!d?.processes.some((p) => p.id === processId)) return;
    paneTabs.unfold(desktopId, processId);
    if (dockStore.isDocked(desktopId, processId)) dockStore.undock(desktopId, processId);
    const now = desktops.find((x) => x.id === desktopId);
    const fg = now?.foregroundProcessId;
    // A docked front (everything else is on the dock) is not on screen to be beside.
    if (fg && fg !== processId && dockStore.isDocked(desktopId, fg)) {
      setForeground(desktopId, processId);
      return;
    }
    if (fg === processId) {
      // Alone in front: the process that would take the front from it comes in beside it.
      const partner = successorForegroundProcessId(now!.processes, processId, dockedOn(desktopId));
      if (partner && partner !== processId) splitWith(desktopId, partner);
      return;
    }
    if (!fg || !panes.addPane(desktopId, processId, fg, { dir: 'h' })) setForeground(desktopId, processId);
  }

  /**
   * A pane dropped on another (process-drag.svelte.ts): to the target's desktop first when it came
   * from another (`moveProcessToDesktop`, join-pane across windows), off the dock if it was there,
   * then split the target (`split`, desktop-panes `movePane` — tmux join-pane) or swap with it (null,
   * tmux swap-pane). The dropped pane takes the focus. True when the layout changed.
   */
  function dropProcessOnPane(fromDesktopId: string, processId: string, toDesktopId: string, targetId: string,
    split: SplitOptions | null): boolean {
    if (processId === targetId) return false;
    if (fromDesktopId !== toDesktopId && !moveProcessToDesktop(processId, toDesktopId)) return false;
    paneTabs.unfold(toDesktopId, processId);
    if (dockStore.isDocked(toDesktopId, processId)) dockStore.undock(toDesktopId, processId);
    const ok = split ? panes.movePane(toDesktopId, processId, targetId, split) : panes.swap(toDesktopId, processId, targetId);
    if (ok) setForeground(toDesktopId, processId);
    return ok;
  }

  /** Focus one pane of the layout: it becomes the foreground; the layout stays as it is. */
  function focusSplitPane(desktopId: string, processId: string) {
    const d = desktops.find((x) => x.id === desktopId);
    if (!d || !d.foregroundProcessId || d.foregroundProcessId === processId) return;
    if (desktopId === activeDesktopId) core.stay();
    setForeground(desktopId, processId);
  }

  /** Whether a process is on `desktopId`'s dock, for the rules that pick who is in front (desktop-shared). */
  // Never handed the front: a docked process, or one folded into a pane as a tab (its pane is shown instead).
  const dockedOn = (desktopId: string) => (processId: string) =>
    dockStore.isDocked(desktopId, processId) || foldHost(desktopId, processId) !== null;

  /**
   * The pane a process is folded into, while that pane is on the desktop. A fold naming a pane that is gone (moved
   * by another window, merged into the CLI, not restored) hides nothing: the process is a pane of its own again.
   */
  function foldHost(desktopId: string, processId: string): string | null {
    const host = paneTabs.foldedHostOf(desktopId, processId);
    if (!host) return null;
    return desktops.find((d) => d.id === desktopId)?.processes.some((p) => p.id === host) ? host : null;
  }

  /**
   * A browser page or viewer opened beside a pane that is a tab group joins it as a tab, in front, rather than
   * splitting it: the pane already shows its views one at a time. Beside a plain pane it is a pane, as always.
   */
  function joinTabGroup(desktopId: string, beside: string, processId: string): boolean {
    const type = desktops.find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId)?.type;
    if (type !== 'browser' && type !== 'viewer') return false;
    if (!paneTabs.hasTabs(desktopId, beside)) return false;
    paneTabs.fold(desktopId, beside, processId, { select: true });
    return true;
  }

  // --- Immutable update helpers ---

  function updateDesktop(id: string, updater: (d: Desktop) => Desktop) {
    desktops = desktops.map((d) => (d.id === id ? updater(d) : d));
  }

  function updateProcess(desktopId: string, processId: string, updater: (p: DesktopProcess) => DesktopProcess) {
    updateDesktop(desktopId, (d) => ({
      ...d,
      processes: d.processes.map((p) => (p.id === processId ? updater(p) : p))
    }));
  }

  /**
   * Removes a process. Removing the FOREGROUND one hands the foreground on: to the pane that takes
   * its space when it was a pane on screen (desktop-panes `heirOfProcess`), so the layout stays as
   * it was less that pane; else to the fallback restore uses (fallbackForegroundProcessId — a
   * PowerShell process first): a desktop left with processes but no foreground silently drops every
   * command typed into it. Closing a focused page pane used to hand the front to a shell outside
   * the layout, which hid the whole layout and showed that shell alone.
   */
  function removeProcess(desktopId: string, processId: string) {
    let fallback: string | null = null;
    const heir = panes.heirOfProcess(desktopId, processId);
    // First, so the pages folded into it are candidates for the front it leaves.
    paneTabs.processLeft(desktopId, processId);
    updateDesktop(desktopId, (d) => {
      const processes = d.processes.filter((p) => p.id !== processId);
      if (d.foregroundProcessId !== processId) return { ...d, processes };
      fallback = heir && processes.some((p) => p.id === heir) ? heir : fallbackForegroundProcessId(processes, dockedOn(desktopId));
      return { ...d, processes, foregroundProcessId: fallback };
    });
    panes.forgetProcess(desktopId, processId);
    retireProcessRuntime(processId);
    sessions.forgetProcess(processId);
    sendLayoutCommand('desktop:removeProcess', { processId });
    // The backend picks its own fallback on removal (the first process); tell it ours.
    if (fallback) send('desktop:setForeground', { desktopId, processId: fallback });
  }

  /**
   * An extra shell folded into the desktop's CLI (docs/features/cli.md, Decision 7): its row is now the CLI's machine
   * shell on its owner's daemon (desktop:foldIntoCli), so here it stops being a tab — locally, nothing is sent and
   * nothing stops — and its executions join the CLI's list, marked with its machine and as `order approximate`.
   * Its session manager keeps running; the console store holds it from now on.
   */
  function foldShellIntoCli(desktopId: string, shellId: string, cliId: string, hostKey: string) {
    const moved = processStates.get(shellId)?.executions ?? [];
    updateProcessStateFn(cliId, (s) => {
      const have = new Set(s.executions.map((e) => e.id));
      for (const e of moved) if (!have.has(e.id)) s.executions.push({ ...e, hostKey, orderApproximate: true });
    });
    // Output still arriving for its running commands now lands in the CLI's list.
    for (const e of moved) runtime.bind(e.id, cliId);
    updateDesktop(desktopId, (d) => {
      const processes = d.processes.filter((p) => p.id !== shellId);
      return { ...d, processes, foregroundProcessId: d.foregroundProcessId === shellId ? cliId : d.foregroundProcessId };
    });
    panes.forgetProcess(desktopId, shellId);
    paneTabs.processLeft(desktopId, shellId);
    // Its command input is gone, and nothing draws its files any more.
    terminalFiles.ended(shellId);
  }

  /**
   * Forgets everything the page holds for a process that is gone: every execution's runtime state
   * (process-runtime.ts — routes, live terminal bindings, spawns in flight, retry requests, held
   * frames) and its transcript. Never kills: the paths that mean to end its work (killProcess,
   * shutdown) do that first.
   */
  function retireProcessRuntime(processId: string) {
    const transcript = processStates.get(processId)?.executions.map((e) => e.id) ?? [];
    runtime.retireProcess(processId, transcript);
    processStates.delete(processId);
    restoreStatus.clearVerifyFailureOf(processId);
    terminalFiles.ended(processId);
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
      // Where the name came from; omitted (an older process) leaves what the row holds.
      nameSource: p.nameSource,
      // Where it was last seen working; omitted leaves what the row holds.
      ...(p.lastPlace ? { place: placeJson(p.lastPlace) } : {})
    };
  }

  /**
   * Records which daemon process a desktop-level PTY tile runs under, so a reload can verify it
   * against the daemon (desktop-restore.ts) instead of keeping it as an inert tile forever.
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
    // (desktop-restore.ts verifyDesktopPty), so that key is known too.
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
      processes: [...d.processes, process],
      foregroundProcessId: process.id
    }));
    if (!processStates.has(process.id)) processStates.set(process.id, createDefaultTabState());
    sessions.noteCreatedThisPage(process.id);
    sendLayoutCommand('desktop:addProcess', { desktopId, process: backendProcessPayload(process) });
  }

  /**
   * Moves a process to another open desktop with its terminal still running (tmux break-pane /
   * join-pane). Its pane leaves the old layout; the backend's AddProcess moves the row.
   */
  function moveProcessToDesktop(processId: string, toDesktopId: string): boolean {
    const owner = membership.ownerOf(processId);
    if (!owner || owner.detached || owner.desktopId === toDesktopId) return false;
    if (!desktops.some((d) => d.id === toDesktopId)) return false;
    const process = owner.process;
    panes.forgetProcess(owner.desktopId, processId);
    paneTabs.processLeft(owner.desktopId, processId);
    let fallback: string | null = null;
    updateDesktop(owner.desktopId, (d) => {
      const processes = d.processes.filter((p) => p.id !== processId);
      if (d.foregroundProcessId !== processId) return { ...d, processes };
      fallback = fallbackForegroundProcessId(processes, dockedOn(owner.desktopId));
      return { ...d, processes, foregroundProcessId: fallback };
    });
    updateDesktop(toDesktopId, (d) => ({
      ...d, processes: [...d.processes, process], foregroundProcessId: d.foregroundProcessId ?? process.id
    }));
    sendLayoutCommand('desktop:addProcess', { desktopId: toDesktopId, process: backendProcessPayload(process) });
    if (fallback) send('desktop:setForeground', { desktopId: owner.desktopId, processId: fallback });
    // A docked process stays docked where it goes, as its row does: shown as a pane here, it was docked
    // again by the next reload, and an undock after the move had nothing to undo and told no one.
    if (dockStore.isDocked(owner.desktopId, processId)) dockStore.applyPlacement(toDesktopId, processId, 'drawer');
    // The add records what arrives as the target's front. What was in front there stays, unless it is on
    // the dock and this is not.
    const front = desktops.find((d) => d.id === toDesktopId)?.foregroundProcessId;
    if (front && front !== processId) send('desktop:setForeground', { desktopId: toDesktopId, processId: front });
    keepFrontOffDock(toDesktopId);
    return true;
  }

  /** Sets a desktop's foreground process (optimistic local + backend command). */
  function setForeground(desktopId: string, processId: string | null) {
    // Foregrounding a pane of the layout keeps the layout (desktop-panes.ts): it is drawn while the
    // foreground is one of its panes, so no swap is needed.
    updateDesktop(desktopId, (d) => ({ ...d, foregroundProcessId: processId }));
    if (processId) send('desktop:setForeground', { desktopId, processId });
  }

  /**
   * Applies an in-place updater to a process's tab state, copy-on-write: only the objects on the
   * path to a write are copied, so an exec event touching one block no longer deep-clones every
   * execution and output of the tab (it used to `$state.snapshot` the lot), and every block the
   * update did not touch keeps its identity — and with it, its rendered state.
   */
  function updateProcessStateFn(processId: string, updater: (state: TabState) => void) {
    const current = processStates.get(processId);
    if (!current) return;
    const updated = produce(current, updater);
    if (updated === current) return;
    const next = new Map(processStates);
    next.set(processId, updated);
    processStates = next;
  }

  /** Which desktop owns a process — a tab, or one detached in this page (desktop-membership.ts). */
  const membership = createDesktopMembership(() => desktops);

  function appendOutputToExecution(processId: string, executionId: string, items: TerminalOutput[]) {
    const current = processStates.get(processId);
    if (!current) return;
    const exec = current.executions.find((e) => e.id === executionId);
    if (!exec) return;

    // Unread is a TAB badge: output for a detached desktop has no tab to light.
    const owner = membership.ownerOf(processId);
    const ownerDesktopId = owner && !owner.detached ? owner.desktopId : undefined;
    if (ownerDesktopId && ownerDesktopId !== activeDesktopId) {
      const prev = desktopUnreadCounts.get(ownerDesktopId) ?? 0;
      const n = new Map(desktopUnreadCounts);
      n.set(ownerDesktopId, prev + items.length);
      desktopUnreadCounts = n;
    }

    // Bounded by count and by size (execution-output-cap.ts): one huge record keeps its tail.
    const newOutputs = appendCappedOutputs(exec.outputs, items);

    const newExec = { ...exec, outputs: newOutputs };
    const newExecs = current.executions.map((e) => (e.id === executionId ? newExec : e));
    const updated: TabState = { ...current, executions: newExecs };
    const nextStates = new Map(processStates);
    nextStates.set(processId, updated);
    processStates = nextStates;
  }

  function findProcessBySessionId(sessionId: string): { desktopId: string; processId: string } | undefined {
    for (const desktop of desktops) {
      const proc = desktop.processes.find((p) => p.sessionId === sessionId);
      if (proc) return { desktopId: desktop.id, processId: proc.id };
    }
    return undefined;
  }

  function findProcessBySessionManagerId(sessionManagerId: string): { desktopId: string; processId: string } | undefined {
    for (const desktop of desktops) {
      const proc = desktop.processes.find((p) => p.sessionManagerId === sessionManagerId);
      if (proc) return { desktopId: desktop.id, processId: proc.id };
    }
    return undefined;
  }

  /**
   * A daemon process wherever it is: a tile (on a tab or a detached desktop), or the live terminal
   * of a running block, which belongs to the process that holds the block.
   */
  function findDaemonProcessOwner(daemonProcessId: string):
    { desktopId: string; processId: string; detached: boolean; label: string; executionId?: string } | undefined {
    if (!daemonProcessId) return undefined;
    const tile = membership.find((p) => (p.daemonProcessId ?? p.id) === daemonProcessId);
    if (tile) return { desktopId: tile.desktopId, processId: tile.process.id, detached: tile.detached, label: tile.process.name };
    for (const [processId, state] of processStates) {
      const block = state.executions.find((e) => !e.endTime && (runtime.liveSession(e.id) === daemonProcessId
        || e.outputs.some((o) => o.type === 'pty' && o.attachSessionId === daemonProcessId)));
      if (!block) continue;
      const owner = membership.ownerOf(processId);
      if (!owner) return undefined;
      return { desktopId: owner.desktopId, processId, detached: owner.detached, label: block.command || 'A terminal', executionId: block.id };
    }
    return undefined;
  }

  /**
   * The daemon processes one pane shows: a tile's own terminal, and the live terminals of the blocks
   * running in it (a program run from the command bar). The reverse of `findDaemonProcessOwner`, for
   * the look the page reports (process-look.svelte.ts).
   */
  function daemonProcessesInPane(desktopId: string, processId: string): string[] {
    const desktop = desktops.find((d) => d.id === desktopId);
    const tile = desktop?.processes.find((p) => p.id === processId);
    if (!tile) return [];
    const out = new Set<string>();
    if (tile.daemonProcessId) out.add(tile.daemonProcessId);
    for (const e of processStates.get(processId)?.executions ?? []) {
      if (e.endTime) continue;
      const live = runtime.liveSession(e.id);
      if (live) out.add(live);
      for (const o of e.outputs) if (o.type === 'pty' && o.attachSessionId) out.add(o.attachSessionId);
    }
    return [...out];
  }

  /**
   * Where a daemon process is showing in this page right now — its tile (a desktop process), or
   * the block whose live terminal it is — on an open desktop. Undefined when nothing on the page
   * shows it. A task's "Open worker" goes here (tasks.svelte.ts `workerKey`).
   */
  function locateDaemonProcessPane(daemonProcessId: string):
    { desktopId: string; processId: string; executionId?: string } | undefined {
    const found = findDaemonProcessOwner(daemonProcessId);
    if (!found || found.detached) return undefined;
    return { desktopId: found.desktopId, processId: found.processId, executionId: found.executionId };
  }

  /** The DETACHED desktop holding a daemon process, when one does: reattaching it is how to see the process. */
  function detachedDesktopShowing(daemonProcessId: string): { desktopId: string; name: string } | undefined {
    const found = findDaemonProcessOwner(daemonProcessId);
    const entry = found?.detached ? detachedDesktops.find((d) => d.id === found.desktopId) : undefined;
    return entry ? { desktopId: entry.id, name: entry.name } : undefined;
  }

  /** The desktop, open or detached, that has the /claude chat on a daemon process. */
  function locateClaudeChat(daemonProcessId: string): { desktopId: string; processId: string; detached: boolean } | undefined {
    const found = membership.find((p) => p.type === 'agent' && p.agentKind === 'claude' && p.agentChatId === daemonProcessId);
    if (found) return { desktopId: found.desktopId, processId: found.process.id, detached: found.detached };
    const recorded = restore.detachedWithClaudeChat(daemonProcessId);
    return recorded && { ...recorded, detached: true };
  }

  /**
   * The open desktop showing a daemon process — as a tile, or as the live terminal of a block (a
   * program run from the command bar). Activity is reported by daemon process id; only this store
   * knows both places such a process can be on screen. Undefined for a detached desktop: it has no
   * tab to light.
   */
  function locateDaemonProcess(daemonProcessId: string): DaemonProcessLocation | undefined {
    const found = findDaemonProcessOwner(daemonProcessId);
    if (!found || found.detached) return undefined;
    const d = desktops.find((x) => x.id === found.desktopId);
    return { desktopId: found.desktopId, desktopName: d?.name, label: found.label };
  }

  const at = (owner: { desktopId: string; process?: { id: string }; processId?: string } | undefined) =>
    owner ? { desktopId: owner.desktopId, processId: owner.process?.id ?? owner.processId } : undefined;

  /**
   * The lookups `resolveNotificationTarget` runs on (notification-target.ts — the one resolution of
   * notification → desktop + pane). Backend `sourceId`s arrive from two id-spaces — a PTY session
   * id or a process id — so `findSource` checks both rather than making the caller guess.
   */
  const notificationTargetDeps: NotificationTargetDeps = {
    findProcess: (processId) => at(membership.ownerOf(processId)),
    findDaemonProcess: (id) => at(findDaemonProcessOwner(id)),
    findSessionManager: (smId) => (smId ? at(membership.find((p) => p.sessionManagerId === smId)) : undefined),
    findSource: (sourceId) =>
      at(membership.find((p) => p.sessionId === sourceId))
      ?? at(membership.ownerOf(sourceId))
      ?? at(findDaemonProcessOwner(sourceId)),
    desktop: (id) => {
      const tab = desktops.find((d) => d.id === id);
      if (tab) return { name: tab.name, detached: false };
      const away = detachedDesktops.find((d) => d.id === id);
      return away ? { name: away.name, detached: true } : undefined;
    }
  };

  /**
   * The session manager behind a source — a PTY session id, a desktop process id, or a daemon process
   * (tile or a block's live terminal) — i.e. the host its localhost addresses live on. A block's
   * terminal answers with the manager of the PowerShell process that holds it: the same host.
   */
  function sessionManagerOfSource(sourceId: string): string | undefined {
    if (!sourceId) return undefined;
    const direct = membership.find((p) => p.sessionId === sourceId) ?? membership.ownerOf(sourceId);
    if (direct?.process.sessionManagerId) return direct.process.sessionManagerId;
    const owner = findDaemonProcessOwner(sourceId);
    return owner ? membership.ownerOf(owner.processId)?.process.sessionManagerId : undefined;
  }

  function resolveNotificationTarget(n: FrontendNotification): NotificationTarget {
    return resolveTarget(n, notificationTargetDeps);
  }

  /**
   * Bring forward whatever raised a notification: switch to its desktop, and bring its process to
   * the front the way clicking its tab or dock card does. Takes a target resolved just now —
   * resolution happens when the action is shown, never when the notification was raised.
   */
  function focusNotificationTarget(target: Extract<NotificationTarget, { kind: 'focus' }>): void {
    if (!desktops.some((d) => d.id === target.desktopId)) return;
    core.setActiveDesktop(target.desktopId);
    if (target.processId) goToProcess(target.desktopId, target.processId);
  }

  /** The user goes to a process. A pane behind another one's zoom shows again, as in tmux, or they would see nothing. */
  function goToProcess(desktopId: string, processId: string): void {
    if (desktopId === activeDesktopId) core.stay();
    agentProcesses.dropRestoredFront(desktopId);
    // The stored layout, also while a process outside it is in front: its zoom comes back with it.
    const desktop = desktops.find((d) => d.id === desktopId);
    const layout = desktop ? panes.layoutOf(desktop) : null;
    const pane = foldHost(desktopId, processId) ?? processId;
    if (layout?.zoomed && layout.zoomed !== pane && hasPane(layout, pane)) panes.zoom(desktopId, layout.zoomed);
    proc.foregroundProcess(desktopId, processId);
  }

  /** The user goes to a terminal itself: its desktop, its process, and its own tab when its pane shows another one. */
  function goToTerminal(desktopId: string, processId: string): void {
    core.setActiveDesktop(desktopId);
    if (!foldHost(desktopId, processId)) paneTabs.select(desktopId, processId, CLI_TAB);
    goToProcess(desktopId, processId);
  }

  // --- Build shared context for sub-stores ---

  const ctx: DesktopContext = {
    persistDesktops: () => { /* late-bound below */ },
    // `restore` is created below from this context; the arrow defers the lookup to call time.
    rebindProcess: (processId, byUser) => restore.rebindProcess(processId, byUser),
    getDesktops: () => desktops,
    // The one place desktop membership changes, so the rail's graph is synced here (spec §2.5).
    setDesktops: (v) => { desktops = v; railSources.syncDesktops(v.map((d) => d.id)); },
    getActiveDesktopId: () => activeDesktopId,
    setActiveDesktopId: (v) => { activeDesktopId = v; },
    // Computed from the state directly rather than through the `$derived`s above. Same answer in
    // the browser; but the sub-stores' unit tests run against Svelte's server build, where a
    // `$derived` is evaluated once and never again, so an accessor built on one returns the
    // initial (empty) desktop forever there and the foreground-process paths become untestable.
    getActiveDesktop: () => currentDesktop(),
    getDetachedDesktops: () => detachedDesktops,
    setDetachedDesktops: (v) => { detachedDesktops = v; },
    updateDesktop,
    updateProcess,
    removeProcess,
    addProcess,
    setForeground,
    getProcessState: (id) => processStates.get(id),
    updateProcessState: updateProcessStateFn,
    initProcessState: (id) => {
      if (!processStates.has(id)) {
        processStates.set(id, createDefaultTabState());
      }
    },
    hasProcessStates: () => processStates.size > 0,
    processStateEntries: () => processStates.entries(),
    getDesktopUnreadCount: (id) => desktopUnreadCounts.get(id) ?? 0,
    clearDesktopUnread: (id) => clearDesktopUnread(id),
    incrementDesktopUnread: (id, count) => {
      const prev = desktopUnreadCounts.get(id) ?? 0;
      const n = new Map(desktopUnreadCounts);
      n.set(id, prev + count);
      desktopUnreadCounts = n;
    },
    getForegroundProcessId: () => currentDesktop()?.foregroundProcessId ?? null,
    shellAt: (proc) => consoleStore.shellAt(proc),
    shellRow: (processId) => consoleStore.shellRow(processId),
    getActiveSessionId: () => {
      const d = currentDesktop();
      return d?.processes.find((p) => p.id === d.foregroundProcessId)?.sessionId ?? null;
    },
    getExecutionProcess: (id) => runtime.processOf(id),
    setExecutionProcess: (execId, procId) => { runtime.bind(execId, procId); },
    deleteExecutionProcess: (id) => { runtime.unbind(id); },
    retireExecution: (id) => runtime.retireExecution(id),
    onRetireExecution: (hook) => runtime.onRetireExecution(hook),
    onRetireProcess: (hook) => runtime.onRetireProcess(hook),
    setPendingAgentRestore: (desktopId, restore) => {
      const existing = pendingAgentRestores.get(desktopId) ?? [];
      pendingAgentRestores = new Map(pendingAgentRestores).set(desktopId, [...existing, restore]);
    },
    takePendingAgentRestores: (desktopId) => {
      // The `get` is what subscribes the OverlayManager's effect to this map, so a restore that
      // arrives later still wakes it. The write clears the entry, so each chat reopens once.
      const restores = pendingAgentRestores.get(desktopId);
      if (restores) {
        const next = new Map(pendingAgentRestores);
        next.delete(desktopId);
        pendingAgentRestores = next;
      }
      return restores ?? [];
    },
    registerInlinePtyCorrelation: (id) => { inlinePtyCorrelations.add(id); },
    consumeInlinePtyCorrelation: (id) => {
      if (inlinePtyCorrelations.has(id)) {
        inlinePtyCorrelations.delete(id);
        return true;
      }
      return false;
    },
    getLiveInlinePtySession: (executionId) => runtime.liveSession(executionId),
    hasPendingInlineSpawn: (executionId) => pendingInlineSpawns.has(executionId),
    spawnInlineNow: (executionId, request) => spawnInlineNow(executionId, request),
    takeLiveInlinePtySession: (executionId) => runtime.takeLiveSession(executionId),
    ownerOf: membership.ownerOf,
    appendOutputToExecution,
    findProcessBySessionId,
    findProcessBySessionManagerId,
    // Lazy: `restore` is built below, after the sub-stores that need `ctx` first.
    renderReattachedDesktop: (id, reattached, opts) => {
      restore.renderRestoredLayout({ desktops: reattached }, { only: id, activate: opts?.activate });
      // A tab again (when it rendered): its processes are found among the tabs from now on.
      if (desktops.some((d) => d.id === id)) membership.forgetDetached(id);
    }
  };

  // --- Create sub-stores ---

  // Opening each PowerShell process's session, and applying THIS window's answers to it.
  const sessions = createProcessSessions({ ctx, rebindProcess: (id, byUser) => restore.rebindProcess(id, byUser) });
  const core = createDesktopCore(ctx);
  ctx.persistDesktops = core.persistDesktops;
  const exec = createExecutionActions(ctx, {
    // A clear only ever docks: nothing that follows from it may take another process off the dock.
    dockTerminal: (executionId) => dockStore.onlyDocking(() => ptyDock.dockTerminal(executionId).ok),
    machineShells: (processId) => consoleStore.machineShellsOf(processId)
  });
  // A new PTY tile's terminal is made by the same renderer restore uses — see createPtyProcess.
  const proc = createProcessState(ctx, {
    createDesktopPtyTerminal: exec.createDesktopPtyTerminal,
    splitWith,
    addPane: (desktopId, processId, targetId, opts) => panes.addPane(desktopId, processId, targetId, opts ?? { dir: 'h' }),
    isPane: (desktopId, processId) => {
      const d = desktops.find((x) => x.id === desktopId);
      return !!d && hasPane(panes.layoutOf(d), processId);
    },
    openSession: sessions.openSession,
    endInlinePtys: endProcessInlinePtys,
    connectStarted: (processId) => restore.connectStarted(processId),
    connectSettled: (processId, connected) => restore.connectSettled(processId, connected),
    closedWhileConnecting: (tile) => restore.closedWhileConnecting(tile),
    standingOf: (desktopId, processId) => restore.standingOf(desktopId, processId),
    dock: (desktopId, processId, opts) => dockStore.dock(desktopId, processId, opts),
    isDocked: (desktopId, processId) => dockStore.isDocked(desktopId, processId),
    undock: (desktopId, processId) => dockStore.undock(desktopId, processId),
    foldedHostOf: (desktopId, processId) => foldHost(desktopId, processId),
    // Not a pick: a script's focus comes this way too, and the user's own way here (goToProcess) says so itself.
    showFolded: (desktopId, host, processId) => paneTabs.select(desktopId, host, processTabKey(processId), false),
    joinTabs: (desktopId, beside, processId) => joinTabGroup(desktopId, beside, processId)
  });
  const hist = createHistoryStore(ctx);
  // Docking a terminal that runs inside a block (inline-pty-dock.ts).
  const ptyDock = createInlinePtyDock({
    ctx,
    createDesktopPtyTerminal: exec.createDesktopPtyTerminal,
    dock: (desktopId, processId) => dockStore.dock(desktopId, processId),
    isDocked: (desktopId, processId) => dockStore.isDocked(desktopId, processId),
    createPtyExecution: (ownerProcessId, command, opts) => exec.createPtyExecutionForProcess(ownerProcessId, command, opts),
    foreground: (desktopId, processId) => proc.foregroundProcess(desktopId, processId),
    resume: (daemonProcessId, sessionManagerId) => { void processSuspension.resume(daemonProcessId, sessionManagerId); },
    move: (processId, toDesktopId) => moveProcessToDesktop(processId, toDesktopId),
    retireInlineRecord: (sessionId) => {
      restore.dropInlinePty(sessionId);
      send('desktop:forgetAttachment', { id: sessionId });
    }
  });
  // Terminals an agent opened with the fake tmux (`tmux split-window`) shown as tiles (tmux-panes.ts).
  const tmuxPanes = createTmuxPanes({
    ctx,
    findDaemonProcessOwner,
    createDesktopPtyTerminal: exec.createDesktopPtyTerminal,
    adoptProcess: (processId, sessionManagerId, command) => processStore.adoptProcess(processId, sessionManagerId, command),
    // The user has just asked for this terminal, so its tile must not vanish without a word, as a reload's may.
    bringUp: (desktopId, tile) => {
      void restore.bringBackDesktopPty(desktopId, tile.id, () =>
        notificationStore.showToast(`Could not show “${tile.name}”`, 'It ended before it could be opened here.', 'warning'));
    },
    panes,
    createDesktop: (name, host, opts) => core.createDesktop(name, host, opts),
    moveProcess: moveProcessToDesktop,
    isDocked: (desktopId, processId) => dockStore.isDocked(desktopId, processId),
    undock: (desktopId, processId) => dockStore.undock(desktopId, processId),
    // A tile swapped in for a docked one stays docked; nobody asked to see the drawer.
    dock: (desktopId, processId) => dockStore.dock(desktopId, processId, { reveal: false }),
    windowFocused: () => typeof document === 'undefined' || document.hasFocus(),
    lightDesktop: (desktopId, reason) => attentionStore.request(desktopId, `tmux-window:${desktopId}`, reason, {
      durable: false, kind: 'finished', desktopName: desktops.find((d) => d.id === desktopId)?.name
    }),
    renameProcess: (desktopId, processId, name) => proc.renameProcess(desktopId, processId, name),
    daemonInstanceOf: (sessionManagerId) => sessionManagerStore.getSessionManager(sessionManagerId)?.daemonInstanceId,
    on,
    flush: () => flushSync()
  });
  // `pty:unverified` — freeze, never remove. Its own module rather than another block in
  // subscribeLifecycleEvents (`.claude/rules/god-objects`).
  const unverified = createPtyUnverified(ctx);
  // On the owner's CURRENT session manager. The one the loss was reported with is a manager the
  // tab has usually replaced by the time Restart is clicked — the daemon restarted, and the tab
  // reconnected under a new one (the backend retires the old) — so the restart was asked of a
  // manager that no longer exists.
  const restartInline = (ownerProcessId: string, rec: RestartRecord, sessionManagerId?: string, choice?: RestartChoice) =>
    // Said first: with no tab there is no session to ask what the line runs, and none to connect again.
    !membership.ownerOf(ownerProcessId) ? { ok: false as const, message: RESTART_OWNER_GONE } : restartInlinePty({
      rules: () => settingsStore.effectiveResumeRules,
      spawn: (owner, label, info) => exec.createPtyExecutionForProcess(owner, label, info),
      reconnect: (owner) => restore.rebindProcess(owner),
      cwd: { suggest: suggestRestartCwd }
    }, ownerProcessId, rec, membership.ownerOf(ownerProcessId)?.process.sessionManagerId ?? sessionManagerId, choice);
  // Resume (OSC 7577): the program's own command, as its daemon recorded it — same owner, same
  // current-manager rule as Restart.
  const resumeInline = (ownerProcessId: string, cmd: ResumeCommand, sessionManagerId?: string, continueOf?: string) =>
    resumeInlinePty({
      spawn: (owner, label, info) => exec.createPtyExecutionForProcess(owner, label, info)
    }, ownerProcessId, cmd, membership.ownerOf(ownerProcessId)?.process.sessionManagerId ?? sessionManagerId, continueOf);
  const restore = createDesktopRestore({
    ctx,
    exec,
    trackUntilFired,
    resumeRules: () => settingsStore.effectiveResumeRules,
    openSession: sessions.openSession,
    queueOverlayRestores: (desktopId, restores) => {
      pendingOverlayRestores = new Map(pendingOverlayRestores).set(desktopId, restores);
    },
    forgetAgentSession,
    forgetInlinePtySession,
    restartInlinePty: restartInline,
    resumeInlinePty: resumeInline,
    spawnInlineTerminal: (ownerProcessId, label, info) => exec.createPtyExecutionForProcess(ownerProcessId, label, info),
    restartCwd: { suggest: suggestRestartCwd },
    restorePaneLayout: (desktopId, payload) => panes.restore(desktopId, payload)
  });

  // --- Initialization: restore persisted desktops ---

  /**
   * Detaches a desktop: the tab goes, the work stays (see `core.closeDesktop`). What this page
   * still holds for it — process state, session managers, inline PTY bindings — is remembered
   * so a reattach in this page rebinds to it instead of bootstrapping a second copy on top.
   *
   * Its attention bookkeeping goes with the tab: a pending prompt on a desktop that is not a tab
   * could light nothing but the OS, and clearing is keyed on activating the tab it no longer has.
   * The chat raises it again the moment the desktop is back and still blocked.
   */
  function closeDesktop(id: string, closeSummary?: DesktopCloseSummary) {
    const desktop = desktops.find((d) => d.id === id);
    // What was running there, from the rail's children (B6a), whichever path closed it: the row,
    // a key, the menu or a window command. Computed before the desktop leaves the graph.
    const summary = closeSummary ?? (desktop ? railSources.closeSummaryOf(id) ?? undefined : undefined);
    rememberClosed(id, desktop);
    core.closeDesktop(id, summary);
    if (desktop) railSources.noteClosed({ id, name: desktop.name, summary: summary ?? null });
  }

  /** What a tab leaves behind when its desktop is detached, by this window or another one. */
  function rememberClosed(id: string, desktop: Desktop | undefined) {
    if (desktop) {
      // A reattach checks its tiles again; until then a report's Retry would find none of them.
      for (const p of desktop.processes) restoreStatus.clearVerifyFailureOf(p.id);
      restore.rememberDetached(desktop);
      membership.rememberDetached(desktop);
    }
    attentionStore.forgetDesktop(id);
    // Unread is a TAB badge, and the tab is gone; output while detached never counts (see
    // appendOutputToExecution). The dock and the split stay: they are how the desktop is shown,
    // and a reattach brings back the same processes under the same ids.
    clearDesktopUnread(id);
  }

  function clearDesktopUnread(id: string) {
    if (!desktopUnreadCounts.has(id)) return;
    const n = new Map(desktopUnreadCounts);
    n.delete(id);
    desktopUnreadCounts = n;
  }

  /** Forgets a desktop's split preference, in this page and in the browser profile. */
  function forgetSplitPref(desktopId: string) {
    try { localStorage.removeItem('beagle.split.' + desktopId); } catch { /* best effort */ }
  }

  /** What this page holds for a desktop that is gone, whichever window ended it. The tab itself is the caller's. */
  function forgetEndedDesktop(id: string, desktop: Desktop | undefined) {
    widgetPanelStore.closeDesktop(id);
    // A detached one's too: a page nobody can reach would stay open and watched.
    // Not one that was moved to another desktop since this one was closed: it runs on there.
    const elsewhere = new Set(desktops.filter((d) => d.id !== id).flatMap((d) => d.processes.map((p) => p.id)));
    const processIds = (desktop ? desktop.processes.map((p) => p.id) : membership.detachedProcessIds(id))
      .filter((pid) => !elsewhere.has(pid));
    browserPanelStore.closeDesktop(processIds);
    // Nothing on this desktop can wait on the user any more, so its attention bookkeeping goes
    // too — otherwise a pending prompt on a forgotten desktop keeps the taskbar flashing.
    attentionStore.forgetDesktop(id);
    // Everything else the page keyed by this desktop: its dock rail (persisted, so it used to be
    // written back on every save for a desktop that no longer exists), its tab badge, its split.
    dockStore.forgetDesktop(id);
    taskOrderStore.forgetDesktop(id);
    clearDesktopUnread(id);
    forgetSplitPref(id);
    // Its processes are gone, tab or detached: so is everything the page held for them. A shut
    // down desktop used to leave every process's transcript, routes and terminal bindings behind.
    for (const processId of processIds) retireProcessRuntime(processId);
    restore.forgetDesktop(id);
    taskStore.forgetDesktop(id);
    membership.forgetDetached(id);
  }

  /**
   * Ends everything a desktop is running, then forgets it. The irreversible counterpart to
   * detaching.
   *
   * The backend resolves persisted owners even after a reload. Keep both lists unchanged until
   * it confirms the stops and the layout deletion; a timeout is not proof that work has ended.
   *
   * `forget` is the user-confirmed escape from that safety, for exactly the records it names: an
   * unreachable host fails every retry after the full connect deadline. Asking, and saying why a
   * desktop was kept, are the caller's (`desktop-shutdowns.svelte.ts`).
   */
  async function shutdownDesktop(id: string, options: ShutdownOptions = {}): Promise<ShutdownResult> {
    const desktop = desktops.find((d) => d.id === id);
    const bindings = desktop
      ? desktop.processes.map((p) => ({ id: p.id, sessionId: p.sessionId, sessionManagerId: p.sessionManagerId }))
      : restore.shutdownBindings(id);
    const outcome = await tryRequest('desktop:shutdown', { id, bindings, ...options, originRequestId: ownEditId() });
    if (!outcome.ok) {
      const said = (outcome.error.payload ?? {}) as { code?: string; failures?: ShutdownFailure[] };
      return { ok: false, code: said.code ?? 'failed', message: outcome.error.message, failures: said.failures ?? [] };
    }
    forgetEndedDesktop(id, desktop);
    core.forgetDesktop(id);
    noteDesktopEdit({ kind: 'gone', id });
    return { ok: true };
  }

  /** Drops an agent chat's desktop linkage — it exited, was closed, or failed to reattach. */
  function forgetAgentSession(sessionId: string) {
    restore.dropAgent(sessionId);
    send('desktop:forgetAttachment', { id: sessionId });
  }

  // --- Inline PTY reattach across reloads ---

  /**
   * A PTY started from the command line renders inline inside an execution block, so
   * it is not a desktop process and the layout never recorded it. Tell the backend
   * which desktop owns the (server-side, tmux-model) session so a reload can reattach
   * rather than dropping the terminal.
   *
   * `sessionId` here is a `process:*` id — the session-manager process id-space, not
   * the `pty:*` one. `launch` is what the daemon says it started (`process:spawned`); absent for a
   * block that attached rather than spawned, and from a daemon that predates it.
   */
  function recordInlinePtySession(executionId: string, sessionId: string, launch?: SpawnedLaunch) {
    // Idempotent: the spawn-adoption path below and the component's own process:spawned handler
    // both report the same binding, and the backend needs to hear about it once.
    if (runtime.liveSession(executionId) === sessionId) return;
    // Addressed to the session manager the block spawned on (its pty output names it): the
    // process store may not know the process yet, and a kill without a manager id is routed to
    // the default session — possibly another host.
    const killSpawned = () => {
      let smId: string | undefined;
      for (const [, state] of processStates) {
        const pty = state.executions.find((e) => e.id === executionId)?.outputs.find((o) => o.type === 'pty');
        if (pty && pty.type === 'pty') { smId = pty.sessionManagerId; break; }
      }
      send('process:kill', smId ? { processId: sessionId, sessionManagerId: smId } : { processId: sessionId });
    };
    // The user dismissed this block before its spawn was answered: the process that just came up
    // belongs to nothing on screen, so it is ended rather than recorded and left running unseen.
    if (exec.isDismissed(executionId)) {
      killSpawned();
      return;
    }
    // Registered before the ownership checks below: even an execution the layout cannot
    // attribute has a process that must be re-attached on remount and ended on clear.
    runtime.setLiveSession(executionId, sessionId);
    // A task's worker is found again by this process id after a reload, not by its block id.
    taskStore.workerBound(executionId, sessionId);
    // Stopped while the spawn was out (Stop waits on it rather than calling it unreachable): end
    // the process the moment it is ours. Its exit then closes the block like any stopped terminal.
    for (const [, state] of processStates) {
      const e = state.executions.find((x) => x.id === executionId);
      if (e && e.stopRequested && !e.endTime) { killSpawned(); break; }
    }

    const processId = ctx.getExecutionProcess(executionId);
    if (!processId) return;
    // The block addresses its process through the manager that answered the spawn, not the one it
    // asked. They differ when a restart was asked of a manager the backend has since retired (the
    // host's daemon was replaced, and the tab reconnected under a new one): the block kept the old
    // id, and its next mount attached through it — routed to nothing, "Process … not found" — while
    // the dock card, which reads the process's current manager, attached fine.
    const answeredBy = launch?.sessionManagerId;
    if (answeredBy) {
      const stale = ctx.getProcessState(processId)?.executions.find((e) => e.id === executionId)
        ?.outputs.some((o) => o.type === 'pty' && o.sessionManagerId !== answeredBy);
      if (stale) {
        ctx.updateProcessState(processId, (s) => {
          for (const o of s.executions.find((e) => e.id === executionId)?.outputs ?? []) {
            if (o.type === 'pty') o.sessionManagerId = answeredBy;
          }
        });
      }
    }
    // Tab OR detached: a spawn answered after the user detached the desktop still belongs to it.
    // A tab-only lookup skipped the record, and a reload then spawned the terminal again.
    const ownership = membership.ownerOf(processId);
    if (!ownership) return;
    const desktopId = ownership.desktopId;
    const owner = ownership.process;
    // The turn moves under `pty:<id>`; a terminal that was never a pending command gets one here.
    const turnBlock = ctx.getProcessState(processId)?.executions.find((e) => e.id === executionId);
    turnIndex.bound(executionId, sessionId, launch, {
      processId, desktopId, command: turnBlock?.command ?? launch?.command ?? '',
      startedAt: turnBlock?.startTime.getTime()
    });

    // A terminal rendered inside a desktop-level PTY tile IS that tile's PTY (restore reattaches
    // it there; a restart respawns it there). Its linkage belongs on the desktop process record,
    // not in a second attachment row that nothing restores — an attachment owned by a PTY tile is
    // never claimed, because only PowerShell processes run the inline-PTY verification.
    //
    // The block is stamped with the process it now runs, exactly as a block restore made to
    // attach is. A spawn block otherwise carried no attachSessionId, so the next verify of this
    // tile (a reconnect's rebind, or a reload) did not recognise it as the process's terminal and
    // appended a second block whose `process:attach` took the pipe. InlinePtyTerminal reads the
    // prop only on mount, so stamping a mounted block does not re-attach it.
    if (owner?.type === 'pty') {
      ctx.updateProcessState(processId, (s) => {
        const pty = s.executions.find((e) => e.id === executionId)?.outputs.find((o) => o.type === 'pty');
        if (pty && pty.type === 'pty' && pty.attachSessionId !== sessionId) pty.attachSessionId = sessionId;
        // Where it started, for the block's header. `cwd` is otherwise only a spawn REQUEST (absent
        // for every typed line); InlinePtyTerminal reads it on mount only, so stamping is inert.
        if (pty && pty.type === 'pty' && launch?.cwd && !pty.cwd) pty.cwd = launch.cwd;
      });
      bindDesktopPtyDaemon(processId, sessionId, launch?.sessionManagerId, launch?.cwd, launch?.repo);
      return;
    }

    const execution = ctx.getProcessState(processId)?.executions.find((e) => e.id === executionId);

    // Stamp the daemon that owns this session. Restore compares it against the daemon it then
    // reaches; without it, a restart is indistinguishable from the process having exited, and the
    // record gets deleted (see reattachPtySessions).
    const ownerSmId = owner?.sessionManagerId;
    const daemonInstanceId = ownerSmId
      ? sessionManagerStore.getSessionManager(ownerSmId)?.daemonInstanceId
      : undefined;

    // What was actually spawned — an alias's expansion, not the typed text — so a restart runs a
    // program the host has (see inline-pty-restart). A block that attached rather than spawned
    // names no program; it keeps what the record already held.
    const ptyOut = execution?.outputs.find((o) => o.type === 'pty');
    const recorded = restore.recordedPty(sessionId);

    // What ran and where, recorded so a restart after the daemon went away runs the same program in
    // the same directory (see utils/process-resume). The daemon's own answer when it gave one — it
    // spawned, so it knows; nothing here has to guess. Otherwise (an attach, or an older daemon):
    // the block's own launch, else what the record already held, else the session's directory now,
    // which for a fresh spawn is where it started.
    const cwd = launch?.cwd
      || (ptyOut && ptyOut.type === 'pty' ? ptyOut.cwd : undefined)
      || recorded?.cwd
      || (ownerSmId ? sessionManagerStore.getCwd(ownerSmId) || undefined : undefined);
    const argv = launch?.command
      ? [launch.command, ...(launch.args ?? [])]
      : ptyOut && ptyOut.type === 'pty' && ptyOut.command
        ? [ptyOut.command, ...ptyOut.args]
        : recorded?.argv ?? undefined;

    // The block's header says where the terminal runs (ExecutionBlock); the spawn request named no
    // directory for a typed line, so the answer is stamped on now.
    // With the repository the daemon read there, which a docked tile carries as its `startRepo`.
    const repo = launch?.repo;
    if (ptyOut && ptyOut.type === 'pty' && ((cwd && !ptyOut.cwd) || (repo && !ptyOut.repo))) {
      ctx.updateProcessState(processId, (s) => {
        const pty = s.executions.find((e) => e.id === executionId)?.outputs.find((o) => o.type === 'pty');
        if (pty && pty.type === 'pty' && cwd && !pty.cwd) pty.cwd = cwd;
        if (pty && pty.type === 'pty' && repo && !pty.repo) pty.repo = repo;
      });
    }

    sendLayoutCommand('desktop:recordAttachment', {
      desktopId,
      id: sessionId,
      kind: 'pty',
      ownerProcessId: processId,
      command: execution?.command ?? '',
      sourceKind: owner?.source?.kind,
      sourceUri: owner?.source?.uri,
      daemonInstanceId,
      ...(cwd || argv ? { payload: { ...(cwd ? { cwd } : {}), ...(argv ? { argv } : {}) } } : {})
    });
    restore.noteInlinePty(desktopId, {
      sessionId,
      command: execution?.command ?? '',
      ownerProcessId: processId,
      daemonInstanceId,
      cwd,
      argv
    });
  }

  /**
   * Inline PTY spawns still in flight, execution id → the spawn's correlation id.
   *
   * The spawn is a component's act, but the component can be unmounted before the reply lands
   * (a desktop switch during spawn latency). Its `process:spawned` listener dies with it, and a
   * replacement mounted for the same execution would spawn AGAIN — the first process then runs
   * unseen, with nothing holding its id to kill it. So the store, which outlives the component,
   * carries the pending spawn: a remount adopts it instead of spawning, and the store binds the
   * process to the execution itself when the reply arrives, mounted component or not.
   */
  const pendingInlineSpawns = new Map<string, string>();
  /** The silence deadline of each pending inline spawn, by execution id. */
  const inlineSpawnDeadlines = new Map<string, () => void>();
  /**
   * Spawns this page gave up on, correlation id → execution id. A reply that still lands for one
   * is a process nothing on screen holds, so it is killed rather than bound. Bounded: only the
   * most recent are kept, which is all a late reply can belong to.
   */
  const abandonedInlineSpawns = new Map<string, string>();
  const ABANDONED_INLINE_SPAWNS_MAX = 64;
  /** Mounted terminals waiting on a spawn, told when the store ends it. */
  const inlineSpawnFailureListeners = new Map<string, Set<(message: string) => void>>();
  /** Mounted terminals waiting on a spawn, told the correlation id the store resent it under. */
  const inlineSpawnResendListeners = new Map<string, Set<(correlationId: string) => void>>();
  /**
   * What each pending inline spawn asked for, so a spawn the daemon refused because it no longer
   * knows the session manager can be sent again after the rebind — once (`retried`).
   */
  const inlineSpawnRequests = new Map<string, InlineSpawnRequest & { retried: boolean }>();

  /**
   * Silence budget for an inline spawn. `rpc:progress` heartbeats restart it, so a slow spawn (a
   * cold session resolving its command) is never mistaken for a dead one.
   */
  const INLINE_SPAWN_SILENCE_MS = 30_000;

  /** The program an inline spawn names, for saying what did not start. */
  function inlineSpawnProgram(executionId: string): string {
    const command = inlineSpawnRequests.get(executionId)?.command;
    return command?.split(/[\\/]/).pop()?.replace(/\.(exe|cmd|bat)$/i, '') || 'the program';
  }

  /**
   * @param request What was spawned. Given, a refusal coded `session-manager-gone` is recovered
   *   (see {@link respawnAfterSessionManagerGone}); without it there is nothing to resend.
   */
  function registerInlineSpawn(executionId: string, correlationId: string, request?: InlineSpawnRequest) {
    const previous = inlineSpawnRequests.get(executionId);
    clearInlineSpawn(executionId);
    pendingInlineSpawns.set(executionId, correlationId);
    // A re-registration for the same block (the resend) keeps its retry spent.
    if (request) inlineSpawnRequests.set(executionId, { ...request, retried: previous?.retried ?? false });
    inlineSpawnDeadlines.set(executionId, silenceDeadline(correlationId, INLINE_SPAWN_SILENCE_MS, () =>
      failInlineSpawn(executionId, 'The terminal did not start — the backend stopped answering the spawn.')));
  }

  /** See DesktopContext.spawnInlineNow. A block that already has a spawn pending or a process bound is left alone. */
  function spawnInlineNow(executionId: string,
    request: { sessionManagerId: string; command: string; args: string[]; cwd?: string; continueOf: string }) {
    if (pendingInlineSpawns.has(executionId) || runtime.liveSession(executionId) !== undefined) return;
    const spawn: InlineSpawnRequest = {
      command: request.command, args: request.args, cols: UNMEASURED_SPAWN.cols, rows: UNMEASURED_SPAWN.rows,
      ...(request.cwd ? { cwd: request.cwd } : {}), continueOf: request.continueOf
    };
    const correlationId = processStore.spawnProcess(request.sessionManagerId, spawn.command, spawn.cols, spawn.rows,
      spawn.args, true, spawn.cwd, undefined, inlineSpawnPlacement(executionId), spawn.continueOf, undefined, undefined, undefined,
      tileStartOf(executionId));
    registerInlineSpawn(executionId, correlationId, spawn);
  }

  function getPendingInlineSpawn(executionId: string): string | undefined {
    return pendingInlineSpawns.get(executionId);
  }

  /** Forgets a pending spawn and its deadline. */
  function clearInlineSpawn(executionId: string) {
    pendingInlineSpawns.delete(executionId);
    inlineSpawnRequests.delete(executionId);
    inlineSpawnDeadlines.get(executionId)?.();
    inlineSpawnDeadlines.delete(executionId);
  }

  /**
   * Gives up on a pending spawn: forgets it, and remembers its correlation id (bounded) so a reply
   * that still lands is killed instead of bound. False when nothing was pending for the block.
   */
  function abandonInlineSpawn(executionId: string): boolean {
    const correlationId = pendingInlineSpawns.get(executionId);
    if (correlationId === undefined) return false;
    clearInlineSpawn(executionId);
    abandonedInlineSpawns.set(correlationId, executionId);
    if (abandonedInlineSpawns.size > ABANDONED_INLINE_SPAWNS_MAX) {
      abandonedInlineSpawns.delete(abandonedInlineSpawns.keys().next().value!);
    }
    return true;
  }

  /**
   * Ends a pending inline spawn that will never be answered — the link dropped, or the backend
   * went silent. The block ends with the error ON it (so a remount shows the failure instead of
   * reusing a dead request or spawning again), its Stop goes straight to Dismiss, and a mounted
   * terminal is told so it stops waiting.
   */
  function failInlineSpawn(executionId: string, message: string, cancelled = false, startAgain?: { respawnId?: string; remoteCompile?: true }) {
    if (!abandonInlineSpawn(executionId)) return;

    const processId = ctx.getExecutionProcess(executionId);
    if (processId) {
      updateProcessStateFn(processId, (s) => {
        const e = s.executions.find((x) => x.id === executionId);
        if (!e || e.endTime) return;
        // A spawn the user cancelled (its agent-slot wait) is not a fault: a note, and an ending
        // they caused, so nothing is filed to come back to.
        // A cancelled agent-slot wait carries the id the daemon kept its request under: "Start again".
        e.outputs = [...e.outputs, cancelled
          ? { type: 'info', message, ...(startAgain ? { startAgain } : {}) }
          : { type: 'error', message },
          // A tile can be started again whatever went wrong: if it did start after all, the daemon gives that process.
          ...(!cancelled && tileStartOf(executionId) ? [{ type: 'info' as const, message: 'Not started in this window.', startAgain: {} }] : [])];
        endExecution(e, { exit: -1, reason: cancelled ? 'stopped' : 'failed-start' });
      });
    }
    for (const listener of [...(inlineSpawnFailureListeners.get(executionId) ?? [])]) listener(message);
    flushSync();
  }

  function listen<T>(listeners: Map<string, Set<(value: T) => void>>, executionId: string,
    listener: (value: T) => void): () => void {
    let set = listeners.get(executionId);
    if (!set) listeners.set(executionId, set = new Set());
    set.add(listener);
    return () => {
      set!.delete(listener);
      if (set!.size === 0 && listeners.get(executionId) === set) listeners.delete(executionId);
    };
  }

  /** A mounted terminal's subscription to its spawn being ended by the store. */
  function onInlineSpawnFailed(executionId: string, listener: (message: string) => void): () => void {
    return listen(inlineSpawnFailureListeners, executionId, listener);
  }

  /**
   * A mounted terminal's subscription to its spawn being sent again under a new correlation id
   * (after a `session-manager-gone` refusal) — the id its `process:spawned` will now carry.
   */
  function onInlineSpawnResent(executionId: string, listener: (correlationId: string) => void): () => void {
    return listen(inlineSpawnResendListeners, executionId, listener);
  }

  /**
   * The daemon refused the spawn because it no longer knows the session manager: it restarted
   * while this page stayed up. Nothing was started, so resending is safe — once, exactly as
   * `sm:exec`'s retry (execution-actions `retryAfterSessionManagerGone`): rebind the owning
   * process under its own key, then spawn again under the new id with a fresh correlation id. A
   * second refusal, a failed rebind, or nothing to resend ends the block with the refusal.
   *
   * The spawn stays pending through the rebind, so a dropped link still ends it; its silence
   * deadline is paused, because the rebind is a connect with its own deadline (a cold remote one
   * runs well past 30s) and its heartbeats carry the connect's id, not the spawn's. The resend is
   * registered afresh, so it has the full deadline again. A block the user stopped, dismissed or
   * cleared while the rebind was out is not spawned again behind their back.
   */
  function respawnAfterSessionManagerGone(executionId: string, refusal: string) {
    const refused = pendingInlineSpawns.get(executionId);
    const request = inlineSpawnRequests.get(executionId);
    const processId = ctx.getExecutionProcess(executionId);
    if (refused === undefined || !request || request.retried || !processId || !ctx.rebindProcess) {
      failInlineSpawn(executionId, refusal);
      return;
    }
    request.retried = true;
    inlineSpawnDeadlines.get(executionId)?.();
    inlineSpawnDeadlines.delete(executionId);

    void ctx.rebindProcess(processId).then((sessionManagerId) => {
      // Ended while the rebind was out (link dropped, page cleaned up): nothing left to resend.
      if (pendingInlineSpawns.get(executionId) !== refused) return;
      const block = ctx.getProcessState(processId)?.executions.find((e) => e.id === executionId);
      if (exec.isDismissed(executionId) || !block || block.endTime) {
        failInlineSpawn(executionId, refusal);
        return;
      }
      if (block.stopRequested) {
        failInlineSpawn(executionId, 'The terminal was stopped before it started.');
        return;
      }
      if (!sessionManagerId) {
        failInlineSpawn(executionId, refusal);
        return;
      }
      // The block names its process's manager (kill, input and restore address it by that), so
      // it moves to the new one before the spawn goes out.
      updateProcessStateFn(processId, (s) => {
        const e = s.executions.find((x) => x.id === executionId);
        if (!e) return;
        e.sessionManagerId = sessionManagerId;
        for (const o of e.outputs) if (o.type === 'pty') o.sessionManagerId = sessionManagerId;
      });
      const correlationId = processStore.spawnProcess(
        sessionManagerId, request.command, request.cols, request.rows, request.args, true, request.cwd, request.respawnOf,
        inlineSpawnPlacement(executionId), request.continueOf, undefined, request.cwdOf, undefined, tileStartOf(executionId));
      registerInlineSpawn(executionId, correlationId, request);
      for (const listener of [...(inlineSpawnResendListeners.get(executionId) ?? [])]) listener(correlationId);
      flushSync();
    });
  }

  /**
   * A tile whose command did run, on a server that has stopped since: it is brought back as any tile a restart cut off
   * (the daemon's verdict, a tombstone, Restart), not started by this window and not called finished.
   */
  function bringBackLostTile(executionId: string, daemonProcessId: string, daemonInstanceId: string): boolean {
    const tileId = tileStartOf(executionId)?.startOf;
    const owner = tileId ? membership.ownerOf(tileId) : undefined;
    if (!tileId || !owner) return false;
    const sessionKey = owner.process.sessionKey ?? tileId;
    const bind = (p: DesktopProcess) => ({ ...p, daemonProcessId, daemonInstanceId, sessionKey });
    // A detached desktop's tile is verified when it is reattached.
    if (owner.detached) membership.updateDetached(owner.desktopId, tileId, bind);
    else updateProcess(owner.desktopId, tileId, bind);
    send('desktop:updateProcess', { processId: tileId, daemonProcessId, daemonInstanceId, sessionKey });
    exec.removeExecutions(tileId, (e) => e.id !== executionId);
    if (!owner.detached) void restore.bringBackDesktopPty(owner.desktopId, tileId);
    return true;
  }

  /** A tile whose spawn was answered after its block gave up on it: a block on that process takes the failed one's place. */
  function showLateTile(executionId: string, p: { processId: string; sessionManagerId?: string; command?: string; args?: string[]; cwd?: string;
    ended?: { lostWith?: string | null } }): boolean {
    const tileId = tileStartOf(executionId)?.startOf;
    const tile = tileId && membership.ownerOf(tileId)?.process;
    const sessionManagerId = p.sessionManagerId ?? (tile ? tile.sessionManagerId : undefined);
    if (!tile || !sessionManagerId) return false;
    if (p.ended?.lostWith) return bringBackLostTile(executionId, p.processId, p.ended.lostWith);
    if (p.ended) return true;
    processStore.adoptProcess(p.processId, sessionManagerId, p.command ?? tile.command ?? '');
    const shown = exec.createDesktopPtyTerminal(tile.id, { command: tile.command, args: tile.args }, { sessionManagerId, attachSessionId: p.processId });
    if (!shown) return false;
    recordInlinePtySession(shown, p.processId, spawnedLaunch(p));
    exec.removeExecutions(tile.id, (e) => e.id !== executionId);
    flushSync();
    return true;
  }

  /** The tile a block's spawn starts (execution-actions createDesktopPtyTerminal); undefined for a block in a shell's console. */
  function tileStartOf(executionId: string): TileStart | undefined {
    const processId = ctx.getExecutionProcess(executionId);
    const pty = processId && ctx.getProcessState(processId)?.executions.find((e) => e.id === executionId)?.outputs.find((o) => o.type === 'pty');
    return pty && pty.type === 'pty' && pty.tileStart ? { ...pty.tileStart } : undefined;
  }

  /**
   * Where an inline terminal block lives, for its spawn: the desktop, the console process that holds it, and the block.
   * Only for a block in a shell's console — a desktop-level PTY tile is brought back by its own restore.
   */
  function inlineSpawnPlacement(executionId: string): SpawnPlacement | undefined {
    const ownerProcessId = ctx.getExecutionProcess(executionId);
    if (!ownerProcessId) return undefined;
    const owner = membership.ownerOf(ownerProcessId);
    if (!owner || owner.process.type === 'pty') return undefined;
    return { desktopId: owner.desktopId, ownerProcessId, executionId };
  }

  /** The note a held terminal carries once the server update's Continue has started it. */
  function noteHeldStarted(executionId: string): boolean {
    const processId = ctx.getExecutionProcess(executionId);
    if (!processId) return false;
    let noted = false;
    updateProcessStateFn(processId, (s) => {
      const e = s.executions.find((x) => x.id === executionId);
      if (!e || e.outputs.some((o) => o.type === 'info' && o.message === HELD_STARTED_NOTE)) return;
      e.outputs = [...e.outputs, { type: 'info', message: HELD_STARTED_NOTE }];
      noted = true;
    });
    return noted;
  }

  /**
   * A held spawn started on the new server (Continue). The block that asked for it — still here — bound it from
   * `process:spawned`; a page that no longer has it (a reload while it was held) renders it in place now, the way restore
   * renders a terminal it did not spawn. Either way the block says it started after the update.
   */
  function adoptContinuedSpawn(p: {
    processId?: string; sessionManagerId?: string; ownerProcessId?: string; executionId?: string;
    command?: string; args?: string[]; cwd?: string;
  }): boolean {
    if (!p.processId || !p.ownerProcessId) return false;
    const own = processStore.getProcess(p.processId);
    if (own) {
      const executionId = p.executionId && ctx.getExecutionProcess(p.executionId) ? p.executionId : undefined;
      return executionId ? noteHeldStarted(executionId) : false;
    }
    if (!membership.ownerOf(p.ownerProcessId) || !p.sessionManagerId) return false;
    processStore.adoptProcess(p.processId, p.sessionManagerId, p.command ?? '');
    const executionId = exec.createPtyExecutionForProcess(p.ownerProcessId, p.command || '(continued)', {
      args: p.args ?? [],
      attachSessionId: p.processId,
      sessionManagerId: p.sessionManagerId,
      ...(p.cwd ? { cwd: p.cwd } : {})
    });
    return executionId ? noteHeldStarted(executionId) : false;
  }

  /**
   * "Start again" on a block whose agent-slot wait ended without starting: a fresh block under the
   * same owner, spawning the request the DAEMON kept (`respawnOf` — command, args, directory and
   * environment as first asked, never rebuilt from this page); the block's own command line only
   * labels it. It is an ordinary spawn, so it waits for a slot again. The ended block goes once the
   * new one is on screen. A daemon that no longer has the request answers `respawn-gone`, which the
   * new block shows.
   */
  function startAgainAfterSlotWait(executionId: string): { ok: boolean; message?: string } {
    const owner = ctx.getExecutionProcess(executionId);
    const block = owner ? ctx.getProcessState(owner)?.executions.find((e) => e.id === executionId) : undefined;
    if (!owner || !block) return { ok: false, message: 'Not started: the tab this terminal belonged to is no longer open.' };
    const note = block.outputs.find((o): o is Extract<typeof o, { type: 'info' }> => o.type === 'info' && !!o.startAgain);
    const pty = block.outputs.find((o): o is Extract<typeof o, { type: 'pty' }> => o.type === 'pty');
    if (!note?.startAgain) return { ok: false, message: 'Nothing to start again.' };
    const { replaces, launch } = note.startAgain;
    const held = membership.ownerOf(owner);
    const tile = replaces && held?.process.type === 'pty' ? held : undefined;
    const sessionManagerId = held?.process.sessionManagerId ?? pty?.sessionManagerId ?? block.sessionManagerId;
    const id = exec.createPtyExecutionForProcess(owner, block.command, {
      ...(pty?.command || !launch ? { command: pty?.command, args: pty?.args ?? [] } : { command: launch.command, args: launch.args ?? [] }),
      sessionManagerId,
      cwd: pty?.cwd ?? launch?.cwd ?? undefined,
      // What the process that never ran was to continue is taken by it: the daemon would answer with that one's end.
      ...(note.startAgain.respawnId ? { respawnOf: note.startAgain.respawnId }
        : { cwdOf: pty?.cwdOf, ...(replaces ? {} : { continueOf: pty?.continueOf }) }),
      ...(tile ? { tileStart: { startOf: tile.process.id, replaces } } : pty?.tileStart ? { tileStart: pty.tileStart } : {})
    });
    if (!id) return { ok: false, message: 'Not started: the tab this terminal belonged to is no longer open.' };
    if (tile) {
      updateProcess(tile.desktopId, owner, (p) => ({ ...p, state: 'running', exitCode: undefined, exitOutcome: undefined }));
      setForeground(tile.desktopId, owner);
    }
    exec.removeExecutions(owner, (e) => e.id !== executionId);
    flushSync();
    return { ok: true };
  }

  /** "Allow and start": saves the yes for the computer of the block's session, then starts again. Not saved: nothing starts. */
  async function allowRemoteCompileAndStart(executionId: string): Promise<{ ok: boolean; message?: string }> {
    const owner = ctx.getExecutionProcess(executionId);
    const block = owner ? ctx.getProcessState(owner)?.executions.find((e) => e.id === executionId) : undefined;
    const sessionManagerId = (owner && membership.ownerOf(owner)?.process.sessionManagerId) ?? block?.sessionManagerId;
    const saved = await tryRequest('process:allow-remote-compile', { sessionManagerId });
    return saved.ok ? startAgainAfterSlotWait(executionId) : { ok: false, message: saved.error.message };
  }

  /**
   * A block retired while its spawn was out (cleared, its process closed, its desktop shut down):
   * the spawn is abandoned, so the process it brings up is killed when its reply lands instead of
   * being bound to a block that no longer exists and left running unseen.
   */
  runtime.onRetireExecution((executionId) => {
    abandonInlineSpawn(executionId);
  });

  /** Binds a pending inline spawn to its process, or drops it when the spawn failed. */
  function subscribeInlineSpawnEvents(): (() => void)[] {
    return [
      ...inlineAttachFailure.subscribe(),
      // "Held in another window" ends when the daemon says it does (held-elsewhere-watch.ts).
      ...heldElsewhereWatch.subscribe(),
      // Ctrl+Z stopped a terminal program (Linux/WSL/SSH: the daemon's job-control parent). It holds
      // its terminal and does nothing, so it goes to the dock — promoted to a tile if it was a block
      // in a prompt's transcript — and the prompt is the user's again. Bringing it back is `fg`.
      processSuspension.subscribe({
        suspended: (processId) => {
          let docked = false;
          for (const { executionId } of openBlocksHolding(processId)) {
            docked = ptyDock.dockTerminal(executionId).ok || docked;
          }
          if (docked) flushSync();
        }
      }),
      // Nothing answers a spawn this page sent once the link is down: the backend that held the
      // request is gone. Waiting on it is what left a block "running" with nothing behind it.
      onConnectionChange((change) => {
        if (change.status !== 'disconnected') return;
        for (const executionId of [...pendingInlineSpawns.keys()]) {
          failInlineSpawn(executionId, 'The terminal did not start — the link to the backend dropped.');
        }
        exec.settleUnanswered();
      }),
      on<{ processId?: string; sessionManagerId?: string; ownerProcessId?: string; executionId?: string; command?: string; args?: string[]; cwd?: string }>('process:drainContinued', (payload) => {
        if (adoptContinuedSpawn(payload ?? {})) flushSync();
      }),
      on<{ correlationId?: string; processId: string; sessionManagerId?: string; command?: string; args?: string[]; cwd?: string;
        existing?: boolean; ended?: { exitCode?: number | null; lostWith?: string | null } }>('process:spawned', (payload) => {
        if (!payload.correlationId) return;
        const abandoned = abandonedInlineSpawns.get(payload.correlationId);
        if (abandoned !== undefined) {
          abandonedInlineSpawns.delete(payload.correlationId);
          // A tile that is still here started after all: it is shown, not killed. Another window may show it by now.
          if (showLateTile(abandoned, payload) || payload.existing) return;
          send('process:kill', payload.sessionManagerId
            ? { processId: payload.processId, sessionManagerId: payload.sessionManagerId }
            : { processId: payload.processId });
          return;
        }
        for (const [executionId, correlationId] of pendingInlineSpawns) {
          if (correlationId !== payload.correlationId) continue;
          clearInlineSpawn(executionId);
          if (payload.ended?.lostWith && bringBackLostTile(executionId, payload.processId, payload.ended.lostWith)) {
            flushSync();
            return;
          }
          // A desktop-level PTY tile's terminal is one of these blocks too (createPtyProcess →
          // createDesktopPtyTerminal), so this is also how a new tile learns its daemon process:
          // recordInlinePtySession binds it onto the tile's desktop process record.
          recordInlinePtySession(executionId, payload.processId, spawnedLaunch(payload));
          if (payload.ended) {
            const owner = ctx.getExecutionProcess(executionId);
            if (owner) updateProcessStateFn(owner, (s) => {
              const e = s.executions.find((x) => x.id === executionId);
              if (e) e.outputs = [...e.outputs, { type: 'info', message: ENDED_ELSEWHERE_NOTE }];
            });
            settleExitedInlinePty(payload.processId, payload.ended.exitCode ?? null);
          }
          flushSync();
          return;
        }
      }),
      // A process an inline block holds exited. Only a MOUNTED terminal used to hear this, so one
      // that exited while its block was unmounted (another foreground process, a desktop switch)
      // stayed live for good: the block never ended, its restore record was never forgotten, and
      // the remount sent `process:attach` to a dead process. The store outlives the component,
      // so the store ends the block. A mounted terminal then hears it too and finds it done.
      on<{ processId?: string; outcome?: unknown; failedStart?: string | null; launch?: FailedLaunch | null } & ExitReport>('process:exited', (payload) => {
        if (!payload.processId) return;
        const exitCode = reportedExitCode(payload);
        // How it ended, as the daemon classified it: failing tests are a verdict, never the terminal's failure.
        const outcome = parseRunOutcome(payload.outcome);
        // The turn ends by its work key: an inline block's and an adopted tile's by one line.
        turnIndex.finishedByWorkKey(ptyWorkKey(payload.processId),
          { exit: exitCode ?? undefined, reason: payload.failedStart ? 'failed-start' : 'pty-exit', outcome });
        if (settleExitedInlinePty(payload.processId, exitCode, outcome, payload.failedStart ? { message: payload.failedStart, launch: payload.launch ?? undefined } : undefined)) flushSync();
      }),
      // The daemon restarted under these processes: NOT an exit, so not the path above (which
      // forgets the layout record). See inline-pty-interruption.ts.
      on<ProcessInterruptedPayload>('process:interrupted', (payload) => {
        if (inlinePtyInterruption.handle(payload)) flushSync();
      }),
      // The backend told a host whose link came back that this window's previous connection there is
      // dead (EventBridge: client.supersede), and the host released what it held. A pane refused as
      // "held by another window" was refused by THAT connection — this window's own — so it is
      // reattached now, with no takeover to ask for (heldByOwnPreviousConnection).
      on<{ connectionKey?: string; clientIds?: string[] }>('connection:holderReleased', (payload) => {
        for (const sessionId of heldByOwnPreviousConnection(payload?.clientIds ?? [])) {
          // As a successful Take over does (a held-elsewhere report retires no record). If the
          // attach is refused again, the refusal reports afresh, naming whoever holds it now.
          interruptions.dismissSession(sessionId);
          reattachProcess(sessionId);
        }
        flushSync();
      }),
      // Terminals a crash left that the new server could not reach at first, and holds now: what Retry now does, done for
      // the user. Nobody is displaced (an attach without a takeover is refused when another window has it). One already
      // drawn as lost is live again too (recovered-terminals.ts).
      on<{ processIds?: string[] }>('process:recovered', (payload) => {
        for (const sessionId of payload?.processIds ?? []) {
          if (recoveredTerminals.recover(sessionId)) continue;
          const entry = interruptions.entryFor(sessionId);
          if (entry && entry.reason !== 'unverified') continue;
          if (entry?.retry) void entry.retry();
          else if (findDaemonProcessOwner(sessionId)) {
            interruptions.clearSession(sessionId);
            reattachProcess(sessionId);
          }
        }
        flushSync();
      }),
      // The backend retired a session manager because its daemon was REPLACED (SmConnectHandler.
      // RetireSuperseded). Every terminal this page still has under that id died with the daemon:
      // the same casualty `process:interrupted` reports, said once for the manager.
      on<{ sessionManagerId?: string; reason?: string; connectionKey?: string }>('sm:retired', (payload) => {
        if (!payload?.sessionManagerId || payload.reason !== DAEMON_RESTARTED_CODE) return;
        reportProcessesLostWithDaemon(processesUnder(payload.sessionManagerId), payload.connectionKey);
      }),
      on<{ correlationId?: string; code?: string; error?: string; respawnId?: string; why?: string }>('process:error', (payload) => {
        if (!payload.correlationId) return;
        for (const [executionId, correlationId] of [...pendingInlineSpawns]) {
          if (correlationId !== payload.correlationId) continue;
          // The store owns this refusal whatever the mounted terminal does (InlinePtyTerminal
          // leaves it alone), so the outcome never depends on which listener runs first.
          if (payload.code === SESSION_MANAGER_GONE) {
            respawnAfterSessionManagerGone(executionId, payload.error ?? 'Session manager not found');
          } else if (payload.code === SLOT_CANCELLED) {
            // The user cancelled its wait for an agent slot (fleet-allocation.md): nothing started.
            failInlineSpawn(executionId, slotCancelledNote(payload.why, inlineSpawnProgram(executionId)), true,
              typeof payload.respawnId === 'string' && payload.respawnId ? { respawnId: payload.respawnId } : undefined);
          } else if (payload.code === REMOTE_COMPILE) {
            // Nothing started: the block ends with the question, and its button is the yes. No answer is a no.
            failInlineSpawn(executionId, payload.error ?? 'A helper has to be compiled on the other computer first.', true, { remoteCompile: true });
          } else {
            // A refusal is the spawn's outcome: the block ends with it. Merely forgetting the
            // spawn left the block open with nothing pending, so its next mount (a tab switch)
            // spawned the same failing command again — on every switch.
            failInlineSpawn(executionId, payload.error ?? 'The terminal could not be started.');
          }
        }
      })
    ];
  }

  /**
   * Ends every still-open block bound to `sessionId` — by its live spawn, or by the process a
   * restore made it attach to — and forgets the session's restore record. True when it found one.
   */
  function settleExitedInlinePty(sessionId: string, exitCode: number | null, outcome?: RunOutcome, failedStart?: { message: string; launch?: FailedLaunch }): boolean {
    const held = openBlocksHolding(sessionId);
    const blocks = held.map((b) => b.executionId);
    const owners = new Set(held.map((b) => b.ownerId));
    const live = runtime.isLiveSession(sessionId);
    if (blocks.length === 0 && !live) {
      // A tile that draws no terminal: placed or restored, its host not connected through yet. Its row says "running" all
      // the same, and nothing else would ever tell it.
      const tiles = desktops.flatMap((d) => d.processes)
        .filter((p) => p.type === 'pty' && p.daemonProcessId === sessionId && p.state !== 'exited' && !holdsRunningTerminal(p.id));
      for (const tile of tiles) retireExitedTile(tile.id, exitCode, outcome);
      return tiles.length > 0;
    }
    // Its program never ran (the daemon says so, in words): the block ends as any failed start, and can ask again.
    if (failedStart) for (const { executionId, ownerId } of held) updateProcessStateFn(ownerId, (s) => {
      const e = s.executions.find((x) => x.id === executionId);
      if (e) e.outputs = [...e.outputs, { type: 'error', message: failedStart.message },
        { type: 'info', message: 'Not started.', startAgain: { replaces: sessionId, ...(failedStart.launch ? { launch: failedStart.launch } : {}) } }];
    });
    for (const executionId of blocks) exec.completePtyExecution(executionId, exitCode, failedStart ? 'failed-start' : 'pty-exit', outcome);
    forgetInlinePtySession(sessionId);
    // The tile is done only when nothing runs in it any more. A restart puts a new terminal in the
    // same tile, and the replaced process's exit can land after it: a server replace at startup
    // reattached each tile to its process on the old daemon, the replace killed those, and the
    // tiles restarted their `claude` — then the old exits marked all five tiles exited while their
    // new terminals ran. The dock still drew them; the Inbox, which skips an exited process,
    // listed none, until a reload rebuilt the state with no old daemon to report.
    for (const ownerId of owners) if (!holdsRunningTerminal(ownerId)) retireExitedTile(ownerId, exitCode, outcome);
    return true;
  }

  /** An open terminal block in this process: spawning, live, or attached — not ended, not a tombstone. */
  function holdsRunningTerminal(ownerId: string): boolean {
    const state = processStates.get(ownerId);
    return !!state?.executions.some((e) =>
      !e.endTime && !e.lostSessionId && e.outputs.some((o) => o.type === 'pty'));
  }

  /** Every still-open block bound to daemon process `sessionId`: by its live spawn, or by a restore's attach. */
  function openBlocksHolding(sessionId: string): { executionId: string; ownerId: string }[] {
    const held: { executionId: string; ownerId: string }[] = [];
    for (const [ownerId, state] of processStates) {
      for (const e of state.executions) {
        if (e.endTime || e.lostSessionId) continue;
        if (runtime.liveSession(e.id) === sessionId
            || e.outputs.some((o) => o.type === 'pty' && o.attachSessionId === sessionId)) {
          held.push({ executionId: e.id, ownerId });
        }
      }
    }
    return held;
  }

  /**
   * A tile is a process whose whole content is one terminal, so when that program exits the tile
   * is done: it is marked exited (kept, with its output) and, if it was in front, hands the front
   * to the desktop's next live process. A tile has no PowerShell session, so one left in front
   * after its program ended disabled the input on "Connecting..." for good — Ctrl+C out of a
   * tiled `claude` left nothing to type into. A block inside a PowerShell process is not a tile.
   */
  function retireExitedTile(processId: string, exitCode: number | null, outcome?: RunOutcome) {
    for (const d of desktops) {
      const p = d.processes.find((x) => x.id === processId);
      if (!p || p.type !== 'pty') continue;
      updateProcess(d.id, p.id, (pp) => ({ ...pp, state: 'exited', exitCode: exitCode ?? undefined, exitOutcome: outcome }));
      if (d.foregroundProcessId !== p.id) continue;
      let next = successorForegroundProcessId(d.processes, p.id, dockedOn(d.id));
      // Everything else is docked: an ended terminal takes no typing, so the shell is in front, docked or not.
      if (next === p.id) next = d.processes.find((x) => x.type === 'powershell' && x.state !== 'exited')?.id ?? next;
      if (next !== p.id) setForeground(d.id, next);
    }
  }

  /**
   * How an exited terminal tile would resume its conversation, when it can say exactly which one:
   * the resume line its program printed as it quit (exit-resume-hints), newest block first, else
   * its own argv when that already names the conversation (`claude --resume <id>`). Never a guess —
   * `claude --continue` takes the directory's newest conversation, which may be another tile's.
   * Null for a tile that is not exited, or a loss to a daemon restart (the pane marker's Restart).
   */
  function endedTileResume(desktopId: string, processId: string): { argv: string[]; cwd?: string } | null {
    const p = desktops.find((d) => d.id === desktopId)?.processes.find((x) => x.id === processId);
    if (!p || p.type !== 'pty' || p.state !== 'exited') return null;
    if (p.daemonProcessId && interruptions.reasonFor(p.daemonProcessId) === 'daemon-restarted') return null;
    const cwd = p.startCwd || undefined;
    const blocks = processStates.get(processId)?.executions ?? [];
    for (let i = blocks.length - 1; i >= 0; i--) {
      const hint = exitResumeHint(blocks[i].id);
      if (hint) return { argv: [...hint], ...(cwd ? { cwd } : {}) };
    }
    const own = tileArgv(p);
    const argv = own.command ? [own.command, ...own.args] : [];
    return argv.length > 0 && claudeSessionIdIn(argv) ? { argv, ...(cwd ? { cwd } : {}) } : null;
  }

  /**
   * Resume an exited tile in place: its conversation's command, in its directory, on its session
   * manager's host, as a new block in the same tile, brought to the front. False when it has no
   * resume (endedTileResume) or nowhere to run.
   */
  function resumeEndedTile(desktopId: string, processId: string): boolean {
    const plan = endedTileResume(desktopId, processId);
    const p = desktops.find((d) => d.id === desktopId)?.processes.find((x) => x.id === processId);
    if (!plan || !p?.sessionManagerId) return false;
    updateProcess(desktopId, processId, (pp) => ({ ...pp, state: 'running', exitCode: undefined, exitOutcome: undefined }));
    const executionId = exec.createDesktopPtyTerminal(
      processId,
      { command: plan.argv[0], args: plan.argv.slice(1) },
      { sessionManagerId: p.sessionManagerId, ...(plan.cwd ? { cwd: plan.cwd } : {}) });
    if (!executionId) {
      updateProcess(desktopId, processId, (pp) => ({ ...pp, state: 'exited', exitCode: p.exitCode, exitOutcome: p.exitOutcome }));
      return false;
    }
    setForeground(desktopId, processId);
    flushSync();
    return true;
  }

  const inlinePtyInterruption = createInlinePtyInterruption({
    processStates: () => processStates,
    liveSession: (executionId) => runtime.liveSession(executionId),
    // A daemon restart is a loss, not an exit.
    completePtyExecution: (executionId, exitCode) => exec.completePtyExecution(executionId, exitCode, 'lost'),
    dropFromReverify: (sessionId) => restore.dropInlinePty(sessionId),
    forgetRecord: (sessionId) => forgetInlinePtySession(sessionId),
    spawnInline: (ownerProcessId, commandLine, sessionManagerId, sessionId, choice, byItself) => {
      const rec = sessionId ? restore.recordedPty(sessionId) : undefined;
      return restartInline(ownerProcessId, { command: commandLine, argv: rec?.argv, cwd: rec?.cwd,
        ...(sessionId ? { continueOf: sessionId } : {}), ...(byItself ? { byItself } : {}) }, sessionManagerId, choice);
    },
    resumeInline: (ownerProcessId, cmd, sessionManagerId, sessionId) => resumeInline(ownerProcessId, cmd, sessionManagerId, sessionId),
    spawnTerminal: (ownerProcessId, label, info) => exec.createPtyExecutionForProcess(ownerProcessId, label, info),
    restartNeedsCwd: (sessionId, commandLine) => {
      const rec = restore.recordedPty(sessionId);
      return restartNeedsChoice(rec?.cwd, recordArgv({ command: commandLine, argv: rec?.argv }));
    },
    // The lost block lets go of its process WITHOUT a kill: the daemon's restart (or a replace's shutdown) already
    // ended it, and a process.kill is the user's end, which would forget its resume record and its layout row.
    removeBlock: (ownerProcessId, executionId) => {
      runtime.takeLiveSession(executionId);
      exec.removeExecutions(ownerProcessId, (e) => e.id !== executionId);
    }
  });

  const recoveredTerminals = createRecoveredTerminals({
    processStates: () => processStates,
    liveSession: (executionId) => runtime.liveSession(executionId),
    removeBlock: (ownerProcessId, executionId) => {
      runtime.takeLiveSession(executionId);
      exec.removeExecutions(ownerProcessId, (e) => e.id !== executionId);
    },
    revive: (sessionId) => processStore.reviveProcess(sessionId),
    verifyTile: (ownerProcessId, sessionId) => {
      const owner = membership.ownerOf(ownerProcessId);
      if (owner?.process.type !== 'pty' || owner.process.daemonProcessId !== sessionId) return false;
      // A detached desktop's is verified when the desktop is opened again.
      if (!owner.detached) void restore.verifyDesktopPty(owner.desktopId, ownerProcessId);
      return true;
    },
    attach: (ownerProcessId, sessionId, lost) => {
      const was = lost.outputs.find((o) => o.type === 'pty');
      const cwd = (was?.type === 'pty' ? was.cwd : undefined) ?? lost.renderState?.cwd;
      // Through the tab's session now: the one it was started under may be gone, and this one is on the same host.
      const owner = membership.ownerOf(ownerProcessId);
      const sessionManagerId = owner?.process.sessionManagerId
        || (was?.type === 'pty' ? was.sessionManagerId : lost.sessionManagerId)
        || processStore.getProcess(sessionId)?.sessionManagerId || '';
      processStore.adoptProcess(sessionId, sessionManagerId, lost.command);
      const executionId = exec.createPtyExecutionForProcess(ownerProcessId, lost.command, {
        args: [], attachSessionId: sessionId, sessionManagerId, ...(cwd ? { cwd } : {})
      });
      if (!executionId || !owner) return;
      turnIndex.hydrate([{
        workKey: ptyWorkKey(sessionId), executionId, processId: ownerProcessId, desktopId: owner.desktopId,
        command: lost.command, startedAt: Date.now(), pty: true
      }]);
      // A later reconnect verifies it again, as it did before the loss was reported. Its saved record was never removed.
      restore.noteInlinePty(owner.desktopId, {
        sessionId, command: lost.command, ownerProcessId, cwd,
        daemonInstanceId: sessionManagerStore.getSessionManager(sessionManagerId)?.daemonInstanceId,
        argv: was?.type === 'pty' && was.command ? [was.command, ...was.args] : undefined
      });
    }
  });

  /**
   * The terminals this page shows under `sessionManagerId` that have not been proven alive under
   * another manager since: the process store's bindings, plus blocks naming it whose process the
   * store does not know. A process the store has REBOUND (a re-verify found it alive elsewhere) is
   * not this manager's any more and is left alone.
   */
  function processesUnder(sessionManagerId: string): string[] {
    const ids = new Set(processStore.getProcessesForSessionManager(sessionManagerId)
      .filter((p) => p.state !== 'exited')
      .map((p) => p.id));
    for (const [, state] of processStates) {
      for (const e of state.executions) {
        if (e.endTime || e.lostSessionId) continue;
        for (const o of e.outputs) {
          if (o.type !== 'pty' || !o.attachSessionId || o.sessionManagerId !== sessionManagerId) continue;
          const bound = processStore.getProcess(o.attachSessionId)?.sessionManagerId;
          if (!bound || bound === sessionManagerId) ids.add(o.attachSessionId);
        }
      }
    }
    return [...ids];
  }

  /**
   * Terminals whose daemon was replaced under them — announced for their manager (`sm:retired`) or
   * learned from a refused write or attach (`daemon-restarted`). A restart is not an exit: the
   * process store stops routing to them, and each block becomes its own tombstone with Restart, the
   * record kept (inline-pty-interruption.ts — the same path `process:interrupted` takes). With the
   * host, the casualty joins the host's restart notice, and a replacement the user asked for
   * restarts them at once.
   */
  function reportProcessesLostWithDaemon(processIds: string[], connectionKey?: string): boolean {
    const ids = processIds.filter((id) => !!id);
    if (ids.length === 0) return false;
    processStore.interruptProcesses(ids);
    for (const id of ids) terminalFiles.ended(id);
    const changed = inlinePtyInterruption.handle({ reason: DAEMON_RESTARTED_CODE, processIds: ids, connectionKey });
    flushSync();
    return changed;
  }

  /**
   * The daemon's word on who holds each terminal a `held-elsewhere` card stands for (held-elsewhere-watch.ts):
   * held here, released, another holder, or over. A release reattaches the pane that shows it, exactly as
   * `connection:holderReleased` does; a terminal this page does not show as a pane (a `/claude` chat's pipe,
   * whose attach replays from the top and belongs to its panel) only loses its card.
   */
  const heldElsewhereWatch = createHeldElsewhereWatch({
    standing: () => interruptions.heldElsewhere(),
    clear: (sessionId) => {
      interruptions.dismissSession(sessionId);
      flushSync();
    },
    released: (sessionId) => {
      interruptions.dismissSession(sessionId);
      if (findDaemonProcessOwner(sessionId)) reattachProcess(sessionId);
      flushSync();
    },
    retarget: (sessionId, holderClientId) => {
      interruptions.setHolder(sessionId, holderClientId);
      flushSync();
    },
    listActivity: (sessionManagerId) =>
      tryRequest<{ processes?: HolderFact[] }>('process:listActivity', sessionManagerId ? { sessionManagerId } : {}),
    on: (type, fn) => on<HolderFact>(type, fn),
    setInterval: (fn, ms) => setInterval(fn, ms),
    clearInterval: (handle) => clearInterval(handle as ReturnType<typeof setInterval>)
  });

  /** The sessions standing as `held-elsewhere` whose holder is one of `clientIds`. */
  function heldByOwnPreviousConnection(clientIds: string[]): string[] {
    if (clientIds.length === 0) return [];
    const released = new Set(clientIds);
    return interruptions.interruptions
      .filter((i) => i.reason === 'held-elsewhere' && !!i.holderClientId && released.has(i.holderClientId))
      .flatMap((i) => i.sessionIds);
  }

  /**
   * Attaches a process again: the mounted block resets its terminal and attaches under the process's
   * current manager (pty-reattach.ts); with no block mounted, the store attaches and the next mount paints.
   */
  function reattachProcess(processId: string) {
    ptyReattach.expect([processId]);
    if (!ptyReattach.request(processId)) processStore.attachProcess(processId);
  }

  // An attach that failed without proving the process gone (inline-attach-failure.ts).
  const inlineAttachFailure = createInlineAttachFailure({
    ownerOf: (executionId) => ctx.getExecutionProcess(executionId) ?? undefined,
    sessionManagerOf: (processId) => processStore.getProcess(processId)?.sessionManagerId,
    reattach: (processId) => reattachProcess(processId),
    endBlock: (executionId) => exec.completePtyExecution(executionId, null, 'lost'),
    forgetRecord: (processId) => forgetInlinePtySession(processId)
  });

  /**
   * Adds a tile for a PTY the backend created that no pending tile was waiting for — an
   * uncorrelated `pty:created`, or the attach dialog handing over its own correlated reply.
   */
  function adoptCreatedPty(payload: PtyCreatedPayload): string | null {
    const targetDesktopId = payload.desktopId || activeDesktopId;
    if (!targetDesktopId || !payload.sessionId) return null;
    const processId = crypto.randomUUID();
    const process: DesktopProcess = {
      id: processId, sessionId: payload.sessionId, type: 'pty',
      name: payload.name || payload.command, command: payload.command,
      state: 'running',
      source: {
        kind: payload.transport === 'ssh' ? 'ssh' :
               payload.transport === 'wsl' ? 'wsl' :
               payload.transport === 'workspace' ? 'workspace' : 'local',
        hostname: payload.host !== 'local' ? payload.host : undefined,
        cwd: payload.cwd
      },
      startedAt: new Date().toISOString(), pid: payload.pid
    };
    addProcess(targetDesktopId, process);
    // Called from a WS handler or an awaited reply, both outside a Svelte event (flush-sync rule).
    flushSync();
    return processId;
  }

  /** See ProcessStateDeps.endInlinePtys. */
  function endProcessInlinePtys(processId: string, opts: { spawnsOnly?: boolean } = {}) {
    const state = processStates.get(processId);
    if (!state) return;
    for (const e of state.executions) {
      if (pendingInlineSpawns.has(e.id)) {
        failInlineSpawn(e.id, 'The terminal was closed with its process before it started.');
      }
      if (!opts.spawnsOnly) exec.endInlinePty(e.id);
    }
  }

  /** Drops a recorded inline PTY session once it exits, is killed, or fails to reattach. */
  function forgetInlinePtySession(sessionId: string) {
    runtime.dropLiveSession(sessionId);
    restore.dropInlinePty(sessionId);
    send('desktop:forgetAttachment', forgetPayload(sessionId));
  }

  function initializeDesktops(_options: { restore?: boolean } = {}): (() => void)[] {
    // Thin renderer: never invent a desktop locally. The backend LayoutService
    // owns desktop existence and guarantees >= 1 desktop; we render whatever it
    // sends. This avoids the frontend/backend desktop-id divergence and the reload
    // snapshot-clobber race that the old optimistic-local approach suffered.
    // No flushSync: this runs synchronously from initialize() in App.svelte's onMount, not a
    // WS on() handler — Svelte flushes lifecycle-driven state itself.
    desktops = [];
    railSources.syncDesktops([]);
    activeDesktopId = null;

    // The sequence itself — adopt session managers, then request the layout as a CORRELATED
    // request with a deadline, retries and a retry surface — lives in desktop-restore.ts with
    // the rest of the pipeline (`.claude/rules/god-objects.md`). It also subscribes the
    // reconnect handling, because coming back is the same act as arriving.
    //
    // A desktop brought back from the Detached list arrives as the REPLY to this window's
    // `desktop:reattach` (see core.reattachDesktop → ctx.renderReattachedDesktop), matched on
    // its correlation id — and the boot layout is matched the same way now, so a second window
    // no longer re-runs this window's bootstrap and takes its PTYs over.
    return restore.startBootstrap();
  }

  // --- Event subscriptions for session/connection/PTY lifecycle ---

  function subscribeLifecycleEvents(): (() => void)[] {
    const unsubs: (() => void)[] = [];

    unsubs.push(
      on<{ host: string; stage: string; message: string }>('workspace:progress', (payload) => {
        // EVERY tab waiting on this host, not the first one found. The progress is the shared
        // connection bootstrap — one SSH handshake and one server deploy that all tabs on the
        // host are waiting behind — so showing it on an arbitrary one of them left the others
        // sitting on a bare "Connecting..." for the same work. That was invisible while tabs
        // shared a session and there was only ever one; now that each tab has its own, several
        // can wait on one bootstrap.
        for (const desktop of desktops) {
          const pending = desktop.processes.filter((p) => {
            if (p.type !== 'powershell' || p.state !== 'running' || p.sessionId) return false;
            const sm = p.sessionManagerId ? sessionManagerStore.getSessionManager(p.sessionManagerId) : undefined;
            return sm && sm.connectionKind !== 'local' && sm.connectionUri === payload.host;
          });
          if (pending.length > 0) {
            flushSync(() => {
              for (const proc of pending) {
                updateProcess(desktop.id, proc.id, (p) => ({ ...p, connectionStatus: payload.message }));
              }
            });
          }
        }
      })
    );

    unsubs.push(
      on<{ desktopId: string; name: string; args?: string }>('slash:unknown', (payload) => {
        const argsPart = payload.args ? ` ${payload.args}` : '';
        // Outcome, not Decide: the user typed something that did nothing, and the fix is to
        // type something else. Nothing is waiting on them.
        notificationStore.showToast(
          'Unknown command',
          `/${payload.name}${argsPart} — no handler registered`,
          'warning',
          { demand: 'Outcome', origin: { desktopId: payload.desktopId } }
        );
      })
    );

    unsubs.push(
      on<{ sessionId: string }>('session:closed', (payload) => {
        for (const desktop of desktops) {
          const p = desktop.processes.find((p) => p.sessionId === payload.sessionId);
          if (p) {
            // flushSync: removes a closed session from a WS handler — paint now.
            flushSync(() => {
              removeProcess(desktop.id, p.id);
            });
            core.persistDesktops();
            return;
          }
        }
      })
    );

    unsubs.push(
      on<{ connectionKey: string; state: string }>('connection:stateChanged', (payload) => {
        if (payload.state === 'disconnected' || payload.state === 'failed') {
          flushSync(() => {
            for (const desktop of desktops) {
              for (const p of desktop.processes) {
                // An agent process is a chat's view; its chat reports its own link.
                if (!isViewProcess(p) && p.state !== 'exited' && processConnectionKey(p) === payload.connectionKey) {
                  updateProcess(desktop.id, p.id, (pp) => ({ ...pp, state: 'detached' }));
                }
              }
            }
          });
        }
      })
    );

    unsubs.push(
      on<{
        connectionKey: string;
        alive: { sessionId: string; host: string; type: string }[];
        lost: string[];
        exited: { sessionId: string; exitCode: number | null; type: string }[];
        // Deliberately not acted on here: a daemon restart is a casualty the reconnect's rebind
        // re-establishes (and restore reports), and an unverified session is left exactly as it is.
        // Only `lost` / `exited` are proven ends (SessionReconciler on the backend).
        restarted?: string[];
        unverified?: string[];
      }>('session:reconciled', (payload) => {
        const { connectionKey, alive, lost, exited } = payload;

        flushSync(() => {
          for (const entry of alive) {
            for (const desktop of desktops) {
              const p = desktop.processes.find((p) => p.sessionId === entry.sessionId);
              if (p && p.state === 'detached') {
                updateProcess(desktop.id, p.id, (pp) => ({ ...pp, state: 'running' }));
              }
            }
          }
          for (const sessionId of lost) {
            for (const desktop of desktops) {
              const p = desktop.processes.find((p) => p.sessionId === sessionId);
              if (p) updateProcess(desktop.id, p.id, (pp) => ({ ...pp, state: 'exited' }));
            }
          }
          for (const entry of exited) {
            for (const desktop of desktops) {
              const p = desktop.processes.find((p) => p.sessionId === entry.sessionId);
              if (p) updateProcess(desktop.id, p.id, (pp) => ({ ...pp, state: 'exited', exitCode: entry.exitCode ?? undefined }));
            }
          }
        });

        const hostname = hostLabelOf(connectionKey);

        // Coalesced across hosts, each host a line: starting the app (or an upgrade) reconnects
        // six machines at once, and that is ONE event to the user however many it is to us.
        // Ungrouped it buried what they had actually done under six announcements; grouped by a
        // bare count it named only the last host.
        // Not for a host being upgraded live with nothing cut off: that reconnect is the upgrade, and its badge's
        // status is all it says (live-upgrade store).
        if (alive.length > 0 && !liveUpgradeStore.statusOf(connectionKey)) {
          notificationStore.showToast(
            'Reconnected',
            `Reconnected to ${hostname} \u2014 ${alive.length} ${alive.length === 1 ? 'session' : 'sessions'} restored`,
            'success',
            { demand: 'Outcome', groupKey: 'reconnect:restored', summarize: summarizeReconnected,
              member: { id: connectionKey, label: hostname, count: alive.length } }
          );
        }
        const lostAndExited = lost.length + exited.length;
        if (lostAndExited > 0) {
          // A lost session is not merely news: the user has to decide whether to restart that
          // work or let it go, so it stays until they say otherwise — and each host's loss is a
          // failure line of its own. Grouped separately from the successes: mixing them would
          // let a count of restorations hide a loss.
          notificationStore.showToast(
            'Session lost',
            `${lostAndExited} ${lostAndExited === 1 ? 'session' : 'sessions'} lost on ${hostname}`,
            'warning',
            { demand: 'Decide', groupKey: 'reconnect:lost', summarize: summarizeLost,
              member: { id: connectionKey, label: hostname, count: lostAndExited, failed: true } }
          );
        }
      })
    );

    unsubs.push(
      on<PtyCreatedPayload>('pty:created', (payload) => {
        if (payload.correlationId && ctx.consumeInlinePtyCorrelation(payload.correlationId)) return;

        if (payload.error) {
          // PtyEventCoordinator.cs:143 sends this with neither correlationId nor desktopId when
          // the PTY exited before its session finished creating. Previously this fell straight
          // into the success path below and bound a dead session to whatever pending PTY it
          // found first — including one on an unrelated desktop. Only bind the failure to a
          // pending PTY when it is the SOLE candidate; otherwise there is nothing safe to guess.
          const pendingCandidates: { desktopId: string; processId: string }[] = [];
          for (const desktop of desktops) {
            for (const p of desktop.processes) {
              if (p.type === 'pty' && p.state === 'running' && !p.sessionId && !p.daemonProcessId) {
                pendingCandidates.push({ desktopId: desktop.id, processId: p.id });
              }
            }
          }
          if (pendingCandidates.length === 1) {
            const { desktopId, processId } = pendingCandidates[0];
            flushSync(() => {
              removeProcess(desktopId, processId);
            });
          } else if (pendingCandidates.length > 1) {
            console.warn(
              `[pty:created] error but ${pendingCandidates.length} pending PTYs exist and the ` +
              `event carries no correlationId/desktopId — leaving them in place: ${payload.error}`);
          }
          console.error(`[pty:created] ${payload.error}`);
          notificationStore.showToast(
            'Terminal failed to start',
            payload.error,
            'error',
            { demand: 'Outcome' }
          );
          return;
        }

        const targetDesktopId = payload.desktopId || activeDesktopId;

        // Bind to a pending PTY (created but awaiting its sessionId) ONLY within the desktop this
        // event targets. Scanning every desktop for "the first pending PTY" let a pty:created for
        // desktop B claim a pending process on desktop A, so two quick starts could swap sessionIds
        // — input/kill would then hit the wrong PTY.
        //
        // A correlationId is matched exactly or not at all. Falling back to "the first pending
        // PTY" when the id did NOT match re-created the same swap for two PTYs started on one
        // desktop: the reply for the second bound to the first. The guess is allowed only when
        // the reply carries no id, which is the one case where there is nothing to match on.
        const targetDesktop = targetDesktopId
          ? desktops.find((d) => d.id === targetDesktopId)
          : undefined;
        if (targetDesktop) {
          const pending = payload.correlationId
            ? targetDesktop.processes.find(
                (p) => p.type === 'pty' && p.state === 'running' && !p.sessionId && !p.daemonProcessId
                  && p.correlationId === payload.correlationId
              )
            : targetDesktop.processes.find(
                (p) => p.type === 'pty' && p.state === 'running' && !p.sessionId && !p.daemonProcessId
              );
          if (pending) {
            // flushSync: binds sessionId/pid to a pending PTY from a WS handler — paint now.
            flushSync(() => {
              updateProcess(targetDesktop.id, pending.id, (p) => ({
                ...p, sessionId: payload.sessionId, pid: payload.pid, name: payload.name || p.name
              }));
            });
            return;
          }
        }

        // A reply to a correlated request that no pending tile here claimed is another window's
        // (or this window's attach dialog's, which adopts its own reply). The reply is a
        // broadcast; adopting it from the bus added the same terminal as a tile in EVERY window.
        if (payload.correlationId) return;

        adoptCreatedPty(payload);
      })
    );

    unsubs.push(
      on<PtyExitedPayload>('pty:exited', (payload) => {
        for (const desktop of desktops) {
          const p = desktop.processes.find((p) => p.sessionId === payload.sessionId);
          if (p) {
            const desktopId = desktop.id;
            const processId = p.id;
            const remaining = desktop.processes.filter((pp) => pp.id !== processId);
            const fallbackId = (
              [...remaining].reverse().find((pp) => pp.type === 'powershell') ??
              remaining[remaining.length - 1]
            )?.id ?? null;
            queueMicrotask(() => {
              // flushSync: this runs in a microtask outside the WS handler's own synchronous
              // tick (and outside any Svelte-driven flush), so the $state writes inside
              // removeProcess/setForeground need their own explicit flush — see
              // .claude/rules/flush-sync.md.
              flushSync(() => {
                removeProcess(desktopId, processId);
                if (fallbackId) {
                  setForeground(desktopId, fallbackId);
                }
              });
              if (fallbackId) {
                const fallbackProc = desktop.processes.find((pp) => pp.id === fallbackId);
                if (fallbackProc?.sessionId) environmentStore.refresh(fallbackProc.sessionId);
              }
            });
            return;
          }
        }
      })
    );

    unsubs.push(
      on<PtyBackgroundedPayload>('pty:backgrounded', (payload) => {
        for (const desktop of desktops) {
          const p = desktop.processes.find((p) => p.sessionId === payload.sessionId);
          if (p) {
            // flushSync: backgrounds a PTY from a WS handler — paint now.
            flushSync(() => {
              updateProcess(desktop.id, p.id, (pp) => ({ ...pp, state: 'backgrounded' }));
              // Never an empty front: null left the input on "Connecting..." for good.
              const next = desktop.foregroundProcessId === p.id
                ? successorForegroundProcessId(desktop.processes, p.id, dockedOn(desktop.id))
                : null;
              if (next && next !== p.id) setForeground(desktop.id, next);
            });
            return;
          }
        }
      })
    );

    unsubs.push(
      on<PtyForegroundedPayload>('pty:foregrounded', (payload) => {
        for (const desktop of desktops) {
          const p = desktop.processes.find((p) => p.sessionId === payload.sessionId);
          if (p) {
            // flushSync: foregrounds a PTY (and backgrounds the prior fg) from a WS handler — paint now.
            flushSync(() => {
              if (desktop.foregroundProcessId && desktop.foregroundProcessId !== p.id) {
                const currentFg = desktop.processes.find((pp) => pp.id === desktop.foregroundProcessId);
                if (currentFg && currentFg.state === 'running') {
                  updateProcess(desktop.id, currentFg.id, (pp) => ({ ...pp, state: 'backgrounded' }));
                }
              }
              updateProcess(desktop.id, p.id, (pp) => ({ ...pp, state: 'running' }));
              setForeground(desktop.id, p.id);
            });
            if (p.sessionId) environmentStore.refresh(p.sessionId);
            return;
          }
        }
      })
    );

    return unsubs;
  }

  // --- Lifecycle ---

  function initialize(options: { restore?: boolean } = {}) {
    cleanup();
    // A read-only window into the active desktop for E2E specs that drive the backend socket
    // directly and must name the session manager the active tab is on (the drop-upload spec).
    // Getters only — nothing here mutates state — and the same precedent as `__beaglePerf`.
    if (typeof window !== 'undefined') {
      (window as unknown as { __beagleDesktop?: unknown }).__beagleDesktop = {
        get activeSessionManagerId() { return activeForegroundProc?.sessionManagerId; },
        get activeSessionId() { return activeSessionId; }
      };
    }
    const restoreUnsubs = initializeDesktops(options);
    unsubscribes.push(...restoreUnsubs);
    unsubscribes.push(...subscribeLifecycleEvents());
    unsubscribes.push(...sessions.subscribe());
    unsubscribes.push(...subscribeInlineSpawnEvents());
    unsubscribes.push(...tmuxPanes.subscribe());
    unsubscribes.push(...exec.subscribeTerminalEvents());
    unsubscribes.push(...hist.subscribeHistoryEvents());
    unsubscribes.push(...unverified.subscribe());
    // A browser panel is a `browser` process: the layout below is where panels are.
    unsubscribes.push(browserPanelStore.start({
      activeDesktop: () => activeDesktopId,
      desktopOf: (panelId) => desktops.find((d) => d.processes.some((p) => p.id === panelId))?.id ?? null,
      panelIdsOn: (desktopId) =>
        desktops.find((d) => d.id === desktopId)?.processes.filter((p) => p.type === 'browser').map((p) => p.id) ?? [],
      add: (desktopId, panel, opts) =>
        void proc.addBrowserProcess(desktopId, { id: panel.id, url: panel.url, name: panelLabel(panel.url, panel.title) }, opts),
      update: (panelId, change) => proc.updateBrowserProcess(panelId, change),
      remove: (panelId) => {
        const d = desktops.find((x) => x.processes.some((p) => p.id === panelId));
        if (d) proc.killProcess(d.id, panelId);
      },
      focus: (panelId) => {
        const d = desktops.find((x) => x.processes.some((p) => p.id === panelId));
        // Off the dock too, if it was there (foregroundProcess).
        if (d) proc.foregroundProcess(d.id, panelId);
      },
      tile: (panelId) => {
        const d = desktops.find((x) => x.processes.some((p) => p.id === panelId));
        if (d) tileProcess(d.id, panelId);
      },
      dock: (panelId) => {
        const d = desktops.find((x) => x.processes.some((p) => p.id === panelId));
        // A script's dock (bctl browser): the panel goes to the drawer, which stays as the user left it.
        if (d) proc.dockProcess(d.id, panelId, { reveal: false });
      }
    }));
    unsubscribes.push(dockStore.onPlacement(onPlacement));
  }

  function cleanup() {
    // Emptied first: a one-shot subscription takes itself off the list, which made a walk over it skip the next one.
    for (const unsub of unsubscribes.splice(0)) unsub();
    runtime.reset();
    turnIndex.reset();
    restoreResults.reset();
    exec.reset();
    sessions.reset();
    for (const executionId of [...pendingInlineSpawns.keys()]) clearInlineSpawn(executionId);
    abandonedInlineSpawns.clear();
    processStates = new Map();
    desktopUnreadCounts = new Map();
    desktops = [];
    railSources.syncDesktops([]);
    activeDesktopId = null;
    // Everything else this store remembers goes too. Leaving these behind meant a re-initialize
    // showed the OLD Detached entries beside an empty tab set, and any queued agent or overlay
    // restore was opened by the OverlayManager against whichever desktop id happened to reappear
    // — while its sweep reads "in neither list" as "shut down and kill the agents".
    detachedDesktops = [];
    pendingAgentRestores = new Map();
    pendingOverlayRestores = new Map();
    browserPanelStore.reset();
    restore.reset();
    membership.reset();
    unverified.reset();
    restoreStatus.reset();
  }

  /**
   * Re-runs a recognised check's recorded command (docs/features/checks.md) as a fresh block in the
   * terminal it ran in — the tab whose session manager the daemon recorded, else the one the run arrived
   * through, else the panel's owner — in its recorded directory, through the same spawn path a restart
   * uses. Nothing is re-decided here: the command line, argv and cwd are the daemon's record.
   */
  function rerunCheck(
    run: { command?: string | null; argv?: string[] | null; cwd?: string | null; sessionManagerId?: string | null; hostSessionManagerId?: string | null },
    fallbackOwnerProcessId?: string | null
  ): RestartResult | Promise<RestartResult> {
    const onHost = hostLinks.managerOn(hostKeyOfRoute(run.hostSessionManagerId) ?? '');
    const owner = (run.sessionManagerId && findProcessBySessionManagerId(run.sessionManagerId)?.processId)
      || (onHost && findProcessBySessionManagerId(onHost)?.processId)
      || fallbackOwnerProcessId;
    if (!owner) return { ok: false, message: RESTART_OWNER_GONE };
    if (!run.command && !(run.argv && run.argv.length)) return { ok: false, message: 'Nothing recorded to re-run.' };
    return restartInline(owner, {
      command: run.command ?? (run.argv ?? []).join(' '),
      argv: run.argv ?? undefined,
      cwd: run.cwd ?? undefined
    }, run.sessionManagerId ?? onHost);
  }

  return {
    rerunCheck,
    findProcessBySessionManagerId,
    rememberPlace,
    get desktops() { return desktops; },
    get activeDesktopId() { return activeDesktopId; },
    get activeDesktop() { return activeDesktop; },
    get activeSessionId() { return activeSessionId; },
    get activeForegroundProcess() { return activeForegroundProc; },
    get ptyProcesses() { return ptyProcesses; },
    get activePtyProcess() { return activePtyProcess; },
    /** What is in front — a session, a terminal tile, or nothing (placeholder.ts). */
    get foregroundKind() { return foregroundKind; },
    get activePtySessionId() { return activePtySessionId; },
    get backgroundedPtyProcesses() { return backgroundedPtyProcesses; },
    get detachedPtyProcesses() { return detachedPtyProcesses; },
    get executions() { return executions; },
    executionsForDesktop,
    renderableExecutionsForDesktop,
    /** Commands whose output was cleared from a desktop's front list, for recall (utils/console-clear.ts). */
    clearedCommandsForDesktop: (desktopId: string) => {
      const fg = desktops.find((d) => d.id === desktopId)?.foregroundProcessId;
      return (fg ? processStates.get(fg)?.clearedCommands : undefined) ?? [];
    },
    splitWith,
    tileProcess,
    foldShellIntoCli,
    /** Connects a process's session again (restore's own connect, once at a time): what `?auto-session` uses for the console. */
    rebindProcess: (processId: string, byUser?: boolean) => restore.rebindProcess(processId, byUser),
    focusSplitPane,
    closeSplit,
    splitPairFor,
    /**
     * Shows a running terminal no desktop shows as a tile on `desktopId` (tmux, `bctl desktop
     * place`). One a block already holds — a terminal put back into a main panel — is brought to the
     * front where it is: a tile for it as well would attach twice and take the block's stream.
     */
    adoptTerminal: (desktopId: string, pane: Parameters<typeof tmuxPanes.adopt>[1], source?: DesktopProcess['source']) => {
      const held = pane?.processId ? openBlocksHolding(pane.processId)[0] : undefined;
      const owner = held ? membership.ownerOf(held.ownerId) : undefined;
      if (owner) {
        proc.foregroundProcess(owner.desktopId, held!.ownerId);
        return true;
      }
      return tmuxPanes.adopt(desktopId, pane, source);
    },
    /**
     * Shows a running terminal no desktop shows in `desktopId`'s main panel — an inline block in the
     * transcript of a shell on the terminal's own session manager (the dock's Unplaced "Show"). False
     * when the desktop has no such shell; the caller then shows it as a tile.
     */
    showTerminalInline(desktopId: string, t: { processId: string; sessionManagerId: string; command: string; args: string[] }): boolean {
      const desktop = desktops.find((d) => d.id === desktopId);
      const shells = desktop?.processes.filter((p) => p.type === 'powershell' && p.sessionManagerId === t.sessionManagerId) ?? [];
      const shell = shells.find((p) => p.id === desktop?.foregroundProcessId) ?? shells[0];
      if (!desktop || !shell) return false;
      if (openBlocksHolding(t.processId).length > 0) return false;
      const executionId = exec.createPtyExecutionForProcess(shell.id, [t.command, ...t.args].join(' ').trim() || 'terminal', {
        command: t.command, args: t.args, attachSessionId: t.processId, sessionManagerId: t.sessionManagerId
      });
      if (!executionId) return false;
      proc.foregroundProcess(desktopId, shell.id);
      flushSync();
      return true;
    },
    /**
     * Moves a process to another open desktop, still running (the rail's drag; tmux join-pane
     * uses the same path). False when it cannot: unknown, detached, or already there.
     */
    moveProcess: moveProcessToDesktop,
    /** The live pane layout drawn for a desktop, or null (desktop-panes.ts). */
    visiblePaneLayout: (desktopId: string) => panes.visibleLayout(desktopId),
    /** A drag on a pane border; saved once, on release. */
    dragPaneBorder: panes.dragBorder,
    /** A drag begins on a split: it keeps the sizes on screen and stops following focus. */
    pinPaneSplit: panes.pinSplitAt,
    /** A split follows focus and activity again. */
    unpinPaneSplit: panes.unpinSplitAt,
    selectPaneLayout: panes.selectLayout,
    togglePaneZoom: panes.zoom,
    dropProcessOnPane,
    paneNeighbor: panes.neighborOf,
    splitRatio,
    setSplitRatio,
    toggleSplit,
    get isExecuting() { return isExecuting; },
    get activeExecutionIds() { return activeExecutionIds; },
    get isSessionReady() { return isSessionReady; },
    get currentExecution() { return currentExecution; },
    get history() { return history; },
    get inputBuffer() { return inputBuffer; },
    /** One process's own input text — not the foreground's, which is what `inputBuffer` is. */
    inputOf(processId: string): string { return processStates.get(processId)?.inputBuffer ?? ''; },
    setInputOf(processId: string, value: string): void {
      updateProcessStateFn(processId, (s) => { s.inputBuffer = value; });
    },
    /** A pane's command box: its text and its desktop. Null where there is none (a terminal tile, a chat, a page). */
    commandBoxOf(processId: string): { desktopId: string; text: string } | null {
      const owner = membership.ownerOf(processId);
      if (!owner || frontKindOf(owner.process) !== 'session') return null;
      return { desktopId: owner.desktopId, text: processStates.get(processId)?.inputBuffer ?? '' };
    },
    get connectionStatus() { return connectionStatus; },

    initialize,
    cleanup,
    /** Test seam: bus subscriptions this store is holding, one-shots included. */
    get trackedSubscriptionCount() { return unsubscribes.length; },
    persistDesktops: core.persistDesktops,
    createDesktop: core.createDesktop,
    /** Detaches: the tab closes, the work keeps running, the desktop joins the reconnect list. */
    closeDesktop,
    reattachDesktop: core.reattachDesktop,
    /**
     * Opens a desktop that a daemon owns as a tab in this window, from the backend's record of it
     * (`desktop:listed` / `desktop:reattached`). Renders it the way a reattach does; nothing is
     * copied anywhere — the daemon stays the owner.
     */
    attachOwnedDesktop(id: string, records: unknown[]) {
      ctx.renderReattachedDesktop(id, records as any[]);
    },
    /**
     * Changes ANOTHER client made (a CLI on some host, another window), announced by the daemon
     * as desktop.changed and applied here by desktop-sync.ts. None of these sends anything: the
     * daemon already holds the change, and sending it back would echo it.
     */
    remote: {
      rename(id: string, name: string) {
        flushSync(() => updateDesktop(id, (d) => (d.name === name ? d : { ...d, name })));
      },
      /** The desktop's home machine as its daemon stored it (set by its first terminal, or by the user). */
      setHomeHost(id: string, homeHostKey: string) {
        updateDesktop(id, (d) => (d.homeHostKey === homeHostKey ? d : { ...d, homeHostKey }));
      },
      /** Opens a daemon's desktop as a tab, without activating it. */
      open(id: string, records: unknown[]) {
        restore.noteChangedElsewhere(id);
        ctx.renderReattachedDesktop(id, records as any[], { activate: false });
      },
      /** A tab closed (or, with no `detached`, ended) elsewhere stops being a tab here; its sessions are not touched. */
      dropTab(id: string, detached: { name: string; detachedAt: string; processCount: number; closeSummary?: DesktopCloseSummary | null } | null) {
        // The window's last tab went elsewhere: the window makes its own replacement. No daemon
        // does any more — each sees only its own host's desktops (see core.forgetDesktop).
        if (desktops.length === 1 && desktops[0].id === id) core.createDesktop();
        const idx = desktops.findIndex((d) => d.id === id);
        if (!detached) forgetEndedDesktop(id, desktops[idx]);
        else if (idx !== -1) {
          rememberClosed(id, desktops[idx]);
          restore.noteChangedElsewhere(id);
        }
        flushSync(() => {
          if (idx !== -1) {
            const updated = desktops.filter((d) => d.id !== id);
            if (activeDesktopId === id) activeDesktopId = updated[Math.min(idx, updated.length - 1)].id;
            desktops = updated;
          }
          const others = detachedDesktops.filter((d) => d.id !== id);
          detachedDesktops = detached ? [...others, { id, ...detached, closeSummary: detached.closeSummary ?? null }] : others;
        });
      },
      /** A process moved to a desktop that is no tab here: off its tab. Nothing it runs is touched. */
      leaveProcess(processId: string) {
        const from = desktops.find((d) => d.processes.some((p) => p.id === processId));
        if (!from) return;
        restore.movedOffTabs(processId);
        panes.forgetProcess(from.id, processId);
        paneTabs.processLeft(from.id, processId);
        flushSync(() => updateDesktop(from.id, (d) => {
          const processes = d.processes.filter((p) => p.id !== processId);
          const fg = d.foregroundProcessId === processId ? fallbackForegroundProcessId(processes, dockedOn(d.id)) : d.foregroundProcessId;
          return { ...d, processes, foregroundProcessId: fg };
        }));
      },
      /**
       * A panel another window peeled out of its pane's tabs: the same view tile here, so both windows show the
       * same tabs. The front and the keyboard stay as they are.
       */
      addPanel(desktopId: string, row: { id: string; name?: string | null; command?: string | null; sessionKey?: string | null }) {
        if (!row.command || desktops.some((d) => d.processes.some((p) => p.id === row.id))) return;
        flushSync(() => updateDesktop(desktopId, (d) => ({
          ...d,
          processes: [...d.processes, {
            id: row.id, sessionId: undefined, type: 'panel' as const, name: row.name ?? 'Panel', command: row.command!,
            state: 'running' as const, startedAt: new Date().toISOString(),
            ...(row.sessionKey ? { panelHostProcessId: row.sessionKey } : {})
          }]
        })));
      },
      /** A panel tile another window put back or closed: gone here too. Nothing it showed is touched. */
      removePanel(processId: string) {
        const at = desktops.find((d) => d.processes.some((p) => p.id === processId && p.type === 'panel'));
        if (!at) return;
        panes.forgetProcess(at.id, processId);
        flushSync(() => updateDesktop(at.id, (d) => {
          const processes = d.processes.filter((p) => p.id !== processId);
          const foregroundProcessId = d.foregroundProcessId === processId
            ? fallbackForegroundProcessId(processes, dockedOn(d.id)) : d.foregroundProcessId;
          return { ...d, processes, foregroundProcessId };
        }));
      },
      /** A process moved to another desktop: the same process (same session), another tab. */
      relocateProcess(processId: string, toDesktopId: string): boolean {
        const from = desktops.find((d) => d.processes.some((p) => p.id === processId));
        const to = desktops.find((d) => d.id === toDesktopId);
        if (!from || !to || from.id === to.id) return false;
        const moving = from.processes.find((p) => p.id === processId)!;
        // It leaves the source desktop's pane layout (and any tabs) the way a closed process does.
        panes.forgetProcess(from.id, processId);
        paneTabs.processLeft(from.id, processId);
        flushSync(() => {
          desktops = desktops.map((d) => {
            if (d.id === from.id) {
              const processes = d.processes.filter((p) => p.id !== processId);
              const fg = d.foregroundProcessId === processId ? fallbackForegroundProcessId(processes, dockedOn(d.id)) : d.foregroundProcessId;
              return { ...d, processes, foregroundProcessId: fg };
            }
            if (d.id === to.id) {
              return { ...d, processes: [...d.processes, moving], foregroundProcessId: d.foregroundProcessId ?? moving.id };
            }
            return d;
          });
        });
        return true;
      },
      /**
       * After all the placements of a change are applied: what came off the dock is last in the list,
       * as in the daemon's, and the front is not a docked process (keepFrontOffDock).
       */
      settlePlacements(desktopId: string, undocked: readonly string[]) {
        flushSync(() => {
          for (const id of undocked) moveToEnd(desktopId, id);
          keepFrontOffDock(desktopId);
        });
      },
      /** Brings a desktop (and one of its processes) forward. The caller decides whether it may. */
      focus(desktopId: string, processId?: string) {
        if (!desktops.some((d) => d.id === desktopId)) return;
        core.setActiveDesktop(desktopId);
        if (processId) proc.foregroundProcess(desktopId, processId);
      }
    },
    /** Ends the live inline PTY a block holds (kill + forget its record). */
    endInlinePty: (executionId: string) => exec.endInlinePty(executionId),
    shutdownDesktop,
    get detachedDesktops() {
      return detachedDesktops;
    },
    setActiveDesktop: core.setActiveDesktop,
    cycleDesktop: core.cycleDesktop,
    setActiveDesktopByIndex: core.setActiveDesktopByIndex,
    reorderDesktops: core.reorderDesktops,
    renameDesktop: core.renameDesktop,
    setHomeHost: core.setHomeHost,
    createPowerShellProcess: proc.createPowerShellProcess,
    createAndConnectProcess: proc.createAndConnectProcess,
    createPtyProcess: proc.createPtyProcess,
    dockProcess: proc.dockProcess,
    foregroundProcess: goToProcess,
    goToTerminal,
    killProcess: proc.killProcess,
    addAgentProcess: proc.addAgentProcess,
    /** A file or folder viewer as a pane beside the terminal (viewer-panels.ts). */
    addViewerProcess: proc.addViewerProcess,
    /** A panel peeled out of its pane's tabs, as a tile of its own (pane-tab-peel.ts). */
    addPanelProcess: proc.addPanelProcess,
    /**
     * Takes a process off its desktop WITHOUT ending anything: what it showed stays where it is. Put back
     * uses it for a peeled-out panel, whose panel returns to its pane's tabs (pane-tab-peel.ts).
     */
    removeProcess,
    updateViewerProcess: proc.updateViewerProcess,
    bindAgentChat: proc.bindAgentChat,
    canDismissProcess: proc.canDismissProcess,
    processHoldsRunningWork: proc.processHoldsRunningWork,
    /** The daemon ids of the live terminals inside a process's transcript. */
    liveInlineDaemonIds: proc.liveInlineDaemonIds,
    dismissProcess: proc.dismissProcess,
    /** Whether a process is one of its desktop's panes now, in front or beside it. */
    isPaneOf: (desktopId: string, processId: string) => {
      const d = desktops.find((x) => x.id === desktopId);
      return !!d && hasPane(panes.layoutOf(d), processId);
    },
    endedTileResume,
    resumeEndedTile,
    closePtySession: proc.closePtySession,
    detachPtySession: proc.detachPtySession,
    reattachPtySession: proc.reattachPtySession,
    renamePtySession: proc.renamePtySession,
    dockPtySession: proc.dockPtySession,
    foregroundPtySession: proc.foregroundPtySession,
    /** The dock chords (dock-chord.ts): docks the terminal in use, or says why nothing was docked. */
    sendToDock: (at: DockChordTarget) => dockStore.onlyDocking(() => sendToDock({
      activeDesktop: () => desktops.find((d) => d.id === activeDesktopId),
      isDocked: (desktopId, processId) => dockStore.isDocked(desktopId, processId),
      ownerOfExecution: (executionId) => ctx.getExecutionProcess(executionId),
      dockTerminal: ptyDock.dockTerminal,
      dockProcess: proc.dockProcess,
      clearFinishedOutput: exec.clearFinishedOutput
    }, at)),
    killForegroundProcess: proc.killForegroundProcess,
    killAllProcesses: proc.killAllProcesses,
    execute: exec.execute,
    /** The tab a command typed now is for — capture at the keypress, before any await. */
    captureExecutionTarget: exec.captureTarget,
    /**
     * The console that has session `smId`, as its own or as another machine's (docs/features/cli.md): the one in front if it does, else
     * one on the active desktop. Never a terminal, a chat or a viewer: they can have the session of the console they were opened from.
     */
    consoleOfSession(smId: string): { desktopId: string; processId: string } | undefined {
      const all = desktops.flatMap((d) => d.processes.filter((p) => p.type === 'powershell' && (p.sessionManagerId === smId
        || consoleStore.machineShellsOf(p.id).some((s) => s.sessionManagerId === smId))).map((p) => ({ desktopId: d.id, processId: p.id })));
      const front = exec.captureTarget()?.processId;
      return all.find((c) => c.processId === front) ?? all.find((c) => c.desktopId === activeDesktopId) ?? all[0];
    },
    /** Where session `smId` is, as a target: a process that holds it, else a console that has it as another machine's shell. */
    placeOfSession(smId: string): ExecutionTarget | null {
      const own = findSessionProcess(desktops, activeDesktopId, smId);
      if (own) return own;
      const at = this.consoleOfSession(smId);
      const shell = at && consoleStore.machineShellsOf(at.processId).find((s) => s.sessionManagerId === smId);
      return at && shell ? { ...at, shell } : null;
    },
    /** The process a captured target names, or undefined once its tab is gone. */
    resolveExecutionTarget: exec.resolveTarget,
    /** `execute` on a captured target instead of whatever is active when it is called. */
    executeOn: exec.executeOn,
    addWithdrawn: exec.addWithdrawn,
    createPtyExecutionOn: exec.createPtyExecutionOn,
    /**
     * Shows a terminal the daemon already started (a `/claude` chat's handover, D8) as an inline block in
     * `ownerProcessId`'s transcript, attached by its process id — the same block restore makes for a recorded
     * terminal, so it records itself on the desktop and comes back after a reload. Idempotent on the id.
     * Adopted first, as restore does: this page never spawned it, and an unknown process's resize goes to the
     * default session manager instead of the chat's host.
     */
    attachInlineTerminal: (ownerProcessId: string, label: string, info: { attachSessionId: string; sessionManagerId?: string; cwd?: string }) => {
      if (info.sessionManagerId) processStore.adoptProcess(info.attachSessionId, info.sessionManagerId, 'claude');
      return exec.createPtyExecutionForProcess(ownerProcessId, label, { args: [], ...info });
    },
    reportDroppedCommand: exec.reportDroppedCommand,
    cancel: exec.cancel,
    /** The bar's "Last cd failed. Start … anyway?" (launch-confirm.svelte.ts): Start, or Cancel. */
    confirmLaunch: exec.confirmLaunch,
    cancelLaunch: exec.cancelLaunch,
    /** A block's own Stop control: Stop, then (unconfirmed after a while) Dismiss. */
    stopExecution: exec.stopExecution,
    /** Ends a block locally, without the server — see execution-actions `dismissExecution`. */
    dismissExecution: exec.dismissExecution,
    /** The queue line's control: Stop every running/queued command of a process, then Dismiss. */
    stopAllExecutions: exec.stopAllExecutions,
    queuedExecutions: exec.queuedExecutions,
    /** How a page-run block (an `/ai` command) is stopped. Returns the unregister. */
    registerLocalStop: exec.registerLocalStop,
    navigateHistory: hist.navigateHistory,
    resetHistoryNavigation: hist.resetHistoryNavigation,
    clear: exec.clear,
    /** Removes one finished block for good (its Clear button), or every finished one. */
    clearFinishedOutput: exec.clearFinishedOutput,
    setInput: exec.setInput,
    markBackgrounded: exec.markBackgrounded,
    addSystemInfo: exec.addSystemInfo,
    addConnectFailed: exec.addConnectFailed,
    addSystemError: exec.addSystemError,
    addCommandInfo: exec.addCommandInfo,
    addCommandError: exec.addCommandError,
    updateExecutionRenderState: exec.updateExecutionRenderState,
    getExecutionRenderState: exec.getExecutionRenderState,
    createXtermSnapshot: exec.createXtermSnapshot,
    registerInlinePtyCorrelation: ctx.registerInlinePtyCorrelation,
    createPtyExecution: exec.createPtyExecution,
    completePtyExecution: exec.completePtyExecution,
    recordInlinePtySession,
    forgetInlinePtySession,
    /** Acknowledges a lost session: removes its tombstone and retires the layout record. */
    dismissLostSession: exec.dismissLostSession,
    noteReopened: exec.noteReopened,
    runAgain: exec.runAgain,
    /** See inline-attach-failure.ts: an inline attach that failed without proving the process gone. */
    reportInlineAttachFailure: inlineAttachFailure.report,
    /** Terminals whose daemon was replaced under them (a `daemon-restarted` refusal): tombstones with Restart. */
    reportProcessesLostWithDaemon: (processIds: string[], connectionKey?: string) =>
      reportProcessesLostWithDaemon(processIds, connectionKey),
    /** How a Restart expands a typed alias before spawning it (installed by Terminal). */
    /** Re-issues the attach for a session frozen by `pty:unverified`. */
    retryUnverifiedSession: unverified.retry,
    /** True while a session is frozen by an unverified report — the pane must not read as live. */
    isSessionUnverified: unverified.isFrozen,
    /** An inline PTY spawn in flight, so a remount adopts it rather than spawning twice. */
    registerInlineSpawn,
    getPendingInlineSpawn,
    /** Where an inline block lives, sent with its spawn (a held spawn is brought back there after a reload). */
    inlineSpawnPlacement,
    tileStartOf,
    startAgainAfterSlotWait,
    allowRemoteCompileAndStart,
    onInlineSpawnFailed,
    onInlineSpawnResent,
    /** The server-side process an execution block is still running, if any — see DesktopContext. */
    getLiveInlinePtySession: ctx.getLiveInlinePtySession,
    /**
     * The daemon process ids of every terminal this window's blocks show, live or still attaching —
     * "placed", for the dock's Unplaced rule. A tile put back into the main panel (mergeTile) is
     * removed from the layout at once, and its block records its own attachment only when the
     * attach lands; without these ids the terminal read as "shown nowhere" for that gap.
     */
    inlineTerminalIds(): string[] {
      const ids = new Set<string>();
      for (const state of processStates.values()) {
        for (const e of state.executions) {
          const live = runtime.liveSession(e.id);
          if (live) ids.add(live);
          for (const o of e.outputs) if (o.type === 'pty' && o.attachSessionId) ids.add(o.attachSessionId);
        }
      }
      return [...ids];
    },
    forgetAgentSession,
    takePendingAgentRestores: ctx.takePendingAgentRestores,
    takePendingOverlayRestores: (desktopId: string): PendingOverlayRestore[] => {
      // The `get` subscribes the OverlayManager's effect; the write clears the entry so each
      // overlay reopens once. Same contract as takePendingAgentRestores.
      const restores = pendingOverlayRestores.get(desktopId);
      if (restores) {
        const next = new Map(pendingOverlayRestores);
        next.delete(desktopId);
        pendingOverlayRestores = next;
      }
      return restores ?? [];
    },
    isDesktopExecuting: core.isDesktopExecuting,
    isProcessExecuting: core.isProcessExecuting,
    hasProcessError: core.hasProcessError,
    hasDesktopError: core.hasDesktopError,
    getDesktopSourceKind: core.getDesktopSourceKind,
    getDesktopUnreadCount: core.getDesktopUnreadCount,
    renameProcess: proc.renameProcess,
    /**
     * Docks the terminal an execution block runs — promoting an inline PTY to a docked tile on
     * the same process, or docking a tile's own terminal. See inline-pty-dock.ts.
     */
    dockTerminal: ptyDock.dockTerminal,
    moveTerminal: ptyDock.moveTerminal,
    liftTerminal: ptyDock.liftTerminal,
    /**
     * Ends a terminal block's process and takes the block out of its transcript — removeExecutions,
     * the one way a block leaves, which ends a running inline terminal with it.
     */
    closeTerminalBlock: (executionId: string) => {
      const owner = ctx.getExecutionProcess(executionId);
      if (!owner) return false;
      exec.removeExecutions(owner, (e) => e.id !== executionId);
      flushSync();
      return true;
    },
    mergeTerminal: ptyDock.mergeTile,
    canMergeTerminal: ptyDock.canMerge,
    /** A PowerShell session this window attached (AttachSessionDialog's own reply) becomes a tab. */
    adoptAttachedSession: sessions.adoptAttachedSession,
    adoptAttachedPty: adoptCreatedPty,
    locateDaemonProcess,
    locateDaemonProcessPane,
    detachedDesktopShowing,
    locateClaudeChat,
    sessionManagerOfSource,
    daemonProcessesInPane,
    resolveNotificationTarget,
    focusNotificationTarget
  };
}

export const desktopStore = createDesktopStore();
