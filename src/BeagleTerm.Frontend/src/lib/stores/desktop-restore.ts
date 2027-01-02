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
 * This file asks for the layout, connects each process's session, and does both again when a link
 * comes back. What hangs off a session has a module of its own: the layout (`restore-layout.ts`),
 * agent chats (`restore-agents.ts`), transcripts and their inline terminals
 * (`restore-transcripts.ts`), terminal tiles (`restore-terminal-tiles.ts`). What they share has one
 * owner each: the work still out (`restore-work.ts`), the connects still out
 * (`restore-connects.ts`), the detached desktops (`restore-detached-desktops.ts`), and the recorded
 * attachments here (`recordedByDesktop`).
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
import { connectFailedStatus, setupOf } from '$lib/utils/host-setup';
import { connectOptions } from './user-open';
import { flushSync } from 'svelte';
import { send, on, onConnectionChange } from '$lib/stores/messages';
import { correlationOf, tryRequest } from '$lib/stores/rpc';
import { restoreSettled } from '$lib/stores/restore-settled';
import { processConnectionKey } from '$lib/stores/connection.svelte';
import { connectionKindFromString } from '$lib/utils/connection';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import { ptyReattach } from '$lib/stores/pty-reattach';
import { hostRecovery } from '$lib/stores/host-recovery.svelte';
import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
import { taskStore } from '$lib/stores/tasks.svelte';
import type { TileCommandSource } from '$lib/utils/desktop-pty-tile';
import { type DesktopProcess, isViewProcess } from '$lib/types/desktop';
import type {
  DesktopContext, PendingOverlayRestore, RecordedAgentSession, RecordedPtySession, EndReason
} from './desktop-shared';
import type { OpenSessionRequest } from './process-session';
import type { RestartChoice, RestartRecord, RestartResult, ResumeCommand, ResumeRule } from '$lib/utils/process-resume';
import type { StartCwdDeps } from './restart-cwd';
import { cliOf, consoleStore } from './console.svelte';
import { noteDesktopsRestored } from './desktop-edits';
import { createRestoreWork } from './restore-work';
import { drawSafely, createRestoreConnects } from './restore-connects';
import { type DetachedProcessBinding, createDetachedDesktops } from './restore-detached-desktops';
import { createAgentRestore } from './restore-agents';
import { createTranscriptRestore } from './restore-transcripts';
import { createTerminalTileRestore } from './restore-terminal-tiles';
import { createLayoutRestore } from './restore-layout';

/** Connection states that mean an established link was lost (see createReconnectTracker). */
const LOSS_STATES: ReadonlySet<string> = new Set(['reconnecting', 'disconnected', 'failed']);

/**
 * Reads `connection:stateChanged` per connection key and answers "is this `connected` a
 * RE-connect?".
 *
 * The previous state alone cannot say. The backend's reconnect loop reports
 * `reconnecting -> connecting -> connected` (each attempt passes `connecting` through
 * `MapReconnectAttemptState`), so a rule of "rebind unless the previous state was `connecting`"
 * never rebound an SSH/WSL reconnect at all — the one case it existed for. What separates a first
 * connect from a reconnect is history: has this key been `connected` before, and has it been
 * anything else since? A first-ever `connecting -> connected` is the normal cold path and must
 * NOT rebind (it would double every attach on a cold start).
 *
 * The explicit loss states (`reconnecting`, `disconnected`, `failed`) count even for a key this
 * page never saw connected — a page can load after a link came up, and a first connect that
 * failed left its processes unconnected, so re-running their connects is the right answer either
 * way. `connecting` counts only once the key has been connected: it is then an attempt of the
 * reconnect loop, not the first connect.
 */
