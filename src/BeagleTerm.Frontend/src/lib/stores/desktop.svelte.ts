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
import { SvelteMap } from 'svelte/reactivity';
import { send, on, onConnectionChange } from '$lib/stores/messages';
import { attentionStore } from '$lib/stores/attention.svelte';
import { environmentStore } from '$lib/stores/environment.svelte';
import { processConnectionKey, remoteConnectionKey } from '$lib/stores/connection.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { interruptions } from '$lib/stores/interruptions.svelte';
import type { Desktop, DesktopProcess, ProcessSource } from '$lib/types/desktop';
import type { TerminalOutput, PtyCreatedPayload, PtyExitedPayload, PtyBackgroundedPayload, PtyForegroundedPayload } from '$lib/types';
import { createDefaultTabState, type DesktopContext, type PendingAgentRestore,
  type PendingOverlayRestore, type DetachedDesktop, type TabState,
  fallbackForegroundProcessId } from './desktop-shared';
import { createDesktopCore } from './desktop-core.svelte';
import { createProcessState } from './process-state.svelte';
import { createExecutionActions } from './execution-actions.svelte';
import { createHistoryStore } from './history-store.svelte';
import { createDesktopRestore, insertBySortOrder } from './desktop-restore';
import { createPtyUnverified } from './pty-unverified';
import { widgetPanelStore } from './widget-panels.svelte';
import { restoreStatus } from './restore-status.svelte';
import { tryRequest, silenceDeadline } from './rpc';
import { processStore } from './process.svelte';

// The restore pipeline lives in desktop-restore.ts; the helper stays exported from here for its
// existing importers.
export { insertBySortOrder };

const MAX_OUTPUTS = 10000;

/** What an inline terminal spawned — enough to send the same spawn again (see registerInlineSpawn). */
export interface InlineSpawnRequest {
  command: string;
  args?: string[];
  cols: number;
  rows: number;
}

/** The `code` the backend puts on a refusal from a daemon that no longer knows the manager. */
const SESSION_MANAGER_GONE = 'session-manager-gone';

