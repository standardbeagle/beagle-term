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
import { send, on } from '$lib/stores/messages';
import { environmentStore } from '$lib/stores/environment.svelte';
import { connectionKeyFromUri } from '$lib/stores/connection.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { interruptions, describeLostSession } from '$lib/stores/interruptions.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { processStore } from '$lib/stores/process.svelte';
import type { Desktop, DesktopProcess, ProcessSource } from '$lib/types/desktop';
import type { ConnectionKind } from '$lib/types/session-models';
import type { TerminalOutput, PtyCreatedPayload, PtyExitedPayload, PtyBackgroundedPayload, PtyForegroundedPayload } from '$lib/types';
import { createDefaultTabState, type DesktopContext, type PendingAgentRestore,
  type PendingOverlayRestore, type RecordedAgentSession, type RecordedPtySession,
  type DesktopAttachmentWire, type DetachedDesktop, type TabState } from './desktop-shared';
import { rebuildExecutionsFromHistory, type HistoryEntryWire } from '$lib/utils/transcript-restore';
import { createDesktopCore } from './desktop-core.svelte';
import { createProcessState } from './process-state.svelte';
import { createExecutionActions } from './execution-actions.svelte';
import { createHistoryStore } from './history-store.svelte';
import { widgetPanelStore } from './widget-panels.svelte';

