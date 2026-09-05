/**
 * The restore pipeline: renders the backend's authoritative layout (`desktop:restored`, or one
 * desktop from `desktop:reattached`) into the store, then re-bootstraps live sessions — the
 * PowerShell runspace behind each process, the inline PTYs and agent chats recorded against the
 * desktop, and the transcript — verifying each recorded session against the daemon that owns it.
 *
 * Split out of `desktop.svelte.ts` (see `.claude/rules/god-objects.md`): the pipeline reads and
 * writes desktop state only through `DesktopContext`, and everything it needs from the facade is
 * handed in as `RestoreDeps`, so the facade keeps the public API and this module keeps the
 * mechanism.
 *
 * Two entry conditions, one function. A reload renders EVERY desktop cold — nothing local
 * survived. A reattach (`only`) renders ONE desktop into a page that may still hold that desktop's
 * live state: detaching keeps its process state, session managers and inline PTY bindings by
 * design (closing a tab is a detach, not a shutdown), so re-running the cold bootstrap on top of
 * it connected a second session manager under the same key and appended a second PTY block for
 * every recorded terminal, which then took the first one over. `rememberDetached` records what the
 * page still holds when a tab is detached, and the reattach path rebinds to it instead — the cold
 * path runs only when that memory is missing or its session managers are gone.
 */
import { flushSync } from 'svelte';
import { send, on, onConnectionChange } from '$lib/stores/messages';
import { correlationOf, tryRequest } from '$lib/stores/rpc';
import { connectionKeyFromUri } from '$lib/stores/connection.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { interruptions, describeLostSession } from '$lib/stores/interruptions.svelte';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import { processStore } from '$lib/stores/process.svelte';
import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
import type { Desktop } from '$lib/types/desktop';
import type { ConnectionKind } from '$lib/types/session-models';
import type {
  DesktopAttachmentWire, DesktopContext, PendingOverlayRestore, RecordedAgentSession,
  RecordedPtySession
} from './desktop-shared';
import {
  rebuildExecutionsFromHistory,
  type HistoryEntryWire,
  type HistoryRecoveryWire
} from '$lib/utils/transcript-restore';

/**
 * Can we PROVE the daemon that owned a recorded session is not the one we are talking to now?
 *
 * A recorded session missing from the live list means one of two opposite things: it exited
 * while the GUI was away (forget it, or dead tiles accumulate), or the daemon that owned it is
 * gone and took every session with it (keep it, and say so). Unknown on either side means a
 * restart cannot be proven, which keeps the old forget-on-missing behaviour for pre-migration
 * rows rather than resurrecting stale tiles.
 */
export function daemonRestartedSince(
  owningDaemon: string | null | undefined,
  currentDaemon: string | null | undefined
): boolean {
  return owningDaemon != null && currentDaemon != null && owningDaemon !== currentDaemon;
}

/**
 * Places `desktop` among `tabs` by the backend's sortOrder — before the first tab whose order is
 * greater, else last. A tab with no known order was created locally this session, which the
 * backend numbers after everything it already had, so it counts as greater than any recorded
 * order: a desktop detached before it was created comes back in front of it.
 */
export function insertBySortOrder(tabs: Desktop[], desktop: Desktop): Desktop[] {
  const order = desktop.sortOrder;
  if (order === undefined) return [...tabs, desktop];
  const idx = tabs.findIndex((t) => t.sortOrder === undefined || t.sortOrder > order);
  if (idx === -1) return [...tabs, desktop];
  return [...tabs.slice(0, idx), desktop, ...tabs.slice(idx)];
}

/** Silence budget for one `desktop:restore` attempt. Restarted by `rpc:progress`. */
export const RESTORE_TIMEOUT_MS = 15_000;

/**
 * Attempts at the root request before the window gives up and shows a retry surface.
 *
 * This is the ONE step whose failure has no partial outcome: without a layout there are no tabs,
 * no processes and nothing to attach to, so a lost reply used to leave a blank window with a
 * connected status bar and no way back short of a reload.
 */
export const RESTORE_MAX_ATTEMPTS = 3;

/** Backoff before each retry, indexed by the attempt just failed. */
export const RESTORE_RETRY_DELAYS_MS = [500, 1500];

/** Silence budget for one liveness list (`sm:list-processes`, `acp:list`, `copilot:list`). */
export const VERIFY_TIMEOUT_MS = 15_000;

/** The live bindings a detached desktop's processes had when their tab went away. */
interface DetachedProcessBinding {
  sessionId?: string;
  sessionManagerId?: string;
}

export interface RestoreDeps {
  ctx: DesktopContext;
  exec: {
    createPtyExecutionForProcess(
      processId: string,
      command: string,
      ptyInfo: { command?: string; args: string[]; attachSessionId?: string; sessionManagerId?: string }
    ): string | null;
    createLostSessionExecution(
      processId: string,
      command: string,
      message: string,
      lostSessionId?: string
    ): string | null;
  };
  /** Tracks a one-shot subscription so cleanup() can drop it if its reply never comes. */
  trackUntilFired(unsub: () => void): () => void;
  /** Hands editor/viewer overlays to the OverlayManager (reactive state lives in the facade). */
  queueOverlayRestores(desktopId: string, restores: PendingOverlayRestore[]): void;
  forgetAgentSession(sessionId: string): void;
  forgetInlinePtySession(sessionId: string): void;
}