const inlinePtyCorrelations = new Set<string>();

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

  let unsubscribes: (() => void)[] = [];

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
   * Inline PTYs still running, by execution id — see `DesktopContext.getLiveInlinePtySession`.
   * Reactive (SvelteMap) because each Terminal reads it to hand a remounting ExecutionBlock its
   * `attachSessionId`, which is what makes a tab switch re-attach instead of respawning.
   */
  const liveInlinePtySessions = new SvelteMap<string, string>();

  let processStates = $state<Map<string, TabState>>(new Map());
  /**
   * Processes THIS page added (`addProcess`), as opposed to ones the restore pipeline rendered
   * from the layout. A failed connect may remove only these — see `failPendingConnect`.
   */
  const createdThisPage = new Set<string>();
  /** Process id → the session id its failed connect was reported under, until it connects. */
  const failedConnects = new Map<string, string>();
  const executionToProcess = new Map<string, string>();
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
   * Removes a process. Removing the FOREGROUND one hands the foreground to the fallback restore
   * uses (fallbackForegroundProcessId — a PowerShell process first): a desktop left with
   * processes but no foreground silently drops every command typed into it.
   */
  function removeProcess(desktopId: string, processId: string) {
    let fallback: string | null = null;
    updateDesktop(desktopId, (d) => {
      const processes = d.processes.filter((p) => p.id !== processId);
      if (d.foregroundProcessId !== processId) return { ...d, processes };
      fallback = fallbackForegroundProcessId(processes);
      return { ...d, processes, foregroundProcessId: fallback };
    });
    processStates.delete(processId);
    createdThisPage.delete(processId);
    failedConnects.delete(processId);
    send('desktop:removeProcess', { processId });
    // The backend picks its own fallback on removal (the first process); tell it ours.
    if (fallback) send('desktop:setForeground', { desktopId, processId: fallback });
  }

  /** Serializes a frontend process to the backend desktop:* process payload. */
  function backendProcessPayload(p: DesktopProcess) {
    return {
      id: p.id,
      name: p.name,
      type: p.type,
      command: p.command,
      connectionProfileId: p.connectionProfileId,
      sourceKind: p.source?.kind,
      sourceUri: p.source?.uri,
      cwd: p.source?.cwd,
      state: p.state,
      isForeground: true,
      // Desktop-level PTY daemon linkage, when known (see bindDesktopPtyDaemon). Omitted fields
      // never erase what the backend already holds — LayoutService.AddProcess keeps the prior.
      daemonProcessId: p.daemonProcessId,
      daemonInstanceId: p.daemonInstanceId,
      sessionKey: p.sessionKey,
      // A desktop-level PTY's argv, so a restart relaunches it with the same arguments.
      args: p.args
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
  function bindDesktopPtyDaemon(
    desktopId: string, processId: string, daemonProcessId: string, sessionManagerId?: string
  ) {
    const proc = desktops.find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId);
    if (!proc || proc.type !== 'pty') return;
    // A tile restore already verified by id was reconnected under `sessionKey ?? id`
    // (desktop-restore.ts verifyDesktopPty), so that key is known too.
    const sessionKey = proc.sessionKey ?? (proc.daemonProcessId ? proc.id : undefined);
    if (!sessionKey) return;
    const smId = sessionManagerId ?? proc.sessionManagerId;
    const daemonInstanceId = smId
      ? sessionManagerStore.getSessionManager(smId)?.daemonInstanceId
      : undefined;
    if (proc.daemonProcessId === daemonProcessId && proc.daemonInstanceId === daemonInstanceId) return;
    updateProcess(desktopId, processId, (p) => ({ ...p, daemonProcessId, daemonInstanceId, sessionKey }));
    send('desktop:updateProcess', { processId, daemonProcessId, daemonInstanceId, sessionKey });
  }

  /**
   * Adds a process to a desktop: optimistic local insert (snappy render, preserves
   * creation-time runtime fields like sessionManagerId/source) + a backend command
   * so the authoritative LayoutService persists the membership for restore.
   */
  function addProcess(desktopId: string, process: DesktopProcess) {
    updateDesktop(desktopId, (d) => ({
      ...d,
      processes: [...d.processes, process],
      foregroundProcessId: process.id
    }));
    if (!processStates.has(process.id)) processStates.set(process.id, createDefaultTabState());
    createdThisPage.add(process.id);
    send('desktop:addProcess', { desktopId, process: backendProcessPayload(process) });
  }

  /**
   * A tab's connect failed (`workspace:error` / `session:error`). What happens to the tab depends
   * on what it is, and only one case may delete it: a stub this page just created, that never
   * got a session and holds no transcript, is a request that did not happen — removing it is
   * tidying up. Anything else is a restored or previously connected tab, and its failed
   * reconnect is "could not verify", not "gone": the tab, its transcript and its layout record
   * stay, it is marked failed, and the loss is reported with a retry — the same treatment
   * restore gives a connect it could not complete (desktop-restore.ts `connectProcess`).
   * Deleting it here is how a transport error used to take a tab and its history with it.
   *
   * Returns which it was. A KEPT tab is reported here, through the interruption (which carries
   * the retry and the pane marker, and raises its own toast), so the caller must not raise a
   * second toast for the same event; a removed stub leaves nothing behind, and the caller's
   * toast is the only thing that says why the tab went.
   */
  function failPendingConnect(desktopId: string, processId: string, error: string): 'kept' | 'removed' | null {
    const proc = desktops.find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId);
    if (!proc) return null;

    const isFreshStub = createdThisPage.has(processId)
      && !proc.sessionId
      && (processStates.get(processId)?.executions.length ?? 0) === 0;
    if (isFreshStub) {
      removeProcess(desktopId, processId);
      return 'removed';
    }

    updateProcess(desktopId, processId, (p) => ({ ...p, connectionStatus: `Connection failed: ${error}` }));
    // The id the casualty is reported under: the session the pane holds, or the process itself
    // when it never got one back (never blank — a blank id matches every other blank id).
    const reportedAs = proc.sessionId ?? processId;
    failedConnects.set(processId, reportedAs);
    const retry = () => { void restore.rebindProcess(processId); };
    restoreStatus.reportConnectFailure({ processId, desktopId, message: error, retry });
    interruptions.report({
      sessionManagerId: proc.sessionManagerId ?? '',
      sessionIds: [reportedAs],
      reason: 'unverified',
      what: 'session',
      detail: error,
      ownerProcessId: processId,
      // No `retire`: nothing here proves the session is gone, so dismissing hides the marker
      // and leaves the record (same rule as pty-unverified.ts).
      retry
    });
    return 'kept';
  }

  /** The session came up after all: drop the failed-connect marks {@link failPendingConnect} set. */
  function clearFailedConnect(processId: string) {
    const reportedAs = failedConnects.get(processId);
    if (reportedAs === undefined) return;
    failedConnects.delete(processId);
    interruptions.clearSession(reportedAs);
    restoreStatus.clearConnectFailure(processId);
  }

  /**
   * The source of a session attached from another connection (`connection:attach` →
   * `session:created { desktopId, host }`).
   *
   * `host` there is the backend's CONNECTION KEY (`user@host:22`, a distro name), not a URI, so it
   * cannot be persisted as one or parsed for a scheme: stored as `source.uri` it named no host a
   * restore could reconnect to. The source is the session manager the backend reports under that
   * key — its own kind and URI. A key no connected manager answers to (nothing to reconnect with)
   * leaves the process without a source; a URI from an older backend is still read as one.
   */
  function attachedSource(host: string, cwd?: string): Pick<DesktopProcess, 'source'> {
    for (const [id, sm] of sessionManagerStore.sessionManagers) {
      if (sm.connectionKind === 'local' || !sm.connectionUri) continue;
      if (remoteConnectionKey(id) !== host) continue;
      return { source: { kind: sm.connectionKind, uri: sm.connectionUri, cwd } };
    }
    if (!host.includes('://')) return {};
    const kind: ProcessSource['kind'] =
      host.startsWith('wsl://') ? 'wsl'
      : host.startsWith('ssh://') ? 'ssh'
      : host.startsWith('docker://') ? 'docker'
      : 'workspace';
    return { source: { kind, uri: host, cwd } };
  }

  /** Sets a desktop's foreground process (optimistic local + backend command). */
  function setForeground(desktopId: string, processId: string | null) {
    updateDesktop(desktopId, (d) => ({ ...d, foregroundProcessId: processId }));
    if (processId) send('desktop:setForeground', { desktopId, processId });
  }

  function updateProcessStateFn(processId: string, updater: (state: TabState) => void) {
    const current = processStates.get(processId);
    if (!current) return;
    const updated = $state.snapshot(current) as TabState;
    updater(updated);
    const next = new Map(processStates);
    next.set(processId, updated);
    processStates = next;
  }

  function findDesktopIdByProcessId(processId: string): string | undefined {
    for (const desktop of desktops) {
      if (desktop.processes.some((p) => p.id === processId)) return desktop.id;
    }
    return undefined;
  }

  function appendOutputToExecution(processId: string, executionId: string, items: TerminalOutput[]) {
    const current = processStates.get(processId);
    if (!current) return;
    const exec = current.executions.find((e) => e.id === executionId);
    if (!exec) return;

    const ownerDesktopId = findDesktopIdByProcessId(processId);
    if (ownerDesktopId && ownerDesktopId !== activeDesktopId) {
      const prev = desktopUnreadCounts.get(ownerDesktopId) ?? 0;
      const n = new Map(desktopUnreadCounts);
      n.set(ownerDesktopId, prev + items.length);
      desktopUnreadCounts = n;
    }

    const newOutputs = [...exec.outputs, ...items];
    if (newOutputs.length > MAX_OUTPUTS) newOutputs.splice(0, newOutputs.length - MAX_OUTPUTS);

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
   * Resolves the desktop that owns a notification's source. Watch-rule sourceIds arrive from
   * two id-spaces — a PTY sessionId or a background process id — so both are checked here
   * rather than making the caller guess which space the id came from.
   */
  function findDesktopForNotificationSource(sourceId: string): string | undefined {
    return findProcessBySessionId(sourceId)?.desktopId ?? findDesktopIdByProcessId(sourceId);
  }

  // --- Build shared context for sub-stores ---

  const ctx: DesktopContext = {
    persistDesktops: () => { /* late-bound below */ },
    // `restore` is created below from this context; the arrow defers the lookup to call time.
    rebindProcess: (processId) => restore.rebindProcess(processId),
    getDesktops: () => desktops,
    setDesktops: (v) => { desktops = v; },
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
    clearDesktopUnread: (id) => {
      if (desktopUnreadCounts.has(id)) {
        const n = new Map(desktopUnreadCounts);
        n.delete(id);
        desktopUnreadCounts = n;
      }
    },
    incrementDesktopUnread: (id, count) => {
      const prev = desktopUnreadCounts.get(id) ?? 0;
      const n = new Map(desktopUnreadCounts);
      n.set(id, prev + count);
      desktopUnreadCounts = n;
    },
    getForegroundProcessId: () => currentDesktop()?.foregroundProcessId ?? null,
    getActiveSessionId: () => {
      const d = currentDesktop();
      return d?.processes.find((p) => p.id === d.foregroundProcessId)?.sessionId ?? null;
    },
    getExecutionProcess: (id) => executionToProcess.get(id),
    setExecutionProcess: (execId, procId) => { executionToProcess.set(execId, procId); },
    deleteExecutionProcess: (id) => { executionToProcess.delete(id); },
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
    getLiveInlinePtySession: (executionId) => liveInlinePtySessions.get(executionId),
    hasPendingInlineSpawn: (executionId) => pendingInlineSpawns.has(executionId),
    takeLiveInlinePtySession: (executionId) => {
      const sessionId = liveInlinePtySessions.get(executionId);
      if (sessionId !== undefined) liveInlinePtySessions.delete(executionId);
      return sessionId;
    },
    findDesktopIdByProcessId,
    appendOutputToExecution,
    findProcessBySessionId,
    findProcessBySessionManagerId,
    // Lazy: `restore` is built below, after the sub-stores that need `ctx` first.
    renderReattachedDesktop: (id, reattached) =>
      restore.renderRestoredLayout({ desktops: reattached }, { only: id })
  };

  // --- Create sub-stores ---

  const core = createDesktopCore(ctx);
  ctx.persistDesktops = core.persistDesktops;
  const exec = createExecutionActions(ctx);
  // A new PTY tile's terminal is made by the same renderer restore uses — see createPtyProcess.
  const proc = createProcessState(ctx, { createDesktopPtyTerminal: exec.createDesktopPtyTerminal });
  const hist = createHistoryStore(ctx);
  // `pty:unverified` — freeze, never remove. Its own module rather than another block in
  // subscribeLifecycleEvents (`.claude/rules/god-objects`).
  const unverified = createPtyUnverified(ctx);
  const restore = createDesktopRestore({
    ctx,
    exec,
    trackUntilFired,
    queueOverlayRestores: (desktopId, restores) => {
      pendingOverlayRestores = new Map(pendingOverlayRestores).set(desktopId, restores);
    },
    forgetAgentSession,
    forgetInlinePtySession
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
  function closeDesktop(id: string) {
    const desktop = desktops.find((d) => d.id === id);
    if (desktop) restore.rememberDetached(desktop);
    attentionStore.forgetDesktop(id);
    core.closeDesktop(id);
  }

  /**
   * Ends everything a desktop is running, then forgets it. The irreversible counterpart to
   * detaching.
   *
   * The backend resolves persisted owners even after a reload. Keep both lists unchanged until
   * it confirms the stops and the layout deletion; a timeout is not proof that work has ended.
   *
   * `force` is the user-confirmed escape from that safety: an unreachable host or a legacy
   * record whose daemon is gone fails every retry after the full connect deadline, so the caller
   * asks the user and then tells the backend to forget the rows it could not verify. Returns
   * whether the desktop was actually removed.
   */
  async function shutdownDesktop(id: string, force = false): Promise<boolean> {
    const desktop = desktops.find((d) => d.id === id);
    const bindings = desktop
      ? desktop.processes.map((p) => ({ id: p.id, sessionId: p.sessionId, sessionManagerId: p.sessionManagerId }))
      : restore.shutdownBindings(id);
    const outcome = await tryRequest('desktop:shutdown', force ? { id, bindings, force: true } : { id, bindings });
    if (!outcome.ok) {
      notificationStore.showToast('Could not shut down desktop', outcome.error.message, 'error');
      return false;
    }
    widgetPanelStore.closeDesktop(id);
    // Nothing on this desktop can wait on the user any more, so its attention bookkeeping goes
    // too — otherwise a pending prompt on a forgotten desktop keeps the taskbar flashing.
    attentionStore.forgetDesktop(id);
    restore.forgetDetached(id);
    core.forgetDesktop(id);
    return true;
  }

  /** Drops an agent chat's desktop linkage — it exited, was closed, or failed to reattach. */
  function forgetAgentSession(sessionId: string) {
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
   * the `pty:*` one.
   */
  function recordInlinePtySession(executionId: string, sessionId: string) {
    // Idempotent: the spawn-adoption path below and the component's own process:spawned handler
    // both report the same binding, and the backend needs to hear about it once.
    if (liveInlinePtySessions.get(executionId) === sessionId) return;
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
    liveInlinePtySessions.set(executionId, sessionId);
    // Stopped while the spawn was out (Stop waits on it rather than calling it unreachable): end
    // the process the moment it is ours. Its exit then closes the block like any stopped terminal.
    for (const [, state] of processStates) {
      const e = state.executions.find((x) => x.id === executionId);
      if (e && e.stopRequested && !e.endTime) { killSpawned(); break; }
    }

    const processId = ctx.getExecutionProcess(executionId);
    if (!processId) return;
    const desktopId = ctx.findDesktopIdByProcessId(processId);
    if (!desktopId) return;

    const owner = desktops
      .find((d) => d.id === desktopId)
      ?.processes.find((p) => p.id === processId);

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
      });
      bindDesktopPtyDaemon(desktopId, processId, sessionId);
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

    send('desktop:recordAttachment', {
      desktopId,
      id: sessionId,
      kind: 'pty',
      ownerProcessId: processId,
      command: execution?.command ?? '',
      sourceKind: owner?.source?.kind,
      sourceUri: owner?.source?.uri,
      daemonInstanceId
    });
    restore.noteInlinePty(desktopId, {
      sessionId,
      command: execution?.command ?? '',
      ownerProcessId: processId,
      daemonInstanceId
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
   * Ends a pending inline spawn that will never be answered — the link dropped, or the backend
   * went silent. The block ends with the error ON it (so a remount shows the failure instead of
   * reusing a dead request or spawning again), its Stop goes straight to Dismiss, and a mounted
   * terminal is told so it stops waiting.
   */
  function failInlineSpawn(executionId: string, message: string) {
    const correlationId = pendingInlineSpawns.get(executionId);
    if (correlationId === undefined) return;
    clearInlineSpawn(executionId);
    abandonedInlineSpawns.set(correlationId, executionId);
    if (abandonedInlineSpawns.size > ABANDONED_INLINE_SPAWNS_MAX) {
      abandonedInlineSpawns.delete(abandonedInlineSpawns.keys().next().value!);
    }

    const processId = ctx.getExecutionProcess(executionId);
    if (processId) {
      updateProcessStateFn(processId, (s) => {
        const e = s.executions.find((x) => x.id === executionId);
        if (!e || e.endTime) return;
        e.outputs = [...e.outputs, { type: 'error', message }];
        e.endTime = new Date();
        e.exitCode = -1;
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
        sessionManagerId, request.command, request.cols, request.rows, request.args);
      registerInlineSpawn(executionId, correlationId, request);
      for (const listener of [...(inlineSpawnResendListeners.get(executionId) ?? [])]) listener(correlationId);
      flushSync();
    });
  }

  /** Binds a pending inline spawn to its process, or drops it when the spawn failed. */
  function subscribeInlineSpawnEvents(): (() => void)[] {
    return [
      // Nothing answers a spawn this page sent once the link is down: the backend that held the
      // request is gone. Waiting on it is what left a block "running" with nothing behind it.
      onConnectionChange((change) => {
        if (change.status !== 'disconnected') return;
        for (const executionId of [...pendingInlineSpawns.keys()]) {
          failInlineSpawn(executionId, 'The terminal did not start — the link to the backend dropped.');
        }
      }),
      on<{ correlationId?: string; processId: string; sessionManagerId?: string }>('process:spawned', (payload) => {
        if (!payload.correlationId) return;
        const abandoned = abandonedInlineSpawns.get(payload.correlationId);
        if (abandoned !== undefined) {
          abandonedInlineSpawns.delete(payload.correlationId);
          send('process:kill', payload.sessionManagerId
            ? { processId: payload.processId, sessionManagerId: payload.sessionManagerId }
            : { processId: payload.processId });
          return;
        }
        for (const [executionId, correlationId] of pendingInlineSpawns) {
          if (correlationId !== payload.correlationId) continue;
          clearInlineSpawn(executionId);
          // A desktop-level PTY tile's terminal is one of these blocks too (createPtyProcess →
          // createDesktopPtyTerminal), so this is also how a new tile learns its daemon process:
          // recordInlinePtySession binds it onto the tile's desktop process record.
          recordInlinePtySession(executionId, payload.processId);
          flushSync();
          return;
        }
      }),
      on<{ correlationId?: string; code?: string; error?: string }>('process:error', (payload) => {
        if (!payload.correlationId) return;
        for (const [executionId, correlationId] of [...pendingInlineSpawns]) {
          if (correlationId !== payload.correlationId) continue;
          // The store owns this refusal whatever the mounted terminal does (InlinePtyTerminal
          // leaves it alone), so the outcome never depends on which listener runs first.
          if (payload.code === SESSION_MANAGER_GONE) {
            respawnAfterSessionManagerGone(executionId, payload.error ?? 'Session manager not found');
          } else {
            clearInlineSpawn(executionId);
          }
        }
      })
    ];
  }

  /** Drops a recorded inline PTY session once it exits, is killed, or fails to reattach. */
  function forgetInlinePtySession(sessionId: string) {
    for (const [executionId, live] of liveInlinePtySessions) {
      if (live === sessionId) liveInlinePtySessions.delete(executionId);
    }
    restore.dropInlinePty(sessionId);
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
      on<{ host: string; error: string; processId?: string }>('workspace:error', (payload) => {
        let outcome = null as ReturnType<typeof failPendingConnect>;
        if (payload.processId) {
          for (const desktop of desktops) {
            const pending = desktop.processes.find((p) => p.id === payload.processId);
            if (pending) {
              // Never a bare removeProcess: this id is also what a restore or a reconnect rebind
              // sends with `workspace:openTab`, for a tab that has a transcript to lose.
              outcome = failPendingConnect(desktop.id, pending.id, payload.error);
              break;
            }
          }
        } else {
          // No processId: identify the failed tab by its HOST, and only act when exactly one
          // candidate matches. This used to remove the first pending WSL process it found
          // anywhere — not even matching the host — so a failed connect to one distro could
          // delete a tab that was connecting to a different one. Deleting the user's tab is not
          // something to do on a guess; with several tabs connecting at once the guess is wrong
          // as often as it is right, so an ambiguous error is reported and nothing is removed.
          const candidates: { desktopId: string; processId: string }[] = [];
          for (const desktop of desktops) {
            for (const p of desktop.processes) {
              if (p.type !== 'powershell' || p.state !== 'running' || p.sessionId) continue;
              const sm = p.sessionManagerId ? sessionManagerStore.getSessionManager(p.sessionManagerId) : undefined;
              if (sm && sm.connectionKind !== 'local' && sm.connectionUri === payload.host) {
                candidates.push({ desktopId: desktop.id, processId: p.id });
              }
            }
          }
          if (candidates.length === 1) {
            outcome = failPendingConnect(candidates[0].desktopId, candidates[0].processId, payload.error);
          } else if (candidates.length > 1) {
            console.warn(
              `[workspace:error] ${payload.host}: ${candidates.length} tabs are connecting to ` +
              `this host and the error names none of them — leaving them in place`);
          }
        }
        // A WS handler: paint the removal or the failed mark now (flush-sync rule).
        flushSync();
        console.error(`[workspace:error] ${payload.host}: ${payload.error}`);
        // One event, one toast. A kept tab was just reported as an interruption — that carries
        // the retry and the pane marker — and a second toast beside it said the same thing
        // twice. A removed stub (or an error naming no tab) has only this one.
        if (outcome === 'kept') return;
        // A toast, never alert(): this runs inside a WS handler, and a modal alert stalls the
        // bus's synchronous handler fan-out — every later frame, PTY echo included — until it
        // is dismissed. Decide: the user has to choose whether to retry the connection.
        notificationStore.showToast(
          'Workspace connection failed',
          `${payload.host}: ${payload.error}`,
          'error',
          { demand: 'Decide', groupKey: 'workspace:error' }
        );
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
          { demand: 'Outcome' }
        );
      })
    );

    unsubs.push(
      on<{ sessionId: string; name: string; host?: string; desktopId?: string; type?: string; cwd?: string; processId?: string }>('session:created', (payload) => {
        // Preferred path: exact processId correlation (see rules/correlation-ids.md).
        // The request carries a processId; the response echoes it so we can match
        // the response to the exact pending process that initiated it, even when
        // multiple creates race.
        if (payload.processId) {
          for (const desktop of desktops) {
            const pending = desktop.processes.find((p) => p.id === payload.processId);
            if (pending) {
              // The session is up, so a failed connect reported for this tab is over — before
              // the duplicate check, because a retried reattach comes back under the same id.
              clearFailedConnect(pending.id);
              // Already applied (a duplicate reply for the same create) — nothing to do.
              if (pending.sessionId === payload.sessionId) return;
              // A reconnect rebind resends createSession/workspace:openTab for a process that
              // already has a sessionId from before the rebind. A daemon restart mints a new
              // session id (remote: sessionId === sessionManagerId, WorkspaceMessageHandler.cs:407),
              // so this reply is this process's own rebind reply, not a stale race — adopt the
              // new id rather than dropping it on the floor.
              const previousSessionId = pending.sessionId;
              // flushSync: sets sessionId (gates input readiness) from a WS handler — paint now.
              flushSync(() => {
                updateProcess(desktop.id, pending.id, (p) => ({ ...p, sessionId: payload.sessionId }));
              });
              // The superseded LOCAL GUI-side session is otherwise never closed and leaks — a
              // remote id going stale means its daemon already restarted, so there is nothing
              // live left to close there. A local process carries no `source` at all (see
              // createPowerShellProcess in process-state.svelte.ts), so "local" is the absence
              // of a remote source, not `source.kind === 'local'`.
              if (previousSessionId && (!pending.source || pending.source.kind === 'local')) {
                send('closeSession', { sessionId: previousSessionId });
              }
              send('getEnvironment', { sessionId: payload.sessionId });
              send('getHistory', { sessionId: payload.sessionId });
              return;
            }
          }
          // processId was sent but no matching process exists (stale response,
          // process was killed before response arrived). Don't fall through to
          // the legacy first-match scan — that's the race we're fixing.
          return;
        }

        // Legacy fallback: host/connection-kind match. Used only when the sender
        // didn't include a processId (e.g. older backend or server-initiated attach
        // with desktopId+host below).
        //
        // Only when the match is UNAMBIGUOUS. Binding a session id to a guessed tab is the
        // same race the processId path above exists to fix, and it became reachable when tabs
        // stopped sharing one session per host: with two tabs mid-connect to the same distro,
        // a first-match scan gives one tab the other's session, and every command typed into it
        // runs somewhere the user did not choose.
        const candidates: { desktopId: string; processId: string }[] = [];
        for (const desktop of desktops) {
          for (const p of desktop.processes) {
            if (p.type !== 'powershell' || p.state !== 'running' || p.sessionId) continue;
            const sm = p.sessionManagerId ? sessionManagerStore.getSessionManager(p.sessionManagerId) : undefined;
            const isMatch = payload.host
              ? sm?.connectionUri === payload.host
              : (!sm || sm.connectionKind === 'local');
            if (isMatch) candidates.push({ desktopId: desktop.id, processId: p.id });
          }
        }
        if (candidates.length > 1) {
          console.warn(
            `[session:created] ${candidates.length} tabs match host '${payload.host ?? 'local'}' ` +
            `and the reply carries no processId — refusing to guess which one owns this session`);
          return;
        }
        for (const desktop of desktops) {
          const pending = candidates.length === 1 && candidates[0].desktopId === desktop.id
            ? desktop.processes.find((p) => p.id === candidates[0].processId)
            : undefined;
          if (pending) {
            // flushSync: sets sessionId (gates input readiness) from a WS handler — paint now.
            flushSync(() => {
              updateProcess(desktop.id, pending.id, (p) => ({ ...p, sessionId: payload.sessionId }));
            });
            send('getEnvironment', { sessionId: payload.sessionId });
            send('getHistory', { sessionId: payload.sessionId });
            return;
          }
        }

        if (payload.desktopId && payload.host) {
          const targetDesktop = desktops.find((d) => d.id === payload.desktopId);
          if (targetDesktop) {
            const processId = crypto.randomUUID();
            const process: DesktopProcess = {
              id: processId, sessionId: payload.sessionId, type: 'powershell',
              name: payload.name || 'Attached Session',
              command: payload.name || 'Attached Session',
              state: 'running',
              ...attachedSource(payload.host, payload.cwd),
              startedAt: new Date().toISOString()
            };
            const targetDesktopId = payload.desktopId;
            addProcess(targetDesktopId, process);
            // An attached session arrives with no session manager, and every command goes through
            // one (`sm:exec`): typed into as it was, the tab threw inside submit and left a
            // pending block nothing would settle. Connect the tab's own manager on the host it was
            // attached from, under its own key — exactly what a restored tab gets — so it runs
            // commands now and comes back the same way after a reload.
            if (process.source) void restore.rebindProcess(processId);
            // A WS handler: paint the new tab now (flush-sync rule — mutate, then flush).
            flushSync();
            send('getEnvironment', { sessionId: payload.sessionId });
            send('getHistory', { sessionId: payload.sessionId });
          }
        }
      })
    );

    unsubs.push(
      on<{ error: string; processId?: string }>('session:error', (payload) => {
        // `as`, not an annotation: it is assigned inside the flushSync callbacks below, and an
        // annotated `= null` would stay narrowed to null past them.
        let outcome = null as ReturnType<typeof failPendingConnect>;
        if (payload.processId) {
          for (const desktop of desktops) {
            const pending = desktop.processes.find((p) => p.id === payload.processId);
            if (pending) {
              // Same rule as workspace:error: only a fresh stub is removed; a restored or
              // reconnecting local tab keeps its transcript and gets a retry.
              flushSync(() => {
                outcome = failPendingConnect(desktop.id, pending.id, payload.error);
              });
              break;
            }
          }
        } else {
          // No processId: the failed tab is a LOCAL pending one, and only when exactly one
          // matches. Removing the first pending local process found was deleting a tab on a
          // guess — with two local tabs mid-connect the guess is wrong as often as it is right —
          // so an ambiguous error is reported and nothing is removed. Same rule as
          // workspace:error above.
          const candidates: { desktopId: string; processId: string }[] = [];
          for (const desktop of desktops) {
            for (const p of desktop.processes) {
              if (p.type !== 'powershell' || p.state !== 'running' || p.sessionId) continue;
              const sm = p.sessionManagerId ? sessionManagerStore.getSessionManager(p.sessionManagerId) : undefined;
              if (!sm || sm.connectionKind === 'local') {
                candidates.push({ desktopId: desktop.id, processId: p.id });
              }
            }
          }
          if (candidates.length === 1) {
            flushSync(() => {
              outcome = failPendingConnect(candidates[0].desktopId, candidates[0].processId, payload.error);
            });
          } else if (candidates.length > 1) {
            console.warn(
              `[session:error] ${candidates.length} local tabs are connecting and the error ` +
              `names none of them — leaving them in place`);
          }
        }
        console.error(`[session:error] ${payload.error}`);
        // One event, one toast — see workspace:error above.
        if (outcome === 'kept') return;
        // A toast, never alert() — see workspace:error above.
        notificationStore.showToast(
          'Session failed to start',
          payload.error,
          'error',
          { demand: 'Decide', groupKey: 'session:error' }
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
                if (p.state !== 'exited' && processConnectionKey(p) === payload.connectionKey) {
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
              if (p) updateProcess(desktop.id, p.id, (pp) => ({ ...pp, state: 'exited' }));
            }
          }
        });

        const hostname = connectionKey.includes('@')
          ? connectionKey.split('@')[1]?.split(':')[0] ?? connectionKey
          : connectionKey;

        // Grouped across hosts, not per host. Starting the app and having it reconnect to six
        // machines is ONE event to the user however many it is to us \u2014 ungrouped, it buried
        // whatever they had actually done under six announcements.
        if (alive.length > 0) {
          const plural = alive.length === 1 ? 'session' : 'sessions';
          notificationStore.showToast(
            'Reconnected',
            `Reconnected to ${hostname} \u2014 ${alive.length} ${plural} restored`,
            'success',
            { demand: 'Outcome', groupKey: 'reconnect:restored' }
          );
        }
        const lostAndExited = lost.length + exited.length;
        if (lostAndExited > 0) {
          const plural = lostAndExited === 1 ? 'session' : 'sessions';
          // A lost session is not merely news: the user has to decide whether to restart that
          // work or let it go, so it stays until they say otherwise. Grouped separately from
          // the successes \u2014 mixing them would let a count of restorations hide a loss.
          notificationStore.showToast(
            'Session lost',
            `${lostAndExited} ${plural} lost on ${hostname}`,
            'warning',
            { demand: 'Decide', groupKey: 'reconnect:lost' }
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

        if (targetDesktopId) {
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
          // flushSync: adds a new PTY process from a WS handler — paint now.
          flushSync(() => {
            addProcess(targetDesktopId, process);
          });
        }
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
              if (desktop.foregroundProcessId === p.id) {
                setForeground(desktop.id, null);
              }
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
    unsubscribes.push(...subscribeInlineSpawnEvents());
    unsubscribes.push(...exec.subscribeTerminalEvents());
    unsubscribes.push(...hist.subscribeHistoryEvents());
    unsubscribes.push(...unverified.subscribe());
  }

  function cleanup() {
    unsubscribes.forEach((unsub) => unsub());
    unsubscribes = [];
    executionToProcess.clear();
    createdThisPage.clear();
    failedConnects.clear();
    liveInlinePtySessions.clear();
    for (const executionId of [...pendingInlineSpawns.keys()]) clearInlineSpawn(executionId);
    abandonedInlineSpawns.clear();
    processStates = new Map();
    desktops = [];
    activeDesktopId = null;
    // Everything else this store remembers goes too. Leaving these behind meant a re-initialize
    // showed the OLD Detached entries beside an empty tab set, and any queued agent or overlay
    // restore was opened by the OverlayManager against whichever desktop id happened to reappear
    // — while its sweep reads "in neither list" as "shut down and kill the agents".
    detachedDesktops = [];
    pendingAgentRestores = new Map();
    pendingOverlayRestores = new Map();
    restore.reset();
    unverified.reset();
    restoreStatus.reset();
  }

  return {
    get desktops() { return desktops; },
    get activeDesktopId() { return activeDesktopId; },
    get activeDesktop() { return activeDesktop; },
    get activeSessionId() { return activeSessionId; },
    get activeForegroundProcess() { return activeForegroundProc; },
    get ptyProcesses() { return ptyProcesses; },
    get activePtyProcess() { return activePtyProcess; },
    get activePtySessionId() { return activePtySessionId; },
    get backgroundedPtyProcesses() { return backgroundedPtyProcesses; },
    get detachedPtyProcesses() { return detachedPtyProcesses; },
    get executions() { return executions; },
    executionsForDesktop,
    get isExecuting() { return isExecuting; },
    get activeExecutionIds() { return activeExecutionIds; },
    get isSessionReady() { return isSessionReady; },
    get currentExecution() { return currentExecution; },
    get history() { return history; },
    get inputBuffer() { return inputBuffer; },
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
    shutdownDesktop,
    get detachedDesktops() {
      return detachedDesktops;
    },
    setActiveDesktop: core.setActiveDesktop,
    cycleDesktop: core.cycleDesktop,
    setActiveDesktopByIndex: core.setActiveDesktopByIndex,
    reorderDesktops: core.reorderDesktops,
    renameDesktop: core.renameDesktop,
    createPowerShellProcess: proc.createPowerShellProcess,
    createAndConnectProcess: proc.createAndConnectProcess,
    createPtyProcess: proc.createPtyProcess,
    backgroundProcess: proc.backgroundProcess,
    foregroundProcess: proc.foregroundProcess,
    killProcess: proc.killProcess,
    closePtySession: proc.closePtySession,
    detachPtySession: proc.detachPtySession,
    reattachPtySession: proc.reattachPtySession,
    renamePtySession: proc.renamePtySession,
    backgroundPtySession: proc.backgroundPtySession,
    foregroundPtySession: proc.foregroundPtySession,
    foregroundNextProcess: proc.foregroundNextProcess,
    backgroundForegroundProcess: proc.backgroundForegroundProcess,
    killForegroundProcess: proc.killForegroundProcess,
    killAllProcesses: proc.killAllProcesses,
    execute: exec.execute,
    /** The tab a command typed now is for — capture at the keypress, before any await. */
    captureExecutionTarget: exec.captureTarget,
    /** The process a captured target names, or undefined once its tab is gone. */
    resolveExecutionTarget: exec.resolveTarget,
    /** `execute` on a captured target instead of whatever is active when it is called. */
    executeOn: exec.executeOn,
    createPtyExecutionOn: exec.createPtyExecutionOn,
    reportDroppedCommand: exec.reportDroppedCommand,
    cancel: exec.cancel,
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
    clear: exec.clear,
    setInput: exec.setInput,
    markBackgrounded: exec.markBackgrounded,
    addSystemInfo: exec.addSystemInfo,
    addSystemError: exec.addSystemError,
    createAiExecution: exec.createAiExecution,
    updateAiExecution: exec.updateAiExecution,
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
    /** Re-issues the attach for a session frozen by `pty:unverified`. */
    retryUnverifiedSession: unverified.retry,
    /** True while a session is frozen by an unverified report — the pane must not read as live. */
    isSessionUnverified: unverified.isFrozen,
    /** An inline PTY spawn in flight, so a remount adopts it rather than spawning twice. */
    registerInlineSpawn,
    getPendingInlineSpawn,
    onInlineSpawnFailed,
    onInlineSpawnResent,
    /** The server-side process an execution block is still running, if any — see DesktopContext. */
    getLiveInlinePtySession: ctx.getLiveInlinePtySession,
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
    findDesktopForNotificationSource
  };
}

export const desktopStore = createDesktopStore();
