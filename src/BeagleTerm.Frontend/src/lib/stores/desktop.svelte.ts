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
import { flushSync } from 'svelte';
import { reportedExitCode, type ExitReport } from '$lib/utils/exit-status';
import { send, on } from '$lib/stores/messages';
import { attentionStore } from '$lib/stores/attention.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import type { Desktop, DesktopProcess } from '$lib/types/desktop';
import type { FailedLaunch } from '$lib/types/terminal';
import type { TerminalOutput } from '$lib/types';
import { frontKindOf, type FrontKind } from '$lib/utils/placeholder';
import {
  createDefaultTabState, type DesktopContext, type DetachedDesktop, type TabState,
  fallbackForegroundProcessId
} from './desktop-shared';
import { turnIndex, ptyWorkKey } from './turn-index.svelte';
import { restoreResults } from './restore-results.svelte';
import { createDesktopCore } from './desktop-core.svelte';
import { createProcessState } from './process-state.svelte';
import { createExecutionActions } from './execution-actions.svelte';
import { createHistoryStore } from './history-store.svelte';
import { createDesktopRestore } from './desktop-restore';
import { insertBySortOrder } from './restore-layout';
import { browserPanelStore } from './browser-panels.svelte';
import { restoreStatus } from './restore-status.svelte';
import { sendToDock, type DockChordTarget } from './dock-chord';
import { processStore } from './process.svelte';
import { createProcessSessions } from './process-session';
import { createDesktopMembership } from './desktop-membership';
import { createProcessRuntime } from './process-runtime';
import { createInlinePtyDock } from './inline-pty-dock';
import { createTmuxPanes } from './tmux-panes';
import { processSuspension } from './process-suspension.svelte';
import { sendLayoutCommand } from './layout-commands';
import { terminalFiles } from './terminal-files.svelte';
import { suggestRestartCwd } from './restart-cwd';
import { settingsStore } from './settings.svelte';
import { dockStore } from './dock.svelte';
import { consoleStore } from '$lib/stores/console.svelte';
import { openInConsole } from '$lib/stores/console-add';
import { paneTabs } from './pane-tabs.svelte';
import { processTabKey } from '$lib/utils/pane-tabs';
import { appendCappedOutputs } from './execution-output-cap';
import { produce } from '$lib/utils/copy-on-write';
import { renderableExecutions } from './desktop-executions';
import { createDesktopPanes } from './desktop-panes';
import { hasPane } from '$lib/utils/pane-layout';
import { railSources } from './rail-sources';
import { parseRunOutcome } from '../utils/run-outcome';
import { createDesktopProcessRows } from './desktop-process-rows';
import { createDaemonProcessLookup } from './daemon-process-lookup';
import { createInlinePtyRecord } from './inline-pty-record';
import { createInlineSpawns } from './inline-spawns';
import { createInlinePtyEnds } from './inline-pty-ends';
import { createDesktopPlacement } from './desktop-placement';
import { createDesktopClosing } from './desktop-closing';
import { createDesktopRemoteChanges } from './desktop-remote-changes';
import { subscribeDesktopLifecycle } from './desktop-lifecycle-events';
import { pendingRestores } from './pending-restores.svelte';