const MAX_OUTPUTS = 10000;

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

  let processStates = $state<Map<string, TabState>>(new Map());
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
  const connectionStatus = $derived(
    activeForegroundProc?.connectionStatus ?? sessionManagerStore.connectingMessage ?? null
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

  function removeProcess(desktopId: string, processId: string) {
    updateDesktop(desktopId, (d) => ({
      ...d,
      processes: d.processes.filter((p) => p.id !== processId),
      foregroundProcessId: d.foregroundProcessId === processId ? null : d.foregroundProcessId
    }));
    processStates.delete(processId);
    send('desktop:removeProcess', { processId });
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
      isForeground: true
    };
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
    send('desktop:addProcess', { desktopId, process: backendProcessPayload(process) });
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
    getDesktops: () => desktops,
    setDesktops: (v) => { desktops = v; },
    getActiveDesktopId: () => activeDesktopId,
    setActiveDesktopId: (v) => { activeDesktopId = v; },
    getActiveDesktop: () => activeDesktop,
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
    getForegroundProcessId: () => foregroundProcessId,
    getActiveSessionId: () => activeSessionId,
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
    findDesktopIdByProcessId,
    appendOutputToExecution,
    findProcessBySessionId,
    findProcessBySessionManagerId
  };

  // --- Create sub-stores ---

  const core = createDesktopCore(ctx);
  ctx.persistDesktops = core.persistDesktops;
  const proc = createProcessState(ctx);
  const exec = createExecutionActions(ctx);
  const hist = createHistoryStore(ctx);

  // --- Initialization: restore persisted desktops ---

  /**
   * Renders the backend's authoritative layout (from desktop:restored) into the
   * frontend, then re-bootstraps live sessions for restored PowerShell processes.
   * Dead/non-restorable processes (PTYs, exited) are filtered out AND removed from
   * the backend so its persisted membership converges to what we render.
   */
  /**
   * Ends everything a desktop is running, then forgets it. The irreversible counterpart to
   * detaching.
   *
   * <p>Driven from here rather than the backend because halting needs live session ids, and the
   * layout only persists process ids — it knows a desktop HAD a PowerShell process, not which
   * session manager is currently behind it.</p>
   *
   * <p>A detached desktop can be shut down too, which is the point of the reconnect list: its
   * processes are not loaded in this window, so there is nothing local to stop and the recorded
   * rows go with the desktop. Its sessions are then reaped by the daemon as unowned.</p>
   */
  function shutdownDesktop(id: string) {
    const desktop = desktops.find((d) => d.id === id);

    if (desktop) {
      // Order matters: stop the work before the layout forgets which work it was.
      for (const process of desktop.processes) {
        if (process.sessionId) send('closeSession', { sessionId: process.sessionId });
        // Disconnecting the session manager is what actually ends the runspace and everything
        // running under it; closing the session alone leaves the manager holding it.
        if (process.sessionManagerId) {
          send('sm:disconnect', { sessionManagerId: process.sessionManagerId });
        }
      }
      widgetPanelStore.closeDesktop(id);
    }

    core.forgetDesktop(id);
  }

  function renderRestoredLayout(restorePayload: { desktops: any[] }) {
    if (!restorePayload.desktops || restorePayload.desktops.length === 0) return;

    const seenDesktopIds = new Set<string>();
    const seenProcessIds = new Set<string>();
    const droppedProcessIds: string[] = [];
    let activeId: string | null = null;

    const allDesktops = restorePayload.desktops.filter((d: any) => {
      if (seenDesktopIds.has(d.id)) return false;
      seenDesktopIds.add(d.id);
      return true;
    });

    // Detached desktops are still returned by the layout — they keep every process, attachment
    // and layout row they had — but they are not tabs. They are the reconnect list, and their
    // sessions go on running in the daemon until someone shuts them down.
    const uniqueDesktops = allDesktops.filter((d: any) => !d.detachedAt);
    ctx.setDetachedDesktops(
      allDesktops
        .filter((d: any) => !!d.detachedAt)
        .map((d: any) => ({
          id: d.id,
          name: d.name,
          detachedAt: d.detachedAt as string,
          processCount: Array.isArray(d.processes) ? d.processes.length : 0
        }))
    );

    // flushSync: renderRestoredLayout runs inside the `desktop:restored` WS handler, so the
    // restored layout + active-desktop selection must paint now rather than on next interaction.
    flushSync(() => {
    desktops = uniqueDesktops.map((d: any) => {
      if (d.isActive) activeId = d.id;

      let foregroundId: string | null = null;
      const processes = d.processes
        .filter((p: any) => {
          if (seenProcessIds.has(p.id)) return false;
          seenProcessIds.add(p.id);
          return true;
        })
        .map((p: any) => {
          const isPty = p.type === 'pty';
          const resolvedState = isPty ? 'exited' : 'detached';
          if (p.isForeground && !isPty) foregroundId = p.id;
          return {
            id: p.id, sessionId: undefined, type: p.type,
            name: p.name, command: p.command, state: resolvedState,
            sessionManagerId: undefined,
            connectionProfileId: p.connectionProfileId,
            source: p.sourceKind
              ? { kind: p.sourceKind, uri: p.sourceUri ?? undefined, cwd: p.cwd ?? undefined }
              : undefined,
            startedAt: new Date().toISOString(), pid: undefined
          };
        });

      for (const p of processes) if (p.state === 'exited') droppedProcessIds.push(p.id);
      const live = processes.filter((p: any) => p.state !== 'exited');

      const processIds = new Set(live.map((p: any) => p.id));
      if (foregroundId && !processIds.has(foregroundId)) foregroundId = null;
      if (!foregroundId && live.length > 0) foregroundId = live[0].id;

      return {
        id: d.id, name: d.name,
        foregroundProcessId: foregroundId,
        createdAt: d.createdAt ?? new Date().toISOString(),
        processes: live, outputStream: []
      };
    });

    // On restore, prefer the persisted active desktop when it actually has processes
    // — that preserves the user's last-active choice in the common case. Only redirect
    // when the persisted active is genuinely empty: a prior session frequently leaves a
    // freshly created, still-empty desktop as the persisted active one, and reopening
    // into that blank desktop is jarring. Fall back to the first non-empty desktop, then
    // the persisted active, then the first desktop, so we always land somewhere valid.
    const firstNonEmpty = desktops.find((d) => d.processes.length > 0);
    const activeDesktop = desktops.find((d) => d.id === activeId);
    activeDesktopId =
      (activeDesktop && activeDesktop.processes.length > 0 ? activeId : null)
      ?? firstNonEmpty?.id ?? activeId ?? desktops[0]?.id ?? null;
    });

    // Converge the backend's persisted membership to what we render.
    for (const id of droppedProcessIds) send('desktop:removeProcess', { processId: id });

    // Inline PTY sessions the backend recorded for each desktop, keyed by desktop id.
    // The backend returns ONE attachment list per desktop, discriminated by kind. Partitioning it
    // happens here, once, because each kind is brought back a different way: a PTY is reattached
    // in the process id-space, an agent chat through acp:attach, a widget panel by re-binding it
    // to whatever session its owning process ends up with. That dispatch is restore's job — the
    // renderer never sees a kind.
    const recordedPtys = new Map<string, RecordedPtySession[]>();
    const recordedAgents = new Map<string, RecordedAgentSession[]>();

    // The daemon's console history is per SESSION MANAGER, and on a remote host several tabs can
    // share one. The first process to claim a manager's transcript gets it; giving it to every
    // sharer would render the same history on each of their tabs. (Local restore reuses the
    // process id as the session key, so there the claim is always unique.)
    const transcriptClaimed = new Set<string>();

    for (const d of uniqueDesktops) {
      const attachments: DesktopAttachmentWire[] = Array.isArray(d.attachments) ? d.attachments : [];
      if (attachments.length === 0) continue;

      const ptys = attachments
        .filter((a) => (a.kind ?? 'pty') === 'pty')
        .map((a) => ({
          sessionId: a.id,
          command: a.command ?? '',
          ownerProcessId: a.ownerProcessId,
          daemonInstanceId: a.daemonInstanceId
        }));
      if (ptys.length > 0) recordedPtys.set(d.id, ptys);

      // Held until the desktop's session manager resolves below, because reattaching needs the
      // host the agent runs on — the chat has to be reopened against the same session it was
      // started in, not the default one.
      const agents = attachments
        .filter((a) => a.kind === 'acp' || a.kind === 'copilot' || a.kind === 'claude')
        .map((a) => ({
          sessionId: a.id,
          kind: a.kind,
          command: a.command ?? '',
          ownerProcessId: a.ownerProcessId,
          daemonInstanceId: a.daemonInstanceId
        })) as RecordedAgentSession[];
      if (agents.length > 0) recordedAgents.set(d.id, agents);

      // Widget panels need no liveness check — a binding cannot be "gone", only unresolvable —
      // so they are restored immediately. Panels whose owning process has not reconnected yet
      // come back frozen and are adopted by bindSession once it does.
      widgetPanelStore.restore(d.id, attachments, (ownerProcessId) =>
        ownerProcessId
          ? desktops.flatMap((x) => x.processes).find((x) => x.id === ownerProcessId)?.sessionManagerId
          : undefined
      );

      // Editor/viewer overlays are bindings too: the path (and any unsaved draft) is the whole
      // state, and the file is re-read on open, so they queue immediately for the
      // OverlayManager. A record with no path is malformed and dropped.
      const overlayRestores = attachments
        .filter((a): a is DesktopAttachmentWire & { kind: 'editor' | 'viewer' } =>
          a.kind === 'editor' || a.kind === 'viewer')
        .flatMap((a) => {
          const path = typeof a.payload?.path === 'string' ? a.payload.path : null;
          if (!path) return [];
          const draft = a.kind === 'editor' && typeof a.payload?.draft === 'string'
            ? a.payload.draft : undefined;
          return [{ kind: a.kind, path, draft } satisfies PendingOverlayRestore];
        });
      if (overlayRestores.length > 0) {
        pendingOverlayRestores = new Map(pendingOverlayRestores).set(d.id, overlayRestores);
      }
    }

    for (const desktop of desktops) {
      for (const p of desktop.processes) {
        ctx.initProcessState(p.id);
        if (p.state !== 'detached') continue;
        p.state = 'running';

        const src = p.source;
        const isRemote = !!(src && src.kind !== 'local' && src.uri);
        const smKind = (isRemote ? src!.kind : 'local') as ConnectionKind;
        const smUri = isRemote ? src!.uri! : null;

        const recorded = recordedPtys.get(desktop.id);
        const ownsUnattributed = p.id === desktop.foregroundProcessId;

        // Every process reconnects under its OWN key — the persisted, stable process id — so a
        // restore reattaches to the same daemon runspace it had before the reload, preserving
        // that tab's cwd, history and variables.
        //
        // Remote used to do neither half of this: it passed no key (reattaching by
        // connectionUri) and, before even reaching that, adopted any already-connected session
        // manager whose URI matched. Both routed every tab on a host into ONE runspace, which is
        // what made a `cd` in one WSL tab move another tab's prompt. The transport connection is
        // still shared per host — that is the expensive part — but the sessions on it are not.
        sessionManagerStore.createSessionManager(smKind, smUri, undefined, p.id).then((result) => {
          ctx.updateProcess(desktop.id, p.id, (pr) => ({ ...pr, sessionManagerId: result.sessionManagerId }));
          // A widget panel restored against this process was created frozen if its session was
          // not up yet. Now it is, so re-point and thaw it.
          widgetPanelStore.bindSession(desktop.id, p.id, result.sessionManagerId);
          if (isRemote) {
            send('workspace:openTab', { host: smUri!, processId: p.id, sessionManagerId: result.sessionManagerId });
          } else {
            // sessionManagerId travels on the local branch too — see the same pairing in
            // process-state.svelte.ts. It is what registers the session's context under the id
            // the rest of the app names it by; without it a restored local session resolves to
            // nothing, and anything asking where that session is (a SessionScope — /acp, git,
            // a PTY's start directory) fails or lands somewhere else.
            send('createSession', { name: p.name || 'PowerShell', processId: p.id, sessionManagerId: result.sessionManagerId });
          }
          if (recorded) {
            reattachPtySessions(p.id, result.sessionManagerId, recorded, ownsUnattributed);
          }
          if (ownsUnattributed) {
            queueAgentRestores(desktop.id, recordedAgents.get(desktop.id), result.sessionManagerId);
          }
          if (!transcriptClaimed.has(result.sessionManagerId)) {
            transcriptClaimed.add(result.sessionManagerId);
            restoreTranscript(p.id, result.sessionManagerId);
          }
        }).catch((err: Error) => {
          console.error('[desktop] createSessionManager failed on restore:', err.message);
          ctx.updateProcess(desktop.id, p.id, (pr) => ({ ...pr, connectionStatus: `Connection failed: ${err.message}` }));
        });
      }
    }
  }

  // --- Agent chat reattach across reloads ---

  /**
   * A surviving agent chat the backend recorded against a desktop, waiting for its overlay.
   *
   * The store cannot open an overlay itself — overlay state lives in the OverlayManager, which is
   * Svelte context — so restore publishes the intent here and the manager consumes it. That keeps
   * the store free of component concerns and means an overlay created later (a desktop rendered
   * after restore ran) still picks its chats up.
   */
  function queueAgentRestores(
    desktopId: string,
    recorded: RecordedAgentSession[] | undefined,
    sessionManagerId: string
  ) {
    if (!recorded || recorded.length === 0) return;

    // One verification per surface, because each surface has its own journal on the host and its
    // own list/attach pair — acp:list answers nothing about a Copilot session. Both follow the
    // same contract (list, verify, queue the newest), so the mechanism is shared and only the
    // message names differ. A Claude chat has no journal at all — it rides a pipes process in
    // the process:* id-space — so it is verified against the session manager's process list.
    queueKindRestores(desktopId, recorded.filter((r) => (r.kind ?? 'acp') === 'acp'),
      sessionManagerId, 'acp');
    queueKindRestores(desktopId, recorded.filter((r) => r.kind === 'copilot'),
      sessionManagerId, 'copilot');
    queueClaudeRestores(desktopId, recorded.filter((r) => r.kind === 'claude'), sessionManagerId);
  }

  /**
   * Verifies recorded Claude chats against the session manager's live process list and queues
   * the newest survivor. Same contract as queueKindRestores — dead records are forgotten, a
   * timeout keeps them (could not VERIFY is not the same as dead) — but the liveness question
   * goes to `sm:list-processes`, the same answer inline-PTY reattach uses, because a /claude
   * chat IS a process, not a journaled agent session.
   */
  function queueClaudeRestores(
    desktopId: string,
    records: RecordedAgentSession[],
    sessionManagerId: string
  ) {
    if (records.length === 0) return;

    let settled = false;
    const timeoutId = setTimeout(() => finish(null), 15_000);

    const unsub = on<{
      sessionManagerId: string | null;
      processes: Array<{ id: string; state: string }> | null;
    }>('sm:processes', (payload) => {
      if (payload.sessionManagerId !== sessionManagerId) return;
      finish(payload.processes ?? []);
    });

    function finish(processes: Array<{ id: string; state: string }> | null) {
      if (settled) return;
      settled = true;
      clearTimeout(timeoutId);
      unsub();
      if (processes === null) return;

      const alive = new Set(
        processes.filter((p) => p.state !== 'exited' && p.state !== 'stopped').map((p) => p.id)
      );

      const live = records.filter((r) => {
        if (alive.has(r.sessionId)) return true;
        forgetAgentSession(r.sessionId);
        return false;
      });
      if (live.length === 0) return;

      const newest = live[live.length - 1];
      ctx.setPendingAgentRestore(desktopId, {
        sessionId: newest.sessionId,
        kind: 'claude',
        command: newest.command || undefined,
        sessionManagerId
      });
    }

    send('sm:list-processes', { sessionManagerId });
  }

  function queueKindRestores(
    desktopId: string,
    records: RecordedAgentSession[],
    sessionManagerId: string,
    kind: 'acp' | 'copilot'
  ) {
    if (records.length === 0) return;

    let settled = false;
    // A timeout means we could not VERIFY, not that the agents are dead. Give up silently and
    // KEEP the records: a slow reconnect must not permanently delete a running agent from the
    // layout. Same reasoning as the inline-PTY reattach below.
    const timeoutId = setTimeout(() => finish(null), 15_000);

    const unsub = on<{
      sessionManagerId: string | null;
      sessions: Array<{ sessionId: string; exited?: boolean }> | null;
    }>(`${kind}:sessions`, (payload) => {
      if (payload.sessionManagerId !== sessionManagerId) return;
      finish(payload.sessions ?? []);
    });

    function finish(sessions: Array<{ sessionId: string; exited?: boolean }> | null) {
      if (settled) return;
      settled = true;
      clearTimeout(timeoutId);
      unsub();
      if (sessions === null) return;

      const alive = new Set(sessions.filter((x) => !x.exited).map((x) => x.sessionId));

      // Records whose agent is gone are dropped now rather than reopened as a chat that can
      // never connect — otherwise a dead record reattaches, fails, and comes back every reload.
      const live = records.filter((r) => {
        if (alive.has(r.sessionId)) return true;
        forgetAgentSession(r.sessionId);
        return false;
      });
      if (live.length === 0) return;

      // The overlay holds one chat of each kind per desktop, so only one can be restored. This
      // picks the most recently CREATED (the backend orders these by created_at) — which is not
      // necessarily the one the user was last talking to, if they went back to an older chat
      // before reloading. Living with that for now: the server does track lastActivity in
      // AgentSessionJournal, so ordering on it is a matter of adding the field to the
      // list payload if this turns out to matter.
      //
      // The others stay recorded and keep running — they are NOT closed here, because ending an
      // agent is a decision only the user makes. They are also unreachable until one of them
      // becomes the newest live record, which is a real gap, not a design.
      const newest = live[live.length - 1];
      ctx.setPendingAgentRestore(desktopId, {
        sessionId: newest.sessionId,
        kind,
        command: newest.command || undefined,
        sessionManagerId
      });
    }

    send(`${kind}:list`, { sessionManagerId });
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
    const processId = ctx.getExecutionProcess(executionId);
    if (!processId) return;
    const desktopId = ctx.findDesktopIdByProcessId(processId);
    if (!desktopId) return;

    const owner = desktops
      .find((d) => d.id === desktopId)
      ?.processes.find((p) => p.id === processId);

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
  }

  /** Drops a recorded inline PTY session once it exits, is killed, or fails to reattach. */
  function forgetInlinePtySession(sessionId: string) {
    send('desktop:forgetAttachment', { id: sessionId });
  }

  /**
   * Refills a restored PowerShell tab's transcript from the daemon's console history.
   *
   * The runspace reattach brings back the session's variables and cwd; this brings back the
   * visible record of what ran there — commands, their rich output, exit codes — which
   * previously existed only server-side, so every reload opened onto a blank scrollback.
   *
   * Fills only an EMPTY transcript: by the time a slow reply lands the user may have run
   * something, and history must never clobber the present. No timeout cleanup is needed — a
   * reply that never comes leaves the tab as it already was.
   */
  function restoreTranscript(processId: string, sessionManagerId: string) {
    const unsub = on<{ sessionManagerId: string | null; entries: HistoryEntryWire[] | null }>(
      'sm:history',
      (payload) => {
        if (payload.sessionManagerId !== sessionManagerId) return;
        unsub();
        if (!Array.isArray(payload.entries) || payload.entries.length === 0) return;

        const rebuilt = rebuildExecutionsFromHistory(payload.entries, sessionManagerId, sessionManagerId);
        if (rebuilt.length === 0) return;

        // flushSync: this runs inside the sm:history WS handler, so the restored transcript
        // must paint now rather than on the next user interaction.
        flushSync(() => {
          ctx.updateProcessState(processId, (state) => {
            if (state.executions.length > 0) return;
            state.executions = rebuilt;
          });
        });
      }
    );

    send('sm:get-history', { sessionManagerId });
  }

  /**
   * Reattaches the inline PTYs a desktop had before the reload.
   *
   * Liveness is confirmed against the session manager first: a recorded session whose
   * process died while the GUI was away must be forgotten, not rendered as a terminal
   * that never produces output. Uniform across local/WSL/SSH — `sm:listProcesses` goes
   * through the bridge, so there is no per-transport branch here.
   */
  function reattachPtySessions(
    ownerProcessId: string,
    sessionManagerId: string,
    recorded: Array<{
      sessionId: string;
      command: string;
      ownerProcessId?: string | null;
      daemonInstanceId?: string | null;
    }>,
    isDesktopFallbackOwner: boolean
  ) {
    // Claim only this process's records. A record with no owner (written before the
    // owner was known) falls to the desktop's foreground process, so two PowerShell
    // processes on one desktop can't both resurrect the same terminal.
    const mine = recorded.filter((r) =>
      r.ownerProcessId ? r.ownerProcessId === ownerProcessId : isDesktopFallbackOwner
    );
    if (mine.length === 0) return;

    let settled = false;
    // A timeout means we could not VERIFY, which is not the same as "dead". Give up
    // silently and keep the records: a slow reconnect must not delete the user's
    // terminals from the layout permanently.
    const timeoutId = setTimeout(() => finish(null), 15_000);

    const unsub = on<{
      sessionManagerId: string | null;
      processes: Array<{ id: string; kind: string; state: string; name: string }> | null;
    }>('sm:processes', (payload) => {
      if (payload.sessionManagerId !== sessionManagerId) return;
      finish(payload.processes ?? []);
    });

    function finish(processes: Array<{ id: string; state: string }> | null) {
      if (settled) return;
      settled = true;
      clearTimeout(timeoutId);
      unsub();
      if (processes === null) return;

      const alive = new Set(
        processes.filter((p) => p.state !== 'exited' && p.state !== 'stopped').map((p) => p.id)
      );

      // flushSync: this runs inside the sm:processes WS handler, so the restored
      // terminals must paint now rather than on the next user interaction.
      // Which daemon are we actually talking to now? A recorded session that is not alive means
      // one of two opposite things, and only this can separate them:
      //   - same daemon  -> the process really exited while we were away. Forget it, or dead
      //                     tiles accumulate forever.
      //   - different    -> the daemon restarted and took EVERY session with it. These are
      //                     casualties, not exits. Keeping them is the whole point: the previous
      //                     behaviour deleted the linkage row for each one, so a restart silently
      //                     erased the desktop's contents and they eroded to nothing over time.
      // Unknown on either side means we cannot prove a restart, so we keep the old behaviour
      // rather than resurrect tiles we have no evidence for.
      const currentDaemon = sessionManagerStore.getSessionManager(sessionManagerId)?.daemonInstanceId;
      const lost: string[] = [];

      flushSync(() => {
        for (const rec of mine) {
          if (!alive.has(rec.sessionId)) {
            const owningDaemon = rec.daemonInstanceId ?? null;
            const daemonRestarted =
              owningDaemon !== null && currentDaemon != null && owningDaemon !== currentDaemon;

            if (daemonRestarted) {
              lost.push(rec.sessionId);
              // Render the loss where the terminal was. Keeping the record without showing
              // anything would leave the pane silently missing, which is the behaviour this
              // whole change exists to remove.
              exec.createLostSessionExecution(
                ownerProcessId,
                rec.command || '(session)',
                `${describeLostSession('daemon-restarted')} — ${rec.command || 'session'}`
              );
              continue;
            }
            forgetInlinePtySession(rec.sessionId);
            continue;
          }
          // Adopt before rendering: this page never spawned the process, so without
          // an entry the terminal's foreground/input/resize calls no-op and route to
          // the default session manager instead of this desktop's host.
          processStore.adoptProcess(rec.sessionId, sessionManagerId, rec.command || '');
          exec.createPtyExecutionForProcess(ownerProcessId, rec.command || '(reattached)', {
            args: [],
            attachSessionId: rec.sessionId,
            sessionManagerId
          });
        }
      });

      if (lost.length > 0) {
        interruptions.report({ sessionManagerId, sessionIds: lost, reason: 'daemon-restarted' });
      }
    }

    send('sm:list-processes', { sessionManagerId });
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

    const unsubs: (() => void)[] = [];

    // One-shot initial render + session re-bootstrap.
    const restoreUnsub = on<{ desktops: any[] }>('desktop:restored', (restorePayload) => {
      restoreUnsub();
      renderRestoredLayout(restorePayload);
    });
    unsubs.push(restoreUnsub);

    // Adopt active session managers (so the sidebar shows connection info without
    // waiting for sm:connect round-trips), then request the authoritative layout.
    let activeListTimeoutId: ReturnType<typeof setTimeout> | null = null;
    const activeListUnsub = on<{
      sessionManagers: Array<{ sessionManagerId: string; connectionKind: string; connectionUri: string | null }>;
    }>('sm:active-list', (payload) => {
      if (activeListTimeoutId !== null) {
        clearTimeout(activeListTimeoutId);
        activeListTimeoutId = null;
      }
      activeListUnsub();

      for (const sm of payload.sessionManagers) {
        if (sm.connectionUri) {
          sessionManagerStore.adoptSessionManager({
            id: sm.sessionManagerId,
            connectionKind: sm.connectionKind as ConnectionKind,
            connectionUri: sm.connectionUri,
            cwd: '',
            env: {},
            shellPath: '',
            state: 'connected'
          });
        }
      }

      send('desktop:restore', {});
    });
    unsubs.push(activeListUnsub);

    send('sm:list-active', {});

    activeListTimeoutId = setTimeout(() => {
      activeListTimeoutId = null;
      activeListUnsub();
      send('desktop:restore', {});
    }, 5000);

    return unsubs;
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
        if (payload.processId) {
          for (const desktop of desktops) {
            const pending = desktop.processes.find((p) => p.id === payload.processId);
            if (pending) {
              removeProcess(desktop.id, pending.id);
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
            removeProcess(candidates[0].desktopId, candidates[0].processId);
          } else if (candidates.length > 1) {
            console.warn(
              `[workspace:error] ${payload.host}: ${candidates.length} tabs are connecting to ` +
              `this host and the error names none of them — leaving them in place`);
          }
        }
        console.error(`[workspace:error] ${payload.host}: ${payload.error}`);
        alert(`Workspace connection failed: ${payload.error}`);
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
              if (pending.sessionId) return;
              // flushSync: sets sessionId (gates input readiness) from a WS handler — paint now.
              flushSync(() => {
                updateProcess(desktop.id, pending.id, (p) => ({ ...p, sessionId: payload.sessionId }));
              });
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
            // Derive the connection kind from the host URI scheme so the remote
            // source persists — otherwise this attached remote session falls back
            // to local on restart (same bug as createPowerShellProcess).
            const host = payload.host;
            const sourceKind: ProcessSource['kind'] =
              host.startsWith('wsl://') ? 'wsl'
              : host.startsWith('ssh://') ? 'ssh'
              : host.startsWith('docker://') ? 'docker'
              : 'workspace';
            const process: DesktopProcess = {
              id: processId, sessionId: payload.sessionId, type: 'powershell',
              name: payload.name || 'Attached Session',
              command: payload.name || 'Attached Session',
              state: 'running',
              source: { kind: sourceKind, uri: host, cwd: payload.cwd },
              startedAt: new Date().toISOString()
            };
            // flushSync: adds an attached session process from a WS handler — paint now.
            const targetDesktopId = payload.desktopId;
            flushSync(() => {
              addProcess(targetDesktopId, process);
            });
            send('getEnvironment', { sessionId: payload.sessionId });
            send('getHistory', { sessionId: payload.sessionId });
          }
        }
      })
    );

    unsubs.push(
      on<{ error: string; processId?: string }>('session:error', (payload) => {
        if (payload.processId) {
          for (const desktop of desktops) {
            const pending = desktop.processes.find((p) => p.id === payload.processId);
            if (pending) {
              flushSync(() => {
                removeProcess(desktop.id, pending.id);
              });
              break;
            }
          }
        } else {
          // Legacy fallback — first local pending process.
          for (const desktop of desktops) {
            const pending = desktop.processes.find((p) => {
              if (p.type !== 'powershell' || p.state !== 'running' || p.sessionId) return false;
              const sm = p.sessionManagerId ? sessionManagerStore.getSessionManager(p.sessionManagerId) : undefined;
              return !sm || sm.connectionKind === 'local';
            });
            if (pending) {
              flushSync(() => {
                removeProcess(desktop.id, pending.id);
              });
              break;
            }
          }
        }
        console.error(`[session:error] ${payload.error}`);
        alert(`Session failed to start: ${payload.error}`);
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
                const procSm = p.sessionManagerId ? sessionManagerStore.getSessionManager(p.sessionManagerId) : undefined;
                if (p.state !== 'exited' && connectionKeyFromUri(procSm?.connectionUri ?? undefined) === payload.connectionKey) {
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

        const targetDesktopId = payload.desktopId || activeDesktopId;

        // Bind to a pending PTY (created but awaiting its sessionId) ONLY within the desktop this
        // event targets. Scanning every desktop for "the first pending PTY" let a pty:created for
        // desktop B claim a pending process on desktop A, so two quick starts could swap sessionIds
        // — input/kill would then hit the wrong PTY. Prefer an exact correlationId match.
        const targetDesktop = targetDesktopId
          ? desktops.find((d) => d.id === targetDesktopId)
          : undefined;
        if (targetDesktop) {
          const pending =
            (payload.correlationId
              ? targetDesktop.processes.find(
                  (p) => p.type === 'pty' && p.state === 'running' && !p.sessionId
                    && p.correlationId === payload.correlationId
                )
              : undefined)
            ?? targetDesktop.processes.find(
              (p) => p.type === 'pty' && p.state === 'running' && !p.sessionId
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
              removeProcess(desktopId, processId);
              if (fallbackId) {
                setForeground(desktopId, fallbackId);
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
    const restoreUnsubs = initializeDesktops(options);
    unsubscribes.push(...restoreUnsubs);
    unsubscribes.push(...subscribeLifecycleEvents());
    unsubscribes.push(...exec.subscribeTerminalEvents());
    unsubscribes.push(...hist.subscribeHistoryEvents());
  }

  function cleanup() {
    unsubscribes.forEach((unsub) => unsub());
    unsubscribes = [];
    executionToProcess.clear();
    processStates = new Map();
    desktops = [];
    activeDesktopId = null;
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
    persistDesktops: core.persistDesktops,
    createDesktop: core.createDesktop,
    /** Detaches: the tab closes, the work keeps running, the desktop joins the reconnect list. */
    closeDesktop: core.closeDesktop,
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
    cancel: exec.cancel,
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