export function createReconnectTracker(now: () => number = Date.now) {
  const everConnected = new Set<string>();
  /** Keys that have dropped since they were last connected, with when the drop was first seen. */
  const droppedSinceConnected = new Map<string, number>();
  const recoveredLossAt = new Map<string, number>();
  return {
    /** Records one state change; true when it is a `connected` that follows a loss. */
    observe(connectionKey: string | null | undefined, state: string): boolean {
      if (!connectionKey) return false;
      if (state === 'connected') {
        const lossAt = droppedSinceConnected.get(connectionKey);
        droppedSinceConnected.delete(connectionKey);
        everConnected.add(connectionKey);
        if (lossAt === undefined) return false;
        recoveredLossAt.set(connectionKey, lossAt);
        return true;
      }
      if ((LOSS_STATES.has(state) || everConnected.has(connectionKey))
          && !droppedSinceConnected.has(connectionKey)) {
        droppedSinceConnected.set(connectionKey, now());
      }
      return false;
    },
    /** When the loss behind the key's most recent recovery was first seen. */
    lossBehindRecovery(connectionKey: string): number | undefined {
      return recoveredLossAt.get(connectionKey);
    },
    reset() {
      everConnected.clear();
      droppedSinceConnected.clear();
      recoveredLossAt.clear();
    }
  };
}

/**
 * Does a link coming back leave this process with anything to re-establish?
 *
 * Not when its session was connected AFTER the link was lost: that connect already ran on the
 * recovered link, and re-running it races whatever the session is doing — the command typed
 * right after a connect completes into a session the rebind has just replaced, and shows no
 * output. And not while a first connect is out (`connecting`): that one owns the process. With no
 * session and none out, nothing else would ever connect it. Both were unreachable while the page keyed processes by a URI that did not
 * match the backend's connection key, which is why a rebind "never" collided with a connect.
 */