export function createDesktopRestore(deps: RestoreDeps) {
  const { ctx, exec, trackUntilFired } = deps;

  /**
   * desktopId → processId → what that process was bound to when its tab was detached IN THIS
   * PAGE. Consumed by the reattach path; a reload empties it, which is exactly when the cold
   * path is right.
   */
  const detachedBindings = new Map<string, Map<string, DetachedProcessBinding>>();

  /**
   * What the backend last recorded against each desktop, kept after the render.
   *
   * A reconnect must re-verify the attachments of the desktops it affects WITHOUT asking for the
   * whole layout again — a second cold bootstrap would re-render every tab and re-run every
   * attach, which is the duplicate-block problem the warm path exists to avoid. Keeping the
   * records here is what makes the re-verify a warm operation.
   */
  const recordedByDesktop = new Map<string, {
    ptys: RecordedPtySession[];
    agents: RecordedAgentSession[];
  }>();

  /** Last state seen per connection key, so `connected` can be read as "re-connected". */
  const lastConnectionState = new Map<string, string>();

  /** Records a desktop's live process bindings as its tab is detached. */
  function rememberDetached(desktop: Desktop) {
    const bindings = new Map<string, DetachedProcessBinding>();
    for (const p of desktop.processes) {
      bindings.set(p.id, { sessionId: p.sessionId, sessionManagerId: p.sessionManagerId });
    }
    detachedBindings.set(desktop.id, bindings);
  }

  /** Drops a detached desktop's remembered bindings — it was shut down, or reattached cold. */
  function forgetDetached(desktopId: string) {
    detachedBindings.delete(desktopId);
  }

  /**
   * The bindings a reattach can rebind to, if every one of them is still backed by a connected
   * session manager. A partial answer is no answer: rebinding half a desktop and cold-starting
   * the rest would run the two paths against one process list.
   */
  function takeWarmBindings(desktopId: string): Map<string, DetachedProcessBinding> | undefined {
    const bindings = detachedBindings.get(desktopId);
    if (!bindings) return undefined;
    detachedBindings.delete(desktopId);
    for (const b of bindings.values()) {
      if (!b.sessionManagerId) return undefined;
      if (sessionManagerStore.getSessionManager(b.sessionManagerId)?.state !== 'connected') {
        return undefined;
      }
    }
    return bindings;
  }

  /**
   * @param only When set, renders ONE desktop (a `desktop:reattached` reply) into the existing
   * tab set instead of replacing it: the other tabs keep their live sessions, the Detached list
   * loses only that entry, and the re-bootstrap below runs for that desktop alone — or not at
   * all, when this page still holds the desktop's live state from detaching it.
   */
  function renderRestoredLayout(restorePayload: { desktops: any[] }, opts: { only?: string } = {}) {
    if (!restorePayload.desktops || restorePayload.desktops.length === 0) return;
    const only = opts.only;
    if (only && !restorePayload.desktops.some((d: any) => d.id === only)) return;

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

    /**
     * Rewrites the Detached list for this render. Called from INSIDE the flushSync that writes
     * the tabs, because the two writes are one transition: `flushSync` flushes the effects
     * already queued before it runs its callback, so removing the Detached entry first left the
     * desktop in NEITHER list for one flush — which the OverlayManager reads as "shut down" and
     * answers by closing the desktop's chats and dropping its overlay. The tab then came back
     * without its /claude chat. `core.reattachDesktop` avoids the same gap across the round trip
     * by keeping the entry marked pending; this closes it across the render.
     */
    function applyDetachedList() {
      if (only) {
        // A single reattached desktop: it leaves the Detached list; nothing else there changes.
        // Unless the backend still reports it detached — then it stays, no longer marked pending.
        const isTab = uniqueDesktops.some((d: any) => d.id === only);
        ctx.setDetachedDesktops(
          isTab
            ? ctx.getDetachedDesktops().filter((d) => d.id !== only)
            : ctx.getDetachedDesktops().map((d) => (d.id === only ? { ...d, reattaching: false } : d))
        );
        return;
      }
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
    }

    // Warm reattach: this page detached the desktop and still holds its process state, session
    // managers and inline PTY bindings. The tab is rebuilt from the backend's record, but the
    // sessions behind it are rebound, not reconnected, and the attachments are not re-verified
    // — their blocks, panels and overlays never went away.
    const warm = only ? takeWarmBindings(only) : undefined;

    let renderedOnly = false;
    // flushSync: renderRestoredLayout runs inside the `desktop:restored` WS handler, so the
    // restored layout + active-desktop selection must paint now rather than on next interaction.
    flushSync(() => {
      applyDetachedList();
      const rendered = uniqueDesktops.map((d: any) => {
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
          sortOrder: typeof d.sortOrder === 'number' ? d.sortOrder : undefined,
          foregroundProcessId: foregroundId,
          createdAt: d.createdAt ?? new Date().toISOString(),
          processes: live, outputStream: []
        } satisfies Desktop;
      });
      if (only) {
        // The reattached desktop goes where a reload would put it — at its sortOrder among the
        // tabs already open — not at the end. And it is only activated if it actually rendered:
        // a reply naming a desktop the backend still reports detached renders nothing, and
        // activating an id that is not a tab leaves the window on a desktop nobody can see.
        const others = ctx.getDesktops().filter((d) => d.id !== only);
        ctx.setDesktops(rendered.length > 0 ? insertBySortOrder(others, rendered[0]) : others);
        if (rendered.length > 0) {
          ctx.setActiveDesktopId(only);
          renderedOnly = true;
        }
        return;
      }
      ctx.setDesktops(rendered);

      // On restore, prefer the persisted active desktop when it actually has processes
      // — that preserves the user's last-active choice in the common case. Only redirect
      // when the persisted active is genuinely empty: a prior session frequently leaves a
      // freshly created, still-empty desktop as the persisted active one, and reopening
      // into that blank desktop is jarring. Fall back to the first non-empty desktop, then
      // the persisted active, then the first desktop, so we always land somewhere valid.
      const firstNonEmpty = rendered.find((d) => d.processes.length > 0);
      const activeDesktop = rendered.find((d) => d.id === activeId);
      ctx.setActiveDesktopId(
        (activeDesktop && activeDesktop.processes.length > 0 ? activeId : null)
        ?? firstNonEmpty?.id ?? activeId ?? rendered[0]?.id ?? null);
    });

    // The backend's active flag has to follow: the reply does not make the reattached desktop
    // active on the host, and a reload lands on whichever desktop the backend last recorded.
    if (renderedOnly) send('desktop:setActive', { id: only });

    // Converge the backend's persisted membership to what we render.
    for (const id of droppedProcessIds) send('desktop:removeProcess', { processId: id });

    if (warm) {
      rebindWarm(only!, warm);
      return;
    }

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

    const targets = only ? uniqueDesktops.filter((d: any) => d.id === only) : uniqueDesktops;
    for (const d of targets) {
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
          ? ctx.getDesktops().flatMap((x) => x.processes).find((x) => x.id === ownerProcessId)?.sessionManagerId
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
      if (overlayRestores.length > 0) deps.queueOverlayRestores(d.id, overlayRestores);
    }

    const tabs = ctx.getDesktops();
    for (const desktop of (only ? tabs.filter((d) => d.id === only) : tabs)) {
      // Kept past the render so a reconnect can re-verify this desktop without re-bootstrapping.
      recordedByDesktop.set(desktop.id, {
        ptys: recordedPtys.get(desktop.id) ?? [],
        agents: recordedAgents.get(desktop.id) ?? []
      });

      for (const p of desktop.processes) {
        ctx.initProcessState(p.id);
        if (p.state !== 'detached') continue;
        // Through the context, inside a flushSync, like every other write here. Mutating the
        // $state proxy in place left the process rendering as `detached` until the connect's
        // `.then` reassigned it — imperceptible on a warm local connect, seconds on a cold SSH
        // one, and invisible to the rule that requires the write to paint from a WS handler.
        flushSync(() => {
          ctx.updateProcess(desktop.id, p.id, (pr) => ({ ...pr, state: 'running' }));
        });
        connectProcess(desktop.id, p.id, transcriptClaimed);
      }
    }
  }

  /**
   * Brings up one restored process's session and everything hanging off it.
   *
   * Split out of the render loop because three callers need exactly this: the cold restore, the
   * user's Retry after a failed connect (F9 — a failure used to be placeholder text in a disabled
   * textarea, with nothing that could ever try again), and a transport reconnect (contract C4).
   *
   * Every process reconnects under its OWN key — the persisted, stable process id — so a restore
   * reattaches to the same daemon runspace it had before the reload, preserving that tab's cwd,
   * history and variables. Remote used to do neither half of this: it passed no key (reattaching
   * by connectionUri) and, before even reaching that, adopted any already-connected session
   * manager whose URI matched. Both routed every tab on a host into ONE runspace, which is what
   * made a `cd` in one WSL tab move another tab's prompt. The transport connection is still
   * shared per host — that is the expensive part — but the sessions on it are not.
   */
  function connectProcess(
    desktopId: string,
    processId: string,
    transcriptClaimed: Set<string>,
    opts: { queueAgents?: boolean } = {}
  ) {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    const p = desktop?.processes.find((x) => x.id === processId);
    if (!desktop || !p) return;

    const src = p.source;
    const isRemote = !!(src && src.kind !== 'local' && src.uri);
    const smKind = (isRemote ? src!.kind : 'local') as ConnectionKind;
    const smUri = isRemote ? src!.uri! : null;

    const recorded = recordedByDesktop.get(desktopId);
    const ownsUnattributed = p.id === desktop.foregroundProcessId;
    const queueAgents = opts.queueAgents ?? true;

    restoreStatus.clearConnectFailure(processId);

    sessionManagerStore.createSessionManager(smKind, smUri, undefined, p.id).then((result) => {
      flushSync(() => {
        ctx.updateProcess(desktopId, p.id, (pr) => ({
          ...pr,
          sessionManagerId: result.sessionManagerId,
          connectionStatus: undefined
        }));
      });
      // A widget panel restored against this process was created frozen if its session was
      // not up yet. Now it is, so re-point and thaw it.
      widgetPanelStore.bindSession(desktopId, p.id, result.sessionManagerId);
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
      if (recorded && recorded.ptys.length > 0) {
        reattachPtySessions(
          p.id, result.sessionManagerId, recorded.ptys, ownsUnattributed, desktopId);
      }
      if (ownsUnattributed && queueAgents) {
        queueAgentRestores(desktopId, p.id, recorded?.agents, result.sessionManagerId);
      }
      if (!transcriptClaimed.has(result.sessionManagerId)) {
        transcriptClaimed.add(result.sessionManagerId);
        restoreTranscript(p.id, result.sessionManagerId);
      }
    }).catch((err: Error) => {
      console.error('[desktop] createSessionManager failed on restore:', err.message);
      flushSync(() => {
        ctx.updateProcess(desktopId, p.id, (pr) => ({
          ...pr,
          connectionStatus: `Connection failed: ${err.message}`
        }));
      });
      // The status text alone is a placeholder inside a disabled textarea: it says what happened
      // and offers nothing. Nothing else ever retries, so without this the tab stays unusable
      // for the life of the page and closing it — a detach — is the only way out.
      restoreStatus.reportConnectFailure({
        processId,
        desktopId,
        message: err.message,
        retry: () => connectProcess(desktopId, processId, transcriptClaimed, opts)
      });
    });
  }

  // --- Bootstrap (contract C1) ---

  /**
   * Asks the backend for the layout, once, with a deadline.
   *
   * Two replies are accepted and they are not symmetric. A `desktop:restored` echoing OUR
   * correlation id is this window's answer. An UNCORRELATED one is a host that predates the
   * echo, and is accepted for compatibility. One carrying somebody else's id is deliberately
   * ignored: every window on a shared instance receives the reply, and rendering it in each of
   * them re-ran the whole bootstrap per window — a second window then connected a session manager
   * under the first window's keys and took its PTYs over (F3).
   */
  /** True once a layout has been rendered for this boot, by either route. */
  let bootSettled = false;

  /**
   * Renders the layout once per boot, whichever reply brought it.
   *
   * The guard matters because two routes can deliver it and a second render would re-run every
   * connect and every attach for tabs that already have them.
   */
  function settleBootstrap(payload: { desktops: any[] }) {
    if (bootSettled) return;
    bootSettled = true;
    restoreStatus.bootstrapSucceeded();
    renderRestoredLayout(payload);
  }

  /**
   * Accepts an UNCORRELATED `desktop:restored` for the whole boot.
   *
   * A host that predates the correlation echo answers with a bare broadcast, and this window must
   * still come up. One carrying somebody ELSE's id is never accepted here: every window on a
   * shared instance receives the reply, and rendering it in each of them re-ran the whole
   * bootstrap per window — the second window then connected session managers under the first
   * window's keys and took its PTYs over (F3).
   */
  function subscribeLegacyRestored(): () => void {
    return on<{ desktops: any[] }>('desktop:restored', (payload) => {
      if (correlationOf(payload) !== null) return;
      settleBootstrap(payload);
    });
  }

  /** Runs the root request with backoff, then renders — or exposes a retry surface. */
  async function runBootstrap(): Promise<void> {
    bootSettled = false;
    let lastMessage = 'The backend did not answer.';
    for (let attempt = 1; attempt <= RESTORE_MAX_ATTEMPTS; attempt++) {
      if (bootSettled) return;
      restoreStatus.noteBootstrapAttempt(attempt);
      const outcome = await tryRequest<{ desktops: any[] }>('desktop:restore', {}, {
        resultTypes: ['desktop:restored'],
        errorTypes: ['desktop:restore:error'],
        timeoutMs: RESTORE_TIMEOUT_MS
      });
      if (bootSettled) return;
      if (outcome.ok) {
        settleBootstrap(outcome.value);
        return;
      }
      lastMessage = outcome.error.message;
      if (attempt < RESTORE_MAX_ATTEMPTS) {
        const delay = RESTORE_RETRY_DELAYS_MS[attempt - 1] ?? 1500;
        await new Promise((r) => setTimeout(r, delay));
      }
    }
    if (bootSettled) return;
    restoreStatus.bootstrapFailed(lastMessage);
  }

  /**
   * The whole boot sequence: adopt the session managers the backend already has (so the sidebar
   * shows connection info without waiting for connects), then request the layout.
   *
   * The `sm:list-active` step keeps its 5s fallback rather than a deadline of its own: it is an
   * optimisation, and the layout request behind it is the one that must not be lost.
   */
  function startBootstrap(): (() => void)[] {
    const unsubs: (() => void)[] = [];
    let activeListTimeoutId: ReturnType<typeof setTimeout> | null = null;
    let begun = false;

    restoreStatus.beginBootstrap(() => void runBootstrap());
    bootSettled = false;
    // Registered BEFORE the request, and for the whole boot: a legacy broadcast can arrive
    // before this window has even asked (another window's boot triggered it), and dropping it
    // would leave this one waiting out three deadlines for an answer already on the wire.
    unsubs.push(subscribeLegacyRestored());

    const begin = () => {
      if (begun) return;
      begun = true;
      void runBootstrap();
    };

    const activeListUnsub = on<{
      sessionManagers: Array<{ sessionManagerId: string; connectionKind: string; connectionUri: string | null }>;
    }>('sm:active-list', (payload) => {
      if (activeListTimeoutId !== null) {
        clearTimeout(activeListTimeoutId);
        activeListTimeoutId = null;
      }
      activeListUnsub();
      for (const sm of payload.sessionManagers) {
        if (!sm.connectionUri) continue;
        sessionManagerStore.adoptSessionManager({
          id: sm.sessionManagerId,
          connectionKind: sm.connectionKind as ConnectionKind,
          connectionUri: sm.connectionUri,
          cwd: '', env: {}, shellPath: '', state: 'connected'
        });
      }
      begin();
    });
    unsubs.push(activeListUnsub);

    send('sm:list-active', {});
    activeListTimeoutId = setTimeout(() => {
      activeListTimeoutId = null;
      activeListUnsub();
      begin();
    }, 5000);
    unsubs.push(() => {
      if (activeListTimeoutId !== null) clearTimeout(activeListTimeoutId);
      activeListTimeoutId = null;
    });

    unsubs.push(...subscribeReconnects());
    return unsubs;
  }

  // --- Reconnect (contract C4) ---

  /** The connection key a process's sessions live on. `local` is a key like any other. */
  function processConnectionKey(source?: { kind?: string; uri?: string }): string {
    if (!source || source.kind === 'local' || !source.uri) return 'local';
    return connectionKeyFromUri(source.uri) ?? 'local';
  }

  /**
   * Re-establishes the sessions on a link that came back, and re-verifies what those desktops
   * had attached — without a second cold bootstrap. The layout is already rendered and correct;
   * what died with the link is the session behind each process and the proof that each recorded
   * attachment is still alive. `connectProcess` reconnects under the same session key, so the
   * daemon hands back the same runspace, and `createPtyExecutionForProcess` is idempotent on
   * `attachSessionId`, so a re-verified terminal is rebound rather than doubled.
   *
   * Agent chats are deliberately NOT re-queued: their panels are still mounted and own their own
   * reattach, and queueing a restore for a live panel replays a whole transcript into it.
   */
  function rebindAfterReconnect(connectionKey: string | null) {
    const transcriptClaimed = new Set<string>();
    for (const desktop of ctx.getDesktops()) {
      for (const p of desktop.processes) {
        if (connectionKey !== null && processConnectionKey(p.source) !== connectionKey) continue;
        connectProcess(desktop.id, p.id, transcriptClaimed, { queueAgents: false });
      }
    }
  }

  /**
   * Two wires, two notions of "back". The GUI↔frontend WebSocket dropping means every session
   * manager id this page holds is one the new backend never heard of, so everything is re-run.
   * A `connection:stateChanged` reaching `connected` from anything other than a first connect is
   * one host's bridge coming back — including `local`, whose daemon can die and be respawned
   * exactly like a remote one.
   */
  function subscribeReconnects(): (() => void)[] {
    return [
      onConnectionChange((change) => {
        if (change.status !== 'connected' || !change.reconnected) return;
        rebindAfterReconnect(null);
      }),
      on<{ connectionKey: string; state: string }>('connection:stateChanged', (payload) => {
        const previous = lastConnectionState.get(payload.connectionKey);
        lastConnectionState.set(payload.connectionKey, payload.state);
        if (payload.state !== 'connected') return;
        // A first connect is not a reconnect: `connecting -> connected` is the normal path and
        // re-running the bootstrap on it would double every attach on a cold start.
        if (previous === undefined || previous === 'connected' || previous === 'connecting') return;
        rebindAfterReconnect(payload.connectionKey);
      })
    ];
  }

  /**
   * Rebinds a reattached desktop's processes to the sessions this page never let go of. Nothing
   * is connected, verified or replayed: the process state still holds the executions (inline
   * PTY blocks included, still bound to their live processes), the session managers are still
   * connected, and the overlay and widget panels were kept by their own stores.
   */
  function rebindWarm(desktopId: string, bindings: Map<string, DetachedProcessBinding>) {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return;
    flushSync(() => {
      for (const p of desktop.processes) {
        ctx.initProcessState(p.id);
        const kept = bindings.get(p.id);
        if (!kept?.sessionManagerId) continue;
        ctx.updateProcess(desktopId, p.id, (pr) => ({
          ...pr,
          state: pr.state === 'detached' ? 'running' : pr.state,
          sessionId: kept.sessionId,
          sessionManagerId: kept.sessionManagerId
        }));
        widgetPanelStore.bindSession(desktopId, p.id, kept.sessionManagerId);
      }
    });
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
    ownerProcessId: string,
    recorded: RecordedAgentSession[] | undefined,
    sessionManagerId: string
  ) {
    if (!recorded || recorded.length === 0) return;

    // One verification per surface, because each surface has its own journal on the host and its
    // own list/attach pair — acp:list answers nothing about a Copilot session. Both follow the
    // same contract (list, verify, queue the newest), so the mechanism is shared and only the
    // message names differ. A Claude chat has no journal at all — it rides a pipes process in
    // the process:* id-space — so it is verified against the session manager's process list.
    queueKindRestores(desktopId, ownerProcessId, recorded.filter((r) => (r.kind ?? 'acp') === 'acp'),
      sessionManagerId, 'acp');
    queueKindRestores(desktopId, ownerProcessId, recorded.filter((r) => r.kind === 'copilot'),
      sessionManagerId, 'copilot');
    queueClaudeRestores(desktopId, ownerProcessId, recorded.filter((r) => r.kind === 'claude'),
      sessionManagerId);
  }

  /**
   * Sorts recorded agent chats that are NOT in the live list into exits and casualties.
   *
   * Same split as the inline-PTY path (see reattachPtySessions): on the same daemon a missing
   * session exited, so its record is forgotten; on a different daemon it died with the daemon,
   * so the record is KEPT and the loss is reported — through the interruptions store only. An
   * agent chat is a per-DESKTOP overlay with no owning process, so there is no pane it belongs
   * in: the tombstone this used to append to the foreground process's transcript sat in a tab
   * the record never named, with prose explaining as much. The banner names the loss instead.
   */
  function reportDeadAgentRecords(
    sessionManagerId: string,
    kind: string,
    dead: RecordedAgentSession[],
    listDaemonInstanceId?: string | null,
    /**
     * Given a casualty (a record the daemon restart provably took), claims it for a recovery
     * path instead of the banner — returns true when it did. A recovered transcript is not a
     * loss to report: the chat reopens over it and says so itself.
     */
    recover?: (record: RecordedAgentSession) => boolean
  ) {
    if (dead.length === 0) return;
    // The list's own daemon id is the authoritative one (contract C3): it is the daemon that
    // just answered this very question. The session manager's is the fallback for a host that
    // does not carry it yet, and unknown on either side still means "cannot prove a restart".
    const currentDaemon = listDaemonInstanceId
      ?? sessionManagerStore.getSessionManager(sessionManagerId)?.daemonInstanceId;
    const lost: string[] = [];

    for (const r of dead) {
      if (!daemonRestartedSince(r.daemonInstanceId, currentDaemon)) {
        deps.forgetAgentSession(r.sessionId);
        continue;
      }
      if (recover?.(r)) continue;
      lost.push(r.sessionId);
    }

    if (lost.length > 0) {
      interruptions.report({
        sessionManagerId,
        sessionIds: lost,
        reason: 'daemon-restarted',
        what: `/${kind} agent chat`,
        // Dismissing retires the layout record. Without this the record is still not alive on the
        // next reload, against a daemon id that is still different, so the same loss is reported
        // again — forever, once per reload, with no UI that could ever stop it.
        retire: (sessionId) => deps.forgetAgentSession(sessionId)
      });
    }
  }

  /**
   * One liveness list, correlated, with a deadline — and a fallback for a host that does not
   * echo ids yet.
   *
   * Two restore steps used to subscribe to a bare `sm:processes` filtered on nothing but the
   * session manager and each send an uncorrelated `sm:list-processes`; both settled on whichever
   * reply landed first (F10). Correlating them is what `rpc.ts` is for. The uncorrelated listener
   * beside it accepts ONLY a reply carrying no id at all, so a foreign request's answer can never
   * settle this one.
   *
   * A failure — backend error or silence — is "could not verify", never "gone" (contract C2).
   */
  function listRequest<T extends object>(
    method: string,
    resultType: string,
    errorTypes: readonly string[],
    payload: Record<string, unknown>,
    sessionManagerId: string,
    settle: (outcome: { ok: true; value: T } | { ok: false; message: string }) => void
  ): void {
    let done = false;
    const finish = (outcome: { ok: true; value: T } | { ok: false; message: string }) => {
      if (done) return;
      done = true;
      legacyUnsub();
      settle(outcome);
    };

    // A callback rather than a promise, deliberately: the uncorrelated reply settles INSIDE the
    // WS handler, which is what the `flushSync` in each consumer is for — a restored terminal
    // must paint with the frame that delivered it, not a microtask later.
    const legacyUnsub = trackUntilFired(
      on<T & { sessionManagerId?: string | null }>(resultType, (reply) => {
        if (correlationOf(reply) !== null) return;
        if (reply.sessionManagerId !== sessionManagerId) return;
        finish({ ok: true, value: reply });
      })
    );

    void tryRequest<T>(method, payload, {
      resultTypes: [resultType],
      errorTypes: [...errorTypes],
      timeoutMs: VERIFY_TIMEOUT_MS
    }).then((outcome) => {
      finish(outcome.ok
        ? { ok: true, value: outcome.value }
        : { ok: false, message: outcome.error.message });
    });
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
    ownerProcessId: string,
    records: RecordedAgentSession[],
    sessionManagerId: string
  ) {
    if (records.length === 0) return;
    void ownerProcessId;

    listRequest<{
      processes: Array<{ id: string; state: string }> | null;
      daemonInstanceId?: string | null;
    }>('sm:list-processes', 'sm:processes', ['sm:error'], { sessionManagerId }, sessionManagerId,
    (outcome) => {
    if (!outcome.ok) {
      // Could not VERIFY, which is not the same as dead. The records are KEPT and the failure is
      // surfaced with a retry rather than swallowed — a silent give-up is indistinguishable from
      // a successful list that said "nothing here".
      restoreStatus.reportVerifyFailure({
        desktopId,
        sessionManagerId,
        what: '/claude chats',
        message: outcome.message,
        retry: () => queueClaudeRestores(desktopId, ownerProcessId, records, sessionManagerId)
      });
      return;
    }
    restoreStatus.clearVerifyFailures(sessionManagerId);

    const processes = outcome.value.processes ?? [];
    const alive = new Set(
      processes.filter((p) => p.state !== 'exited' && p.state !== 'stopped').map((p) => p.id)
    );

    const live = records.filter((r) => alive.has(r.sessionId));
    // A /claude chat the restart took is reopened over its persisted stream rather than
    // reported as lost: the daemon keeps a pipes process's ring on disk (process:transcript),
    // and the chat reads it back read-only. Only the newest casualty is reopened — the overlay
    // holds one chat of each kind — and only when no live chat claims the slot.
    let recoveredNewest: RecordedAgentSession | null = null;
    reportDeadAgentRecords(
      sessionManagerId, 'claude', records.filter((r) => !alive.has(r.sessionId)),
      outcome.value.daemonInstanceId,
      (r) => { recoveredNewest = r; return true; });
    if (live.length === 0) {
      if (recoveredNewest) {
        const r: RecordedAgentSession = recoveredNewest;
        ctx.setPendingAgentRestore(desktopId, {
          sessionId: r.sessionId,
          kind: 'claude',
          command: r.command || undefined,
          sessionManagerId,
          recovered: true
        });
      }
      return;
    }

    const newest = live[live.length - 1];
    ctx.setPendingAgentRestore(desktopId, {
      sessionId: newest.sessionId,
      kind: 'claude',
      command: newest.command || undefined,
      sessionManagerId
    });
    });
  }

  function queueKindRestores(
    desktopId: string,
    ownerProcessId: string,
    records: RecordedAgentSession[],
    sessionManagerId: string,
    kind: 'acp' | 'copilot'
  ) {
    if (records.length === 0) return;
    void ownerProcessId;

    listRequest<{
      sessions: Array<{ sessionId: string; exited?: boolean; recovered?: boolean }> | null;
      daemonInstanceId?: string | null;
    }>(`${kind}:list`, `${kind}:sessions`, [`${kind}:error`], { sessionManagerId }, sessionManagerId,
    (outcome) => {
    if (!outcome.ok) {
      // A failure means we could not VERIFY, not that the agents are dead. KEEP the records — a
      // slow reconnect must not permanently delete a running agent from the layout — and offer
      // the retry, which is what separates this from the silent give-up it replaced.
      restoreStatus.reportVerifyFailure({
        desktopId,
        sessionManagerId,
        what: `/${kind} agent chats`,
        message: outcome.message,
        retry: () => queueKindRestores(desktopId, ownerProcessId, records, sessionManagerId, kind)
      });
      return;
    }
    restoreStatus.clearVerifyFailures(sessionManagerId);

    {
      const sessions = outcome.value.sessions ?? [];
      const alive = new Set(sessions.filter((x) => !x.exited).map((x) => x.sessionId));
      // Sessions this daemon read back from a previous daemon's transcript store. Exited (the
      // agent died with that daemon) but attachable: the replay hands back the conversation.
      const recovered = new Set(sessions.filter((x) => x.recovered).map((x) => x.sessionId));

      // Records whose agent is gone are dropped now rather than reopened as a chat that can
      // never connect — otherwise a dead record reattaches, fails, and comes back every reload.
      // Unless the daemon itself is gone, in which case they are casualties, kept and reported
      // — or, when the host still holds their transcript, reopened read-only over it.
      const live = records.filter((r) => alive.has(r.sessionId));
      let recoveredNewest: RecordedAgentSession | null = null;
      reportDeadAgentRecords(
        sessionManagerId, kind, records.filter((r) => !alive.has(r.sessionId)),
        outcome.value.daemonInstanceId,
        (r) => {
          if (!recovered.has(r.sessionId)) return false;
          recoveredNewest = r;
          return true;
        });
      if (live.length === 0) {
        if (recoveredNewest) {
          const r: RecordedAgentSession = recoveredNewest;
          ctx.setPendingAgentRestore(desktopId, {
            sessionId: r.sessionId,
            kind,
            command: r.command || undefined,
            sessionManagerId,
            recovered: true
          });
        }
        return;
      }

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
    });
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
    // No timeout by design (see above), so cleanup() is the ONLY other thing that can drop this
    // subscription if the reply never comes.
    const unsub = trackUntilFired(on<{
      sessionManagerId: string | null;
      entries: HistoryEntryWire[] | null;
      recovered?: HistoryRecoveryWire | null;
    }>(
      'sm:history',
      (payload) => {
        if (payload.sessionManagerId !== sessionManagerId) return;
        unsub();
        if (!Array.isArray(payload.entries) || payload.entries.length === 0) return;

        // `recovered` names the entries a previous daemon persisted; the executions rebuilt from
        // those are marked so the transcript shows where the restart fell.
        const rebuilt = rebuildExecutionsFromHistory(
          payload.entries, sessionManagerId, sessionManagerId, payload.recovered);
        if (rebuilt.length === 0) return;

        // flushSync: this runs inside the sm:history WS handler, so the restored transcript
        // must paint now rather than on the next user interaction.
        flushSync(() => {
          ctx.updateProcessState(processId, (state) => {
            // "Empty" means nothing the USER put here. A tombstone for a session the daemon
            // restart took is restore's own doing, and it lands before this reply — so after a
            // restart the one transcript that most needs its history (the daemon persisted it
            // precisely for this) was the one this guard refused to fill. History goes ahead of
            // the tombstones: what ran, then what was lost.
            if (state.executions.some((e) => !e.lostSessionId)) return;
            state.executions = [...rebuilt, ...state.executions];
          });
        });
      }
    ));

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
    isDesktopFallbackOwner: boolean,
    desktopId?: string
  ) {
    // Claim only this process's records. A record with no owner (written before the
    // owner was known) falls to the desktop's foreground process, so two PowerShell
    // processes on one desktop can't both resurrect the same terminal.
    const mine = recorded.filter((r) =>
      r.ownerProcessId ? r.ownerProcessId === ownerProcessId : isDesktopFallbackOwner
    );
    if (mine.length === 0) return;

    listRequest<{
      processes: Array<{ id: string; kind?: string; state: string; name?: string }> | null;
      daemonInstanceId?: string | null;
    }>('sm:list-processes', 'sm:processes', ['sm:error'], { sessionManagerId }, sessionManagerId,
    (outcome) => {
    if (!outcome.ok) {
      // A failure means we could not VERIFY, which is not the same as "dead". Keep every record
      // — a slow reconnect must not delete the user's terminals from the layout permanently —
      // and say so, with a retry. Giving up silently is what made this indistinguishable from a
      // successful list that reported nothing alive.
      restoreStatus.reportVerifyFailure({
        desktopId,
        sessionManagerId,
        what: 'terminals',
        message: outcome.message,
        retry: () => reattachPtySessions(
          ownerProcessId, sessionManagerId, recorded, isDesktopFallbackOwner, desktopId)
      });
      return;
    }
    restoreStatus.clearVerifyFailures(sessionManagerId);

    const processes = outcome.value.processes ?? [];
    const alive = new Set(
      processes.filter((p) => p.state !== 'exited' && p.state !== 'stopped').map((p) => p.id)
    );

    // Which daemon are we actually talking to now? A recorded session that is not alive means
    // one of two opposite things, and only this can separate them:
    //   - same daemon  -> the process really exited while we were away. Forget it, or dead
    //                     tiles accumulate forever.
    //   - different    -> the daemon restarted and took EVERY session with it. These are
    //                     casualties, not exits. Keeping them is the whole point: the previous
    //                     behaviour deleted the linkage row for each one, so a restart silently
    //                     erased the desktop's contents and they eroded to nothing over time.
    // Unknown on either side means we cannot prove a restart, so we keep the old behaviour
    // rather than resurrect tiles we have no evidence for. The list's own id wins over the
    // session manager's (contract C3) — it is the daemon that just answered.
    const currentDaemon = outcome.value.daemonInstanceId
      ?? sessionManagerStore.getSessionManager(sessionManagerId)?.daemonInstanceId;
    const lost: string[] = [];

    // flushSync: this settles from a WS reply, so the restored terminals must paint now rather
    // than on the next user interaction.
    flushSync(() => {
      for (const rec of mine) {
        if (!alive.has(rec.sessionId)) {
          if (daemonRestartedSince(rec.daemonInstanceId, currentDaemon)) {
            lost.push(rec.sessionId);
            // Render the loss where the terminal was. Keeping the record without showing
            // anything would leave the pane silently missing, which is the behaviour this
            // whole change exists to remove. The tombstone names the session it stands for, so
            // the block can carry a Dismiss that retires the record (F8).
            exec.createLostSessionExecution(
              ownerProcessId,
              rec.command || '(session)',
              `${describeLostSession('daemon-restarted')} — ${rec.command || 'session'}`,
              rec.sessionId
            );
            continue;
          }
          deps.forgetInlinePtySession(rec.sessionId);
          continue;
        }
        // Adopt before rendering: this page never spawned the process, so without
        // an entry the terminal's foreground/input/resize calls no-op and route to
        // the default session manager instead of this desktop's host.
        processStore.adoptProcess(rec.sessionId, sessionManagerId, rec.command || '');
        // Idempotent on attachSessionId: a block already bound to this process is kept, not
        // doubled (see createPtyExecutionForProcess).
        exec.createPtyExecutionForProcess(ownerProcessId, rec.command || '(reattached)', {
          args: [],
          attachSessionId: rec.sessionId,
          sessionManagerId
        });
      }
    });

    if (lost.length > 0) {
      interruptions.report({
        sessionManagerId,
        sessionIds: lost,
        reason: 'daemon-restarted',
        // The pane these tombstones sit in, so the process's dock card can show the loss too.
        ownerProcessId,
        // Dismissing retires the layout record, so the tombstone does not come back on the next
        // reload against a daemon id that is still different. Before this it was permanent:
        // every reload re-rendered every tombstone, one per lost session, forever.
        retire: (sessionId) => deps.forgetInlinePtySession(sessionId),
        // Restart: the record holds the command as typed (`/x pwsh -NoLogo`, or a bare command
        // from /attach); a fresh inline PTY under the same owner, on the same host, is spawned
        // from it. The record itself is retired by the marker's dismiss that follows.
        restart: (sessionId) => {
          const rec = mine.find((r) => r.sessionId === sessionId);
          const line = (rec?.command ?? '').replace(/^\/x\s*/, '').trim();
          const parts = line.length > 0 ? line.split(/\s+/) : [];
          exec.createPtyExecutionForProcess(ownerProcessId, rec?.command || '(shell)', {
            command: parts[0],
            args: parts.slice(1),
            sessionManagerId
          });
        }
      });
    }
    });
  }

  return {
    renderRestoredLayout,
    rememberDetached,
    forgetDetached,
    /** The boot sequence — see startBootstrap. Returns its subscriptions for cleanup(). */
    startBootstrap,
    /** Test seam / cleanup: drops everything this module remembers across a re-initialize. */
    reset() {
      detachedBindings.clear();
      recordedByDesktop.clear();
      lastConnectionState.clear();
    }
  };
}