// The restore pipeline lives in desktop-restore.ts and the restore-*.ts modules; the helper stays
// exported from here for its existing importers.
export { insertBySortOrder };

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
    isDocked: (desktopId, processId) => dockStore.isDocked(desktopId, processId) || placement.foldHost(desktopId, processId) !== null
  });

  const { splitWith, closeSplit, toggleSplit, splitPairFor, splitRatio, setSplitRatio } = panes;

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

  // --- Build shared context for sub-stores ---

  const ctx: DesktopContext = {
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
    addProcess: (desktopId, process) => rows.addProcess(desktopId, process),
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
    setPendingAgentRestore: pendingRestores.addAgent,
    noteAgentEnded: pendingRestores.noteAgentEnded,
    noteOwnerBack: pendingRestores.noteOwnerBack,
    takePendingAgentRestores: pendingRestores.takeAgents,
    getLiveInlinePtySession: (executionId) => runtime.liveSession(executionId),
    hasPendingInlineSpawn: (executionId) => spawns.hasPending(executionId),
    spawnInlineNow: (executionId, request) => spawns.spawnInlineNow(executionId, request),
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
  const rows = createDesktopProcessRows({
    ctx,
    membership,
    panes,
    noteCreatedThisPage: (processId) => sessions.noteCreatedThisPage(processId),
    dockedOn: (desktopId) => dockedOn(desktopId),
    keepFrontOffDock: (desktopId) => placement.keepFrontOffDock(desktopId)
  });
  const { moveProcessToDesktop } = rows;
  const lookup = createDaemonProcessLookup({
    ctx,
    membership,
    runtime,
    detachedWithClaudeChat: (daemonProcessId) => restore.detachedWithClaudeChat(daemonProcessId),
    captureTarget: () => exec.captureTarget()
  });
  const core = createDesktopCore(ctx);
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
    endInlinePtys: (processId, opts) => ends.endProcessInlinePtys(processId, opts),
    openInConsole: (desktopId, cli, other, opts) => void openInConsole(desktopId, cli, other, opts),
    connectStarted: (processId) => restore.connectStarted(processId),
    connectSettled: (processId, connected) => restore.connectSettled(processId, connected),
    closedWhileConnecting: (tile) => restore.closedWhileConnecting(tile),
    standingOf: (desktopId, processId) => restore.standingOf(desktopId, processId),
    dock: (desktopId, processId, opts) => dockStore.dock(desktopId, processId, opts),
    isDocked: (desktopId, processId) => dockStore.isDocked(desktopId, processId),
    undock: (desktopId, processId) => dockStore.undock(desktopId, processId),
    foldedHostOf: (desktopId, processId) => placement.foldHost(desktopId, processId),
    // Not a pick: a script's focus comes this way too, and the user's own way here (goToProcess) says so itself.
    showFolded: (desktopId, host, processId) => paneTabs.select(desktopId, host, processTabKey(processId), false),
    joinTabs: (desktopId, beside, processId) => placement.joinTabGroup(desktopId, beside, processId)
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
    findDaemonProcessOwner: lookup.findDaemonProcessOwner,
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

  const restore = createDesktopRestore({
    ctx,
    exec,
    trackUntilFired,
    resumeRules: () => settingsStore.effectiveResumeRules,
    openSession: sessions.openSession,
    queueOverlayRestores: pendingRestores.setOverlays,
    forgetAgentSession,
    forgetInlinePtySession: (sessionId) => record.forgetInlinePtySession(sessionId),
    restartInlinePty: (owner, rec, sessionManagerId, choice) => ends.restartInline(owner, rec, sessionManagerId, choice),
    resumeInlinePty: (owner, cmd, sessionManagerId, continueOf) => ends.resumeInline(owner, cmd, sessionManagerId, continueOf),
    spawnInlineTerminal: (ownerProcessId, label, info) => exec.createPtyExecutionForProcess(ownerProcessId, label, info),
    restartCwd: { suggest: suggestRestartCwd },
    restorePaneLayout: (desktopId, payload) => panes.restore(desktopId, payload)
  });

  // Terminals that run inside a block: their records, their spawns, and how they end and come back.
  const record = createInlinePtyRecord({ ctx, runtime, membership, exec, restore, bindDesktopPtyDaemon: rows.bindDesktopPtyDaemon });
  const spawns = createInlineSpawns({
    ctx,
    runtime,
    membership,
    exec,
    restore,
    recordInlinePtySession: record.recordInlinePtySession,
    settleExitedInlinePty: (sessionId, exitCode) => ends.settleExitedInlinePty(sessionId, exitCode)
  });
  const ends = createInlinePtyEnds({
    ctx,
    runtime,
    membership,
    exec,
    restore,
    spawns,
    forgetInlinePtySession: record.forgetInlinePtySession,
    findDaemonProcessOwner: lookup.findDaemonProcessOwner,
    dockedOn: (desktopId) => dockedOn(desktopId),
    dockTerminal: ptyDock.dockTerminal
  });
  const placement = createDesktopPlacement({
    ctx,
    membership,
    panes,
    core,
    proc,
    exec,
    tmuxPanes,
    moveProcessToDesktop,
    openBlocksHolding: ends.openBlocksHolding
  });
  const { dockedOn } = placement;
  const closing = createDesktopClosing({ ctx, membership, core, restore, retireProcessRuntime });
  const remote = createDesktopRemoteChanges({
    ctx,
    panes,
    core,
    proc,
    restore,
    replaceDesktops: (v) => { desktops = v; },
    dockedOn,
    keepFrontOffDock: placement.keepFrontOffDock,
    rememberClosed: closing.rememberClosed,
    forgetEndedDesktop: closing.forgetEndedDesktop
  });

  function clearDesktopUnread(id: string) {
    if (!desktopUnreadCounts.has(id)) return;
    const n = new Map(desktopUnreadCounts);
    n.delete(id);
    desktopUnreadCounts = n;
  }

  /** Drops an agent chat's desktop linkage — it exited, was closed, or failed to reattach. */
  function forgetAgentSession(sessionId: string) {
    restore.dropAgent(sessionId);
    send('desktop:forgetAttachment', { id: sessionId });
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

  function subscribeInlineTerminalEvents(): (() => void)[] {
    return [
      ...ends.subscribe(),
      ...spawns.subscribe(),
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
        if (ends.settleExitedInlinePty(payload.processId, exitCode, outcome, payload.failedStart ? { message: payload.failedStart, launch: payload.launch ?? undefined } : undefined)) flushSync();
      })
    ];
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
    unsubscribes.push(...subscribeDesktopLifecycle(ctx));
    unsubscribes.push(...sessions.subscribe());
    unsubscribes.push(...subscribeInlineTerminalEvents());
    unsubscribes.push(...tmuxPanes.subscribe());
    unsubscribes.push(...exec.subscribeTerminalEvents());
    unsubscribes.push(...hist.subscribeHistoryEvents());
    unsubscribes.push(placement.hostBrowserPanels());
    unsubscribes.push(dockStore.onPlacement(placement.onPlacement));
  }

  function cleanup() {
    // Emptied first: a one-shot subscription takes itself off the list, which made a walk over it skip the next one.
    for (const unsub of unsubscribes.splice(0)) unsub();
    runtime.reset();
    turnIndex.reset();
    restoreResults.reset();
    exec.reset();
    sessions.reset();
    spawns.reset();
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
    pendingRestores.reset();
    browserPanelStore.reset();
    restore.reset();
    membership.reset();
    restoreStatus.reset();
  }

  return {
    rerunCheck: ends.rerunCheck,
    findProcessBySessionManagerId,
    rememberPlace: rows.rememberPlace,
    get desktops() { return desktops; },
    get activeDesktopId() { return activeDesktopId; },
    get activeDesktop() { return activeDesktop; },
    get activeSessionId() { return activeSessionId; },
    get activeForegroundProcess() { return activeForegroundProc; },
    /** What is in front — a session, a terminal tile, or nothing (placeholder.ts). */
    get foregroundKind() { return foregroundKind; },
    get executions() { return executions; },
    executionsForDesktop,
    renderableExecutionsForDesktop,
    /** Commands whose output was cleared from a desktop's front list, for recall (utils/console-clear.ts). */
    clearedCommandsForDesktop: (desktopId: string) => {
      const fg = desktops.find((d) => d.id === desktopId)?.foregroundProcessId;
      return (fg ? processStates.get(fg)?.clearedCommands : undefined) ?? [];
    },
    splitWith,
    tileProcess: placement.tileProcess,
    /** Connects a process's session again (restore's own connect, once at a time): what `?auto-session` uses for the console. */
    rebindProcess: (processId: string, byUser?: boolean) => restore.rebindProcess(processId, byUser),
    focusSplitPane: placement.focusSplitPane,
    closeSplit,
    splitPairFor,
    adoptTerminal: placement.adoptTerminal,
    showTerminalInline: placement.showTerminalInline,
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
    dropProcessOnPane: placement.dropProcessOnPane,
    paneNeighbor: panes.neighborOf,
    splitRatio,
    setSplitRatio,
    toggleSplit,
    get isExecuting() { return isExecuting; },
    get activeExecutionIds() { return activeExecutionIds; },
    /** The backgrounded or docked command that holds shell `sessionManagerId` of the console in front, if one does. */
    commandHoldingShell(sessionManagerId: string | undefined): string | null {
      return foregroundState?.heldShells?.find((h) => h.sessionManagerId === sessionManagerId)?.command ?? null;
    },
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
    createDesktop: core.createDesktop,
    /** Detaches: the tab closes, the work keeps running, the desktop joins the reconnect list. */
    closeDesktop: closing.closeDesktop,
    reattachDesktop: core.reattachDesktop,
    /**
     * Opens a desktop that a daemon owns as a tab in this window, from the backend's record of it
     * (`desktop:listed` / `desktop:reattached`). Renders it the way a reattach does; nothing is
     * copied anywhere — the daemon stays the owner.
     */
    attachOwnedDesktop(id: string, records: unknown[]) {
      ctx.renderReattachedDesktop(id, records as any[]);
    },
    /** Changes another client made (desktop-remote-changes.ts). */
    remote,
    shutdownDesktop: closing.shutdownDesktop,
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
    foregroundProcess: placement.goToProcess,
    goToTerminal: placement.goToTerminal,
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
    endedTileResume: ends.endedTileResume,
    resumeEndedTile: ends.resumeEndedTile,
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
    consoleOfSession: lookup.consoleOfSession,
    placeOfSession: lookup.placeOfSession,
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
    settleInstallAsked: exec.settleInstallAsked,
    addSystemError: exec.addSystemError,
    addCommandInfo: exec.addCommandInfo,
    addCommandError: exec.addCommandError,
    updateExecutionRenderState: exec.updateExecutionRenderState,
    getExecutionRenderState: exec.getExecutionRenderState,
    createXtermSnapshot: exec.createXtermSnapshot,
    createPtyExecution: exec.createPtyExecution,
    completePtyExecution: exec.completePtyExecution,
    recordInlinePtySession: record.recordInlinePtySession,
    forgetInlinePtySession: record.forgetInlinePtySession,
    /** Acknowledges a lost session: removes its tombstone and retires the layout record. */
    dismissLostSession: exec.dismissLostSession,
    noteReopened: exec.noteReopened,
    runAgain: exec.runAgain,
    /** See inline-attach-failure.ts: an inline attach that failed without proving the process gone. */
    reportInlineAttachFailure: ends.reportInlineAttachFailure,
    /** Terminals whose daemon was replaced under them (a `daemon-restarted` refusal): tombstones with Restart. */
    reportProcessesLostWithDaemon: ends.reportProcessesLostWithDaemon,
    /** How a Restart expands a typed alias before spawning it (installed by Terminal). */
    /** An inline PTY spawn in flight, so a remount adopts it rather than spawning twice. */
    registerInlineSpawn: spawns.registerInlineSpawn,
    getPendingInlineSpawn: spawns.getPendingInlineSpawn,
    /** Where an inline block lives, sent with its spawn (a held spawn is brought back there after a reload). */
    inlineSpawnPlacement: spawns.inlineSpawnPlacement,
    tileStartOf: spawns.tileStartOf,
    startAgainAfterSlotWait: spawns.startAgainAfterSlotWait,
    allowRemoteCompileAndStart: spawns.allowRemoteCompileAndStart,
    onInlineSpawnFailed: spawns.onInlineSpawnFailed,
    onInlineSpawnResent: spawns.onInlineSpawnResent,
    /** The server-side process an execution block is still running, if any — see DesktopContext. */
    getLiveInlinePtySession: ctx.getLiveInlinePtySession,
    inlineTerminalIds: lookup.inlineTerminalIds,
    forgetAgentSession,
    takePendingAgentRestores: ctx.takePendingAgentRestores,
    takeOwnersBack: pendingRestores.takeOwnersBack,
    takeEndedAgents: pendingRestores.takeEndedAgents,
    takePendingOverlayRestores: pendingRestores.takeOverlays,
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
    locateDaemonProcess: lookup.locateDaemonProcess,
    locateDaemonProcessPane: lookup.locateDaemonProcessPane,
    detachedDesktopShowing: lookup.detachedDesktopShowing,
    locateClaudeChat: lookup.locateClaudeChat,
    locateAcpChat: lookup.locateAcpChat,
    sessionManagerOfSource: lookup.sessionManagerOfSource,
    daemonProcessesInPane: lookup.daemonProcessesInPane,
    resolveNotificationTarget: lookup.resolveNotificationTarget,
    focusNotificationTarget: placement.focusNotificationTarget
  };
}

export const desktopStore = createDesktopStore();