export function needsRebindAfterRecovery(
  proc: { hasSession: boolean; hasFailedConnect: boolean; connecting: boolean; sessionConnectedAt?: number },
  lossAt: number | undefined
): boolean {
  if (!proc.hasSession) return proc.hasFailedConnect || !proc.connecting;
  if (lossAt === undefined || proc.sessionConnectedAt === undefined) return true;
  return proc.sessionConnectedAt < lossAt;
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

/** How long after work ended a console's spare shells are asked to merge. */
const TIDY_AFTER_MS = 1_000;

export interface RestoreDeps {
  ctx: DesktopContext;
  exec: {
    createPtyExecutionForProcess(
      processId: string,
      command: string,
      ptyInfo: { command?: string; args: string[]; attachSessionId?: string; sessionManagerId?: string; cwd?: string }
    ): string | null;
    /** A desktop-level PTY tile's terminal — the renderer tile creation uses too. */
    createDesktopPtyTerminal(
      processId: string,
      tile: TileCommandSource,
      opts: { sessionManagerId: string; attachSessionId?: string; cwd?: string; continueOf?: string }
    ): string | null;
    /** Says why a restart was refused, in the pane the user is looking at. */
    addSystemError(command: string, message: string): void;
    createLostSessionExecution(
      processId: string,
      command: string,
      message: string,
      lostSessionId?: string,
      where?: { cwd?: string; sessionManagerId?: string }
    ): string | null;
    completePtyExecution(executionId: string, exitCode: number | null | undefined, reason?: EndReason): void;
    /** Replays the sm:* frames held for an execution nothing had named yet (early-execution-events). */
    releaseEarlyEvents(executionId: string): void;
    /** Draws the prompts a manager's still-running commands wait on (Read-Host across a reload). */
    restorePrompts?(sessionManagerId: string): Promise<void>;
  };
  /** The user's resume rules layered over the built-ins (settings). Absent: the built-ins alone. */
  resumeRules?(): readonly ResumeRule[];
  /** Tracks a one-shot subscription so cleanup() can drop it if its reply never comes. */
  trackUntilFired(unsub: () => void): () => void;
  /** Opens a PowerShell process's session as a correlated request (process-session.ts). */
  openSession(processId: string, request: OpenSessionRequest): void;
  /** Hands editor/viewer overlays to the OverlayManager (reactive state lives in the facade). */
  queueOverlayRestores(desktopId: string, restores: PendingOverlayRestore[]): void;
  forgetAgentSession(sessionId: string): void;
  forgetInlinePtySession(sessionId: string): void;
  /**
   * Starts a recorded inline terminal again under its owner, on its host (inline-pty-ends.ts owns
   * it: the same act serves the backend's `process:interrupted` path).
   */
  restartInlinePty(ownerProcessId: string, rec: RestartRecord, sessionManagerId: string, choice?: RestartChoice): RestartResult | Promise<RestartResult>;
  /**
   * Runs the OSC 7577 resume command a lost inline terminal's program recorded (the daemon's
   * `resumable` answer) as a fresh terminal under its owner. Absent: the marker offers Restart only.
   */
  resumeInlinePty?(ownerProcessId: string, cmd: ResumeCommand, sessionManagerId: string, continueOf?: string): RestartResult | Promise<RestartResult>;
  /** Appends a fresh terminal block under its owner, returning its id: the spawn a replace's Continue resumes into. */
  spawnInlineTerminal?(ownerProcessId: string, label: string,
    info: { command: string; args: string[]; sessionManagerId?: string; cwd?: string; continueOf?: string }): string | null;
  /** How a tile with no recorded directory gets one (restart-cwd.ts); defaults to the host lookup and no suggestion. */
  restartCwd?: StartCwdDeps;
  /** The desktop's pane layout, from its `panes` attachment (desktop-panes.ts). */
  restorePaneLayout?(desktopId: string, payload: unknown): void;
}

/** desktopId → the inline terminals and agent chats recorded against it. */
export type RecordedByDesktop = Map<string, { ptys: RecordedPtySession[]; agents: RecordedAgentSession[] }>;

export type DesktopRestore = ReturnType<typeof createDesktopRestore>;

export function createDesktopRestore(deps: RestoreDeps) {
  const { ctx, exec } = deps;

  /**
   * What the backend last recorded against each desktop, kept after the render.
   *
   * A reconnect must re-verify the attachments of the desktops it affects WITHOUT asking for the
   * whole layout again — a second cold bootstrap would re-render every tab and re-run every
   * attach, which is the duplicate-block problem the warm path exists to avoid. Keeping the
   * records here is what makes the re-verify a warm operation.
   */
  const recordedByDesktop: RecordedByDesktop = new Map();

  /**
   * Per connection key, whether the link has been lost since it was last `connected` — which is
   * what makes the next `connected` a RE-connect. See subscribeReconnects.
   */
  const reconnectTracker = createReconnectTracker();

  const work = createRestoreWork(deps);
  const connects = createRestoreConnects(deps);
  const detached = createDetachedDesktops(deps, { work });
  const agents = createAgentRestore(deps, { work, recordedByDesktop });
  const transcripts = createTranscriptRestore(deps, { work, recordedByDesktop, agents, tidySpares });
  const tiles = createTerminalTileRestore(deps, { work, connects, agents, transcripts });
  const { renderRestoredLayout } = createLayoutRestore(deps, { recordedByDesktop, detached, agents, tiles, connectProcess, rebindWarm });

  const { lifetime, trackConnect } = work;
  const { releaseFor, holderOf, presenceOf, connectStarted, connectSettled, isConnecting } = connects;
  const { agentsForProcess, queueAgentRestores } = agents;
  const { restoreTranscript, reattachPtySessions } = transcripts;
  const { bringBackDesktopPty, hasTileTerminal } = tiles;

  /**
   * The desktop was shut down: nothing of it is left to rebind or re-verify. Its records used to
   * stay in `recordedByDesktop` until a reload — one entry per desktop ever shut down in the page.
   */
  function forgetDesktop(desktopId: string) {
    detached.forgetDetached(desktopId);
    recordedByDesktop.delete(desktopId);
  }

  /**
   * Brings up one restored process's session and everything hanging off it.
   *
   * Split out of the render loop because three callers need exactly this: the cold restore, the
   * user's Retry after a failed connect (F9 — a failure used to be placeholder text in a disabled
   * textarea, with nothing that could ever try again), and a transport reconnect (contract C4).
   *
   * Every process reconnects under its OWN key — the persisted, stable process id, or the
   * persisted `sessionKey` of a tab that adopted an existing manager (an attached session) — so a
   * restore reattaches to the same daemon runspace it had before the reload, preserving that
   * tab's cwd, history and variables. Remote used to do neither half of this: it passed no key (reattaching
   * by connectionUri) and, before even reaching that, adopted any already-connected session
   * manager whose URI matched. Both routed every tab on a host into ONE runspace, which is what
   * made a `cd` in one WSL tab move another tab's prompt. The transport connection is still
   * shared per host — that is the expensive part — but the sessions on it are not.
   */
  function connectProcess(
    desktopId: string,
    processId: string,
    transcriptClaimed: Set<string>,
    opts: { queueAgents?: boolean; byUser?: boolean } = {}
  ): Promise<string | null> {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    const p = desktop?.processes.find((x) => x.id === processId);
    // An agent process (a chat) or a browser panel has no session to connect; a chat rides its owner's.
    if (!desktop || !p || isViewProcess(p)) return Promise.resolve(null);

    const src = p.source;
    const isRemote = !!(src && src.kind !== 'local' && src.uri);
    const smKind = isRemote ? connectionKindFromString(src!.kind) : 'local';
    const smUri = isRemote ? src!.uri! : null;

    const recorded = recordedByDesktop.get(desktopId);
    const ownsUnattributed = p.id === desktop.foregroundProcessId;
    const queueAgents = opts.queueAgents ?? true;

    // A tab opened from a saved profile reconnects THROUGH the profile: its persisted URI is a
    // summary that carries no auth method, identity files or alias, and connecting it instead
    // made every restored key-file or password-only profile an agent connect. An adopted shell
    // reconnects under its original session key so the reload reaches the same manager.
    const connectKey = p.sessionKey ?? p.id;
    const connecting = connectStarted(p.id);
    const born = lifetime();
    let connected = false;
    const connect = sessionManagerStore.createSessionManager(smKind, smUri, undefined, connectKey,
      ...connectOptions(p.connectionProfileId, opts.byUser));
    return trackConnect(connect.then((result) => {
      if (born !== lifetime()) return null;
      // Killed while the connect was out — a cold remote connect is many seconds of that. The
      // kill saw no session manager on the process and so stopped nothing; opening a tab for it
      // now would leave a runspace keyed on an id no record holds.
      connected = true;
      connectSettled(p.id, true);
      desktopId = holderOf(p.id, desktopId);
      if (presenceOf(desktopId, p.id) === 'killed') {
        releaseFor(result.sessionManagerId, desktopId, p);
        return null;
      }
      // The binding is a plain write and lands first, outside any flush: it is what makes the tab
      // work. Everything after it draws — each flush runs the page's effects, and an effect that
      // throws is rethrown out of the flush to whoever called it. That must not take the session
      // with it. After "Replace all", one such failure stopped the continuation of every reconnect
      // that came after it, here, before `openSession`: the daemon answered six `sm:connect`s and
      // five tabs never asked for their session, so they stayed bound to managers the backend had
      // just retired and every keystroke in them went nowhere. A failed draw is recorded (it
      // reaches the GUI's debug log, client-diagnostics.ts) and the next flush redraws.
      ctx.updateProcess(desktopId, p.id, (pr) => ({
        ...pr,
        sessionManagerId: result.sessionManagerId,
        connectionStatus: undefined,
        // `session:reconciled` marks a session the new daemon does not know as exited, and
        // nothing on the reconnect path took that back: the tab rebound and worked while the
        // dock, picker and taskbar went on styling it as exited and kill-all skipped it.
        ...(pr.type === 'powershell' && pr.state === 'exited' ? { state: 'running' as const } : {})
      }));
      if (presenceOf(desktopId, p.id) === 'present') connecting.bound = true;
      // Flushed after the write: this runs in a reply callback, outside any Svelte event
      // (flush-sync rule). Each step on its own, so one failing draw skips nothing else.
      drawSafely(() => flushSync());
      // A widget panel restored against this process was created frozen if its session was not
      // up yet. Now it is, so re-point and thaw it.
      drawSafely(() => widgetPanelStore.bindSession(desktopId, p.id, result.sessionManagerId));
      // The same for the tasks this process owns, or adopts (an owner gone, the same host).
      drawSafely(() => taskStore.bindOwner(desktopId, p.id, result.sessionManagerId));
      drawSafely(() => flushSync());
      // This host is up for the page: what a stop or replace cut off on a detached desktop there comes back too.
      void detached.hostUp(detached.recordedHostKey(p.source),
        sessionManagerStore.getSessionManager(result.sessionManagerId)?.daemonInstanceId);
      // A tile whose terminal never started (its first connect failed): it gets that terminal, not a console.
      if (p.type === 'pty' && !p.daemonProcessId && Array.isArray(p.args) && !hasTileTerminal(p.id)) {
        exec.createDesktopPtyTerminal(p.id, { command: p.command, args: p.args }, { sessionManagerId: result.sessionManagerId, cwd: p.startCwd });
        flushSync();
        return result.sessionManagerId;
      }
      // A correlated request: only THIS window's answer is applied (process-session.ts). A
      // second window restoring the same layout sends its own open for the same process ids.
      deps.openSession(p.id, {
        sessionManagerId: result.sessionManagerId,
        host: isRemote ? smUri : null,
        name: p.name || 'PowerShell'
      });
      if (recorded && recorded.ptys.length > 0) {
        reattachPtySessions(
          p.id, result.sessionManagerId, recorded.ptys, ownsUnattributed, desktopId);
      }
      if (queueAgents) {
        queueAgentRestores(desktopId, p.id,
          agentsForProcess(desktopId, p.id, ownsUnattributed, recorded?.agents),
          result.sessionManagerId);
      } else {
        ctx.noteOwnerBack(p.id, result.sessionManagerId);
      }
      if (!transcriptClaimed.has(result.sessionManagerId)) {
        transcriptClaimed.add(result.sessionManagerId);
        restoreTranscript(p.id, result.sessionManagerId);
      }
      tidySpares(p.id);
      return result.sessionManagerId;
    }).catch((err: Error) => {
      if (born !== lifetime()) return null;
      console.error('[desktop] createSessionManager failed on restore:', err.message);
      if (!connected && connectSettled(p.id, false) !== 'open') return null;
      desktopId = holderOf(p.id, desktopId);
      // Nothing to report against, and no tab to offer a retry on.
      if (presenceOf(desktopId, p.id) === 'killed') return null;
      flushSync(() => {
        ctx.updateProcess(desktopId, p.id, (pr) => ({
          ...pr,
          connectionStatus: connectFailedStatus(err)
        }));
      });
      // The status text alone is a placeholder inside a disabled textarea: it says what happened
      // and offers nothing. Nothing else ever retries, so without this the tab stays unusable
      // for the life of the page and closing it — a detach — is the only way out.
      restoreStatus.reportConnectFailure({
        processId,
        desktopId,
        message: err.message,
        setup: setupOf(err),
        retry: (byUser) => { void connectProcess(holderOf(processId, desktopId), processId, transcriptClaimed, { ...opts, byUser }); }
      });
      flushSync();
      return null;
    }));
  }

  /**
   * One in-flight rebind per process. The reconnect sweep and an in-flight exec's
   * session-manager-gone retry can both reach a rebind for the same process at once; two
   * concurrent connects mint two session managers, and the process's sessionManagerId/sessionId
   * then came from different connects depending on reply order. The first caller's promise is
   * shared with every overlapping one.
   */
  const inFlightRebinds = new Map<string, Promise<string | null>>();

  function rebindProcessOnce(
    desktopId: string, processId: string, transcriptClaimed: Set<string>, byUser?: boolean
  ): Promise<string | null> {
    const inFlight = inFlightRebinds.get(processId);
    if (inFlight) return inFlight;
    const promise = connectProcess(desktopId, processId, transcriptClaimed, { queueAgents: false, byUser })
      .finally(() => {
        if (inFlightRebinds.get(processId) === promise) inFlightRebinds.delete(processId);
      });
    inFlightRebinds.set(processId, promise);
    return promise;
  }

  /**
   * Reconnects ONE process under its own session key after its daemon forgot the session manager
   * it was bound to — the daemon restarted while this page stayed up, and the first thing to
   * notice was a command answered "Session manager not found". Resolves to the new manager id,
   * or null when the connect failed (which `connectProcess` has already surfaced with a retry).
   */
  function rebindProcess(processId: string, byUser?: boolean): Promise<string | null> {
    const desktop = ctx.getDesktops().find((d) => d.processes.some((p) => p.id === processId));
    if (!desktop) return Promise.resolve(null);
    return rebindProcessOnce(desktop.id, processId, new Set<string>(), byUser);
  }

  // --- Bootstrap (contract C1) ---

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
    noteDesktopsRestored((payload.desktops ?? []).map((d: any) => ({ id: d.id, host: d.host ?? null })));
    // A legacy broadcast can settle the boot while the correlated request still waits out its
    // deadline; the layout is here, so the boot is over either way.
    restoreSettled.endBootstrap();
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

  /**
   * Asks the backend for the layout, once, with a deadline.
   *
   * Two replies are accepted and they are not symmetric. A `desktop:restored` echoing OUR
   * correlation id is this window's answer. An UNCORRELATED one is a host that predates the
   * echo, and is accepted for compatibility. One carrying somebody else's id is deliberately
   * ignored: every window on a shared instance receives the reply, and rendering it in each of
   * them re-ran the whole bootstrap per window — a second window then connected a session manager
   * under the first window's keys and took its PTYs over (F3).
   *
   * Runs the root request with backoff, then renders — or exposes a retry surface.
   */
  async function runBootstrap(): Promise<void> {
    bootSettled = false;
    restoreSettled.beginBootstrap();
    // Ended on every way out — rendered (by this request or a legacy broadcast), or given up on.
    // Rendering runs first, so the work it starts is already counted when this ends.
    try {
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
    } finally {
      restoreSettled.endBootstrap();
    }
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
    restoreSettled.beginBootstrap();
    bootSettled = false;
    // Registered BEFORE the request, and for the whole boot: a legacy broadcast can arrive
    // before this window has even asked (another window's boot triggered it), and dropping it
    // would leave this one waiting out three deadlines for an answer already on the wire.
    unsubs.push(subscribeLegacyRestored());
    unsubs.push(on('sm:complete', workEnded), on('process:exited', workEnded));

    const begin = () => {
      if (begun) return;
      begun = true;
      void runBootstrap();
    };

    const activeListUnsub = on<{
      sessionManagers: Array<{
        sessionManagerId: string; connectionKind: string; connectionUri: string | null;
        connectionKey?: string; hostLabel?: string; computerName?: string;
      }>;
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
          // The backend's kind vocabulary has `workspace` where this one has `ssh`.
          connectionKind: connectionKindFromString(sm.connectionKind),
          connectionUri: sm.connectionUri,
          connectionKey: sm.connectionKey,
          hostLabel: sm.hostLabel,
          ...(sm.computerName ? { computerName: sm.computerName } : {}),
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

  /**
   * Re-establishes the sessions on a link that came back, and re-verifies what those desktops
   * had attached — without a second cold bootstrap. The layout is already rendered and correct;
   * what died with the link is the session behind each process and the proof that each recorded
   * attachment is still alive. `connectProcess` reconnects under the same session key, so the
   * daemon hands back the same runspace, and `createPtyExecutionForProcess` is idempotent on
   * `attachSessionId`, so a re-verified terminal is rebound rather than doubled.
   *
   * Agent chats are deliberately NOT re-queued: their panels are still mounted. /claude reattaches by itself; an /acp chat
   * is told once its owner has its session (`noteOwnerBack`).
   */
  function rebindAfterReconnect(connectionKey: string | null) {
    const transcriptClaimed = new Set<string>();
    const lossAt = connectionKey !== null ? reconnectTracker.lossBehindRecovery(connectionKey) : undefined;
    /**
     * Each process's connect goes through its host's recovery gate (host-recovery.svelte.ts): a
     * host that just came back is not sent every session's `sm:connect` in one tick, each able to
     * start its own bootstrap beside the one that just finished, and a host that drops again
     * mid-pass holds the rest until it is back instead of failing them one by one. The host's
     * indicator counts them until each has its session.
     */
    const throughHost = (p: DesktopProcess, work: () => Promise<unknown> | undefined) => onHost(processConnectionKey(p), work);
    const onHost = (host: string, work: () => Promise<unknown> | undefined) => {
      const release = hostRecovery.track(host);
      void hostRecovery.run(host, () => work()).finally(release);
    };
    for (const desktop of ctx.getDesktops()) {
      for (const p of desktop.processes) {
        if (connectionKey !== null && processConnectionKey(p) !== connectionKey) continue;
        // One host's link came back (not the whole socket): a session connected since the loss,
        // or one whose first connect is still in flight, has nothing to re-establish.
        if (connectionKey !== null && !needsRebindAfterRecovery({
          hasSession: !!p.sessionManagerId,
          hasFailedConnect: !!restoreStatus.connectFailure(p.id),
          // A terminal is checked against its own daemon process, not connected here.
          connecting: p.type !== 'powershell' || isConnecting(p.id),
          sessionConnectedAt: p.sessionManagerId
            ? sessionManagerStore.getSessionManager(p.sessionManagerId)?.connectedAt
            : undefined
        }, lossAt)) continue;
        // The link that came back carried this process's terminal streams, and the daemon released
        // them when it died. The re-verify below finds the mounted blocks (idempotent on
        // attachSessionId) and asks each to attach again (pty-reattach.ts).
        ptyReattach.expect(liveTerminalStreams(p.id));
        // A desktop-level PTY is re-verified against its daemon process (idempotent: a live one
        // is rebound, not doubled), an unspawned one keeps the spawn block it already has, and
        // one restored from a legacy record has nothing behind it.
        if (p.type === 'pty') {
          throughHost(p, () => bringBackDesktopPty(desktop.id, p.id));
          continue;
        }
        // An agent process or a browser panel has no session of its own.
        if (isViewProcess(p)) continue;
        // Shared with an exec retry's rebind for the same process — see rebindProcessOnce.
        throughHost(p, () => rebindProcessOnce(desktop.id, p.id, transcriptClaimed));
      }
    }
    // A console's other machines have a session each and no tab. Once connected, onShellSettled below reads what ran there.
    const since = (sessionManagerId: string) => !needsRebindAfterRecovery({
      hasSession: true, hasFailedConnect: false, connecting: false, sessionConnectedAt: sessionManagerStore.getSessionManager(sessionManagerId)?.connectedAt
    }, lossAt);
    for (const shell of consoleStore.shellsToReconnect(connectionKey, since)) {
      onHost(shell.hostKey, () => consoleStore.reconnect(shell.processId));
    }
  }

  /** Daemon process ids of the mounted, live terminals in a process's pane. */
  function liveTerminalStreams(processId: string): string[] {
    const ids: string[] = [];
    for (const e of ctx.getProcessState(processId)?.executions ?? []) {
      if (e.lostSessionId) continue;
      const pty = e.outputs.find((o) => o.type === 'pty') as { attachSessionId?: string } | undefined;
      const id = ctx.getLiveInlinePtySession(e.id) ?? pty?.attachSessionId;
      if (id && ptyReattach.has(id)) ids.push(id);
    }
    return ids;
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
        // The bindings remembered for closed tabs name session managers the new backend never
        // saw. A warm reattach would rebind to them and leave a desktop whose every command is
        // refused, so a closed tab reattached after this comes back cold, like after a reload.
        detached.clearBindings();
        rebindAfterReconnect(null);
      }),
      on<{ connectionKey: string; state: string }>('connection:stateChanged', (payload) => {
        if (reconnectTracker.observe(payload.connectionKey, payload.state)) {
          rebindAfterReconnect(payload.connectionKey);
        }
      }),
      // A live upgrade: the successor already holds every terminal that moved, so each mounted terminal on that host
      // reattaches NOW. The rebind's own reattach waits for its session's connect, which the successor answers only
      // once it has rebuilt its session managers — seconds on a cold PowerShell host, long enough for a short command
      // to finish and its last output to reach no window. Soft: restore's verdict still decides a refusal.
      on<{ connectionKey: string }>('connection:daemonUpgraded', (payload) => {
        if (payload?.connectionKey) reattachAfterUpgrade(payload.connectionKey);
      })
    ];
  }

  /** Every mounted terminal stream on the upgraded host, attached on the successor (pty-reattach.ts, soft). */
  function reattachAfterUpgrade(connectionKey: string) {
    for (const desktop of ctx.getDesktops()) {
      for (const p of desktop.processes) {
        if (processConnectionKey(p) !== connectionKey) continue;
        const streams = liveTerminalStreams(p.id);
        ptyReattach.expect(streams);
        for (const id of streams) ptyReattach.request(id, { soft: true });
      }
    }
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
    /** PTY tiles that kept no session manager: their verify or spawn never finished. */
    const unbound: string[] = [];
    // Written directly and flushed once after (flush-sync rule).
    for (const p of desktop.processes) {
      ctx.initProcessState(p.id);
      const kept = bindings.get(p.id);
      if (!kept?.sessionManagerId) {
        if (p.type === 'pty') unbound.push(p.id);
        continue;
      }
      ctx.updateProcess(desktopId, p.id, (pr) => ({
        ...pr,
        state: pr.state === 'detached' ? 'running' : pr.state,
        sessionId: kept.sessionId,
        sessionManagerId: kept.sessionManagerId
      }));
      widgetPanelStore.bindSession(desktopId, p.id, kept.sessionManagerId);
      taskStore.bindOwner(desktopId, p.id, kept.sessionManagerId);
    }
    flushSync();
    // Brought back exactly as a cold restore would: verified against its daemon process, or
    // spawned if it never started (a legacy tile is a no-op). Both queue the tile's own agent
    // chats once its session is up, so they are not stranded either.
    for (const processId of unbound) bringBackDesktopPty(desktopId, processId);
  }

  /** Asks for the CLI's spares to be merged: when a shell of it is up, and when work in a session has ended. */
  function tidySpares(cliId: string) {
    const at = ctx.ownerOf(cliId);
    if (at && !at.detached) void consoleStore.mergeSpares(at.process, at.desktopId);
  }
  let tidyTimer: ReturnType<typeof setTimeout> | null = null;
  /** The end of a command reaches the page before its session counts as idle, so the question waits a moment. */
  function workEnded() {
    if (tidyTimer !== null) return;
    const clis = ctx.getDesktops().flatMap((d) => cliOf(d)?.id ?? []).filter((id) => consoleStore.hasSpares(id));
    if (clis.length === 0) return;
    tidyTimer = setTimeout(() => { tidyTimer = null; clis.forEach(tidySpares); }, TIDY_AFTER_MS);
  }

  return {
    renderRestoredLayout,
    bringBackDesktopPty,
    rememberDetached: detached.rememberDetached,
    detachedWithClaudeChat: detached.detachedWithClaudeChat,
    noteChangedElsewhere: detached.noteChangedElsewhere,
    forgetDetached: detached.forgetDetached,
    forgetDesktop,
    dropAgent: agents.dropAgent,
    shutdownBindings: detached.shutdownBindings,
    rebindProcess,
    verifyDesktopPty: tiles.verifyDesktopPty,
    connectStarted,
    connectSettled,
    closedWhileConnecting: connects.closedWhileConnecting,
    standingOf: connects.standingOf,
    movedOffTabs: connects.movedOffTabs,
    noteInlinePty: transcripts.noteInlinePty,
    recordedPty: transcripts.recordedPty,
    dropInlinePty: transcripts.dropInlinePty,
    /** The boot sequence — see startBootstrap. Returns its subscriptions for cleanup(). */
    startBootstrap,
    /** Test seam / cleanup: drops everything this module remembers across a re-initialize. */
    reset() {
      work.reset();
      inFlightRebinds.clear();
      detached.clearBindings();
      recordedByDesktop.clear();
      reconnectTracker.reset();
      transcripts.reset();
      if (tidyTimer !== null) clearTimeout(tidyTimer);
      tidyTimer = null;
      connects.reset();
    }
  };
}
