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
import { connectFailedStatus, setupOf } from '$lib/utils/host-setup';
import { resumeFromRecord, type ResumeTarget } from './resume-records';
import { connectOptions } from './user-open';
import { flushSync } from 'svelte';
import { send, on, onConnectionChange } from '$lib/stores/messages';
import { correlationOf, tryRequest } from '$lib/stores/rpc';
import { restoreSettled } from '$lib/stores/restore-settled';
import { withClearedCommands } from '$lib/utils/console-clear';
import { processConnectionKey } from '$lib/stores/connection.svelte';
import { connectionKindFromString, isSameMachine } from '$lib/utils/connection';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { interruptions, lostSessionLine } from '$lib/stores/interruptions.svelte';
import { describeGone } from '$lib/utils/gone-work';
import { pressRunsAgain } from '$lib/utils/run-again';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import { processStore } from '$lib/stores/process.svelte';
import { ptyReattach } from '$lib/stores/pty-reattach';
import { hostKeyOfSessionManager, hostRecovery } from '$lib/stores/host-recovery.svelte';
import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
import { browserPanelStore } from '$lib/stores/browser-panels.svelte';
import { taskStore } from '$lib/stores/tasks.svelte';
import { agentDetail } from './agent-detail.svelte';
import { noticeColumn } from '$lib/stores/notice-column.svelte';
import { viewerFolderLinks } from './viewer-folder-links';
import { servedPageLinks } from './served-page-links.svelte';
import { restoreResults } from '$lib/stores/restore-results.svelte';
import { turnIndex, commandWorkKey, ptyWorkKey } from '$lib/stores/turn-index.svelte';
import type { TileCommandSource } from '$lib/utils/desktop-pty-tile';
import { identityFromPayload } from '$lib/utils/editor-file';
import { recordDiagnostic } from '$lib/utils/client-diagnostics';
import type { Desktop, DesktopProcess, SourceKind } from '$lib/types/desktop';
import { isViewProcess } from '$lib/types/desktop';
import type { Execution } from '$lib/types';
import type { ConnectionKind } from '$lib/types/session-models';
import type {
  DesktopAttachmentWire, DesktopContext, PendingAgentRestore, PendingOverlayRestore,
  RecordedAgentSession, RecordedPtySession
} from './desktop-shared';
import type { OpenSessionRequest } from './process-session';
import { fallbackForegroundProcessId, endingOf, processPresence, endExecution, releaseShell, type ConnectStanding, type EndReason, type TabState } from './desktop-shared';
import { rememberAgentLaunch } from './agent-attachment';
import { requestCopilotTranscript } from './legacy-copilot';
import { unverifiedReason, verdictFor, verifyRecords, type RestoreVerdicts } from './restore-verdict';
import { readonlyTerminals } from './readonly-terminals.svelte';
import { isReadonlyRow, READONLY_LOST_DETAIL, readonlyLostText } from '$lib/utils/readonly-terminal';
import { mergeRules, parseContinuable, parseResumable, planTileRestart, recordArgv, returnsBy, type RestartChoice, type RestartInvocation, type RestartRecord, type RestartResult, type ResumeCommand, type ResumeRule, type Continuable } from '$lib/utils/process-resume';
import { tileArgv } from '$lib/utils/desktop-pty-tile';
import { parsePlace } from '$lib/utils/process-place';
import { restartNeedsChoice, startCwdFor, type StartCwd, type StartCwdDeps } from './restart-cwd';
import { followBackgroundRefusal, restartInlinePty, resumeInlinePty } from './inline-pty-restart';
import { createDetachedRestart, type DetachedDesktopWire, type DetachedProcessWire } from './detached-restart';
import { agentProcesses } from './agent-processes.svelte';
import { cliOf, consoleStore, type ShellRow } from './console.svelte';
import { noteDesktopsRestored } from './desktop-edits';
import { dockStore } from './dock.svelte';
import { appendCappedOutputs, totalOf } from './execution-output-cap';
import { endThroughItsHost, settleClosedTerminal } from './process-state.svelte';
import { paneTabs } from './pane-tabs.svelte';
import {
  rebuildExecutionsFromHistory,
  isStillRunning,
  clearedCommandsOf,
  clearedExecutionsOf,
  clearedThroughOf,
  type HistoryEntryWire,
  type HistoryRecoveryWire
} from '$lib/utils/transcript-restore';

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

/** Silence budget for one liveness list (`sm:list-processes`, `acp:list`) or legacy transcript read. */
export const VERIFY_TIMEOUT_MS = 15_000;

/** How long after work ended a console's spare shells are asked to merge. */
const TIDY_AFTER_MS = 1_000;

/** The live bindings a detached desktop's processes had when their tab went away. */
interface DetachedProcessBinding {
  sessionId?: string;
  sessionManagerId?: string;
  /** A desktop-level PTY tile — its session is verified or spawned, never a PowerShell runspace. */
  pty?: boolean;
  /**
   * A legacy desktop-level PTY tile: restored from a record with no daemon process to verify and
   * no args to spawn (see renderRestoredLayout). It has no session to lose, so it must not turn a
   * warm reattach cold, and there is nothing to bring back.
   */
  inert?: boolean;
}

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
   * Starts a recorded inline terminal again under its owner, on its host (desktop.svelte.ts owns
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

/** A tile's recorded argv as one list (command first), for what it names. */
function tileArgvList(p: { command?: string | null; args?: readonly string[] | null }): string[] {
  const t = tileArgv({ command: p.command, args: p.args });
  return [...(t.command ? [t.command] : []), ...t.args];
}

/** A recorded argv, only when it is a non-empty list of strings. */
function recordedArgv(value: unknown): string[] | null {
  return Array.isArray(value) && value.length > 0 && value.every((v) => typeof v === 'string') ? [...value] : null;
}

/** Where a restart opens: after a restart of the computer the folder the daemon says it was in, else the recorded start. */
function whereNow(lost: Continuable | undefined, recorded: string | null | undefined): string | undefined {
  return (lost?.gone ? lost.cwd || recorded : recorded || lost?.cwd) || undefined;
}

/** What the block standing in for a lost terminal says. */
function lostText(lost: Continuable | undefined, sessionManagerId: string, command: string | null | undefined, runsAgain: boolean): string {
  return lost?.gone
    ? `${describeGone(lost.gone, hostKeyOfSessionManager(sessionManagerId))} — ${command || 'session'}`
    : lostSessionLine(command ?? '', runsAgain);
}

interface ConnectsOut { inFlight: number; closed: DesktopProcess | null; ended: boolean; bound: boolean }

export function createDesktopRestore(deps: RestoreDeps) {
  const { ctx, exec, trackUntilFired } = deps;

  /** Counts `reset()`s: a connect answered after one belongs to a layout nobody holds any more, and starts nothing. */
  let lifetime = 0;
  /** Ends the count of each piece of work still out: the next layout must not wait for this one's. */
  const openWork = new Set<() => void>();
  function beginWork(): () => void {
    const end = restoreSettled.begin();
    const done = () => {
      openWork.delete(done);
      end();
    };
    openWork.add(done);
    return done;
  }
  /** Counts a connect as restore work until it settles or `reset()` drops it. Returns the same promise. */
  function trackConnect<T>(promise: Promise<T>): Promise<T> {
    const done = beginWork();
    promise.then(done, done);
    return promise;
  }

  /** The connection key of a recorded host, the same way for a tab and for a detached desktop's process. */
  const recordedHostKey = (source: { kind?: string | null; uri?: string | null } | undefined) =>
    processConnectionKey({ source: source?.kind ? { kind: source.kind, uri: source.uri ?? undefined } : undefined });

  /**
   * What a stop or replace cut off on a detached desktop, restarted when its host comes up for this page
   * (detached-restart.ts). The daemon's ledger decides; this only asks and spawns.
   */
  const detachedRestart = createDetachedRestart({
    connect: (_desktopId, p: DetachedProcessWire) => {
      const remote = !!(p.sourceKind && p.sourceKind !== 'local' && p.sourceUri);
      const kind = remote ? connectionKindFromString(p.sourceKind!) : 'local';
      const key = p.sessionKey ?? p.id;
      const connect = p.connectionProfileId
        ? sessionManagerStore.createSessionManager(kind, remote ? p.sourceUri! : null, undefined, key, { profileId: p.connectionProfileId })
        : sessionManagerStore.createSessionManager(kind, remote ? p.sourceUri! : null, undefined, key);
      const born = lifetime;
      return connect.then((r) => (born === lifetime ? r.sessionManagerId ?? null : null));
    },
    list: (sessionManagerId, records) => new Promise((resolve) => {
      listRequest<{ verdicts?: RestoreVerdicts; resumable?: unknown; continuable?: unknown }>(
        'sm:list-processes', 'sm:processes', ['sm:error'],
        { sessionManagerId, verify: verifyRecords(records.map((r) => ({ id: r.sessionId, daemonInstanceId: r.daemonInstanceId }))) },
        sessionManagerId, (outcome) => resolve(outcome.ok ? outcome.value : null));
    }),
    restart: (rec, sessionManagerId, spawn) => restartInlinePty({
      rules: () => deps.resumeRules?.() ?? [],
      spawn: (_owner, label, info) => spawn(label, info),
      ...(deps.restartCwd ? { cwd: deps.restartCwd } : {})
    }, '', rec, sessionManagerId),
    resume: (cmd, sessionManagerId, continueOf, spawn) =>
      resumeInlinePty({ spawn: (_owner, label, info) => spawn(label, info) }, '', cmd, sessionManagerId, continueOf),
    spawn: (desktopId, ownerProcessId, sessionManagerId) => (info, onSpawned) => {
      const command = info.command ?? '';
      if (!command) return false;
      const correlationId = processStore.spawnProcess(sessionManagerId, command, 120, 32, info.args, true, info.cwd,
        undefined, { desktopId, ownerProcessId, executionId: `detached-restart:${info.continueOf ?? command}` }, info.continueOf);
      let timer: ReturnType<typeof setTimeout> | undefined;
      const unsub = on<{ correlationId?: string; processId?: string; daemonInstanceId?: string; command?: string; args?: string[]; cwd?: string }>(
        'process:spawned', (payload) => {
          if (payload.correlationId !== correlationId || !payload.processId) return;
          unsub();
          if (timer) clearTimeout(timer);
          onSpawned({
            processId: payload.processId,
            daemonInstanceId: payload.daemonInstanceId ?? sessionManagerStore.getSessionManager(sessionManagerId)?.daemonInstanceId,
            command: payload.command ?? command,
            args: payload.args ?? info.args,
            ...(payload.cwd ?? info.cwd ? { cwd: payload.cwd ?? info.cwd } : {})
          });
        });
      timer = setTimeout(unsub, 60_000);
      return true;
    },
    moveRecord: (desktopId, lost, ownerProcessId, spawned) => {
      const owner = detachedOwner(desktopId, ownerProcessId);
      send('desktop:recordAttachment', {
        desktopId, id: spawned.processId, kind: 'pty', ownerProcessId, command: lost.command,
        sourceKind: owner?.sourceKind ?? undefined, sourceUri: owner?.sourceUri ?? undefined,
        daemonInstanceId: spawned.daemonInstanceId,
        payload: { ...(spawned.cwd ? { cwd: spawned.cwd } : {}), argv: [spawned.command, ...spawned.args] }
      });
      send('desktop:forgetAttachment', { id: lost.sessionId, reason: 'continued' });
      // A desktop this page detached itself held the lost terminal's block: its reattach comes back cold, so it
      // attaches to the restart instead of showing the block that died.
      forgetDetached(desktopId);
    },
    keyOf: (p) => recordedHostKey({ kind: p.sourceKind, uri: p.sourceUri }),
    log: (message) => console.info(message)
  });
  let detachedWire: DetachedDesktopWire[] = [];
  const detachedOwner = (desktopId: string, processId: string) =>
    detachedWire.find((d) => d.id === desktopId)?.processes?.find((p) => p.id === processId);

  /**
   * desktopId → processId → what that process was bound to when its tab was detached IN THIS
   * PAGE. Consumed by the reattach path; a reload empties it, which is exactly when the cold
   * path is right.
   */
  const detachedBindings = new Map<string, Map<string, DetachedProcessBinding>>();
  /** Those of them another window closed or reopened: their bindings say what to stop, not what to rebind. */
  const changedElsewhere = new Set<string>();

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

  /**
   * Per connection key, whether the link has been lost since it was last `connected` — which is
   * what makes the next `connected` a RE-connect. See subscribeReconnects.
   */
  const reconnectTracker = createReconnectTracker();

  /**
   * Execution ids of the inline PTY blocks restore itself rendered (reattached terminals). Like a
   * tombstone, such a block is restore's own doing, not something the user put in the transcript,
   * so the history fill must not read it as "the user has already typed here" — the pane that
   * still holds a live terminal is exactly the one whose history matters.
   */
  const restoredPtyExecutionIds = new Set<string>();
  ctx.onRetireExecution((executionId) => { restoredPtyExecutionIds.delete(executionId); });

  /** The desktop, detached before this page loaded, whose record has the /claude chat on a daemon process. */
  function detachedWithClaudeChat(chatId: string): { desktopId: string; processId: string } | undefined {
    for (const d of detachedWire) {
      const chat = d.processes?.find((p) => p.type === 'agent' && p.command === 'claude' && p.sessionKey === chatId);
      if (chat && ctx.getDetachedDesktops().some((x) => x.id === d.id)) return { desktopId: d.id, processId: chat.id };
    }
    return undefined;
  }

  /**
   * Records a desktop's live process bindings as its tab is detached.
   *
   * Inert means a legacy tile, classified by what its RECORD can prove — the same test restore uses
   * for "will this process bring its own agents back" — never by "has no session yet". A tile still
   * mid-verify or mid-spawn when its tab closed has no session manager either, and calling it inert
   * made a same-page reattach skip it: a blank tile until reload, its agent chats neither queued nor
   * reported.
   */
  function rememberDetached(desktop: Desktop) {
    const bindings = new Map<string, DetachedProcessBinding>();
    for (const p of desktop.processes) {
      bindings.set(p.id, {
        sessionId: p.sessionId,
        sessionManagerId: p.sessionManagerId,
        pty: p.type === 'pty',
        inert: p.type === 'pty' && !processRestoresAgents(p)
      });
    }
    detachedBindings.set(desktop.id, bindings);
    changedElsewhere.delete(desktop.id);
  }

  /** Another window closed or reopened it: this page's next reattach of it reads the whole record. */
  function noteChangedElsewhere(desktopId: string) {
    changedElsewhere.add(desktopId);
  }

  /** Drops a detached desktop's remembered bindings — it was shut down, or reattached cold. */
  function forgetDetached(desktopId: string) {
    detachedBindings.delete(desktopId);
  }

  /**
   * The desktop was shut down: nothing of it is left to rebind or re-verify. Its records used to
   * stay in `recordedByDesktop` until a reload — one entry per desktop ever shut down in the page.
   */
  function forgetDesktop(desktopId: string) {
    detachedBindings.delete(desktopId);
    recordedByDesktop.delete(desktopId);
  }

  /**
   * An agent chat's record was forgotten (it exited, was closed, failed to reattach): a reconnect
   * must not re-verify it. Before this a chat closed in the page stayed in the set a reconnect
   * re-verifies, and could be queued for restore again.
   */
  function dropAgent(sessionId: string) {
    for (const [desktopId, entry] of recordedByDesktop) {
      if (!entry.agents.some((a) => a.sessionId === sessionId)) continue;
      recordedByDesktop.set(desktopId, { ...entry, agents: entry.agents.filter((a) => a.sessionId !== sessionId) });
    }
  }

  function shutdownBindings(desktopId: string) {
    return Array.from(detachedBindings.get(desktopId) ?? [], ([id, binding]) => ({
      id, sessionId: binding.sessionId, sessionManagerId: binding.sessionManagerId
    }));
  }

  /**
   * The bindings a reattach can rebind to, if every one of them is still backed by a connected
   * session manager. A partial answer is no answer: rebinding half a desktop and cold-starting
   * the rest would run the two paths against one process list.
   *
   * Two exceptions, both desktop-level PTY tiles, neither of which makes the answer partial: a
   * legacy (inert) tile has nothing to bind, and a tile whose verify or spawn was still in flight
   * when its tab closed has no session manager YET — `rebindWarm` brings it back the way a cold
   * restore would, on its own. A PowerShell process with no session id is different: its tab was
   * closed between the connect and `session:created`, whose reply then had no tab to land on, so
   * a warm rebind would restore it with input disabled for good. That desktop goes cold.
   *
   * So does one another window closed or reopened: that window may have started terminals or opened panels on it that this page
   * never held, and only the cold path reads the whole record.
   */
  function takeWarmBindings(desktopId: string): Map<string, DetachedProcessBinding> | undefined {
    const bindings = detachedBindings.get(desktopId);
    if (!bindings) return undefined;
    detachedBindings.delete(desktopId);
    if (changedElsewhere.delete(desktopId)) return undefined;
    for (const b of bindings.values()) {
      if (b.inert) continue;
      if (b.pty && !b.sessionManagerId) continue;
      if (!b.sessionManagerId) return undefined;
      if (!b.pty && !b.sessionId) return undefined;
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
  function renderRestoredLayout(
    restorePayload: { desktops: any[] },
    opts: { only?: string; activate?: boolean } = {}
  ) {
    if (!restorePayload.desktops || restorePayload.desktops.length === 0) return;
    const only = opts.only;
    // A desktop another client made or reattached (desktop.changed) opens as a tab WITHOUT taking
    // the window over: the user may be typing in another one (process-model DESIGN decision 4).
    const activate = opts.activate ?? true;
    if (only && !restorePayload.desktops.some((d: any) => d.id === only)) return;

    const seenDesktopIds = new Set<string>();
    const seenProcessIds = new Set<string>();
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
            processCount: Array.isArray(d.processes) ? d.processes.length : 0,
            closeSummary: d.closeSummary ?? null,
            host: d.host ?? null
          }))
      );
    }

    // The detached desktops whose cut-off terminals come back when their host comes up (detached-restart.ts).
    detachedWire = only
      ? detachedWire.filter((d) => d.id !== only || allDesktops.some((x: any) => x.id === only && !!x.detachedAt))
      : allDesktops.filter((d: any) => !!d.detachedAt);
    detachedRestart.setDetached(detachedWire);

    // Warm reattach: this page detached the desktop and still holds its process state, session
    // managers and inline PTY bindings. The tab is rebuilt from the backend's record, but the
    // sessions behind it are rebound, not reconnected, and the attachments are not re-verified
    // — their blocks, panels and overlays never went away.
    const warm = only ? takeWarmBindings(only) : undefined;

    // Each pane's tab group (which tab is in front, which panels it has seen, which pages are folded into it) is
    // read back first: the front is picked below and a folded page is never it, and a pane drawn before its record
    // would take a panel it has seen for a new one.
    for (const d of only ? uniqueDesktops.filter((x: any) => x.id === only) : uniqueDesktops)
      paneTabs.restore(d.id, Array.isArray(d.attachments) ? d.attachments : []);

    let renderedOnly = false;
    // flushSync: renderRestoredLayout runs inside the `desktop:restored` WS handler, so the
    // restored layout + active-desktop selection must paint now rather than on next interaction.
    flushSync(() => {
      applyDetachedList();
      // With `only`, the payload may hold the host's WHOLE list (desktop-sync's `remote.open`
      // passes every row a `desktop.changed` carried), so render that one desktop and nothing
      // else. Rendering them all and inserting `rendered[0]` put an already-open desktop into the
      // tab list a second time — a duplicate key in every `{#each desktops}`, which Svelte's
      // production build does not detect and answers by corrupting the list: after "Replace all"
      // the rail and the window both failed with "Cannot read properties of undefined ('prev')".
      const toRender = only ? uniqueDesktops.filter((d: any) => d.id === only) : uniqueDesktops;
      const rendered = toRender.map((d: any) => {
        if (d.isActive) activeId = d.id;

        let foregroundId: string | null = null;
        let agentFront: string | null = null;
        // The CLI's machine shells are never tabs: the console store connects them, and their commands land in
        // the CLI's list (docs/features/cli.md). A daemon from before that rule lists other shells beside the CLI;
        // they join it here (below, once the CLI is a process of this page).
        const machineShells = (d.processes ?? []).filter((p: any) => p.role === 'machine-shell');
        const consoles = (d.processes ?? []).filter((p: any) => p.type === 'powershell' && p.role !== 'machine-shell');
        const cliRow = consoles.find((p: any) => p.role === 'cli') ?? consoles[0];
        const extras = new Set(consoles.filter((p: any) => p !== cliRow));
        for (const p of d.processes ?? []) if (p.role === 'cli' && p.console) consoleStore.applyRow(p.id, p.console);
        if (machineShells.length > 0) consoleStore.restoreShells(machineShells);
        const processes = d.processes
          .filter((p: any) => p.role !== 'machine-shell' && !extras.has(p))
          .filter((p: any) => {
            if (seenProcessIds.has(p.id)) return false;
            seenProcessIds.add(p.id);
            return true;
          })
          .map((p: any) => {
            // A desktop-level PTY process is rendered detached, never marked exited and never
            // removed here. One that carries its daemon linkage (`daemonProcessId`, the daemon
            // instance that owned it, the session key it was spawned under) is VERIFIED below
            // against that daemon, exactly like an inline PTY: alive → reattached, exited on the
            // same daemon → forgotten, lost to a restart → kept and reported. A record written
            // before that linkage existed has nothing to ask the daemon with, so it stays an
            // inert detached tile — "could not verify" is not "gone", and deleting it on every
            // reload was a failed reattach deleting state. The user's close removes that row.
            const isPty = p.type === 'pty';
            // An agent process is the view of a chat: nothing to connect, verify or spawn. It is
            // running from the start, and the chat restore reopens INTO it by `agentChatId`
            // (overlay-manager applyAgentRestore) — until then its pane says the chat is not
            // attached. It never takes the foreground here: the foreground is restore's anchor for
            // agent records nobody else can claim, and a chat connects no session to claim them with.
            // A browser panel is the view of a page: nothing to connect or verify. Its page loads
            // from the row's command (its address) below; like a chat it never takes the
            // foreground here, and takes the front back once its page is up.
            if (p.type === 'browser') {
              if (p.isForeground) agentFront = p.id;
              return {
                id: p.id, sessionId: undefined, type: 'browser' as const,
                name: p.name, ...(p.nameSource === 'user' || p.nameSource === 'auto' ? { nameSource: p.nameSource } : {}), command: p.command ?? '', state: 'running' as const,
                startedAt: new Date().toISOString()
              } satisfies DesktopProcess;
            }
            // A viewer panel is the view of a file on its owner's host: nothing to connect. It reads
            // its file once mounted (OverlayStack), through the owner the row's session key names.
            if (p.type === 'viewer') {
              if (p.isForeground) agentFront = p.id;
              return {
                id: p.id, sessionId: undefined, type: 'viewer' as const,
                name: p.name, ...(p.nameSource === 'user' || p.nameSource === 'auto' ? { nameSource: p.nameSource } : {}), command: p.command ?? '', state: 'running' as const,
                startedAt: new Date().toISOString(),
                ...(p.sessionKey ? { viewerOwnerProcessId: p.sessionKey as string } : {}),
                // The host the file is on: what the viewer reads through when its owner is gone.
                ...(p.sourceKind && p.sourceKind !== 'local' && p.sourceUri
                  ? { viewerHost: { kind: p.sourceKind as SourceKind, uri: p.sourceUri as string } } : {})
              } satisfies DesktopProcess;
            }
            // A peeled-out panel is the view of a panel its program posted (or a widget panel): nothing to
            // connect or verify. It shows its panel once the panel is listed again, and says so until then.
            if (p.type === 'panel') {
              if (p.isForeground) agentFront = p.id;
              return {
                id: p.id, sessionId: undefined, type: 'panel' as const,
                name: p.name, ...(p.nameSource === 'user' || p.nameSource === 'auto' ? { nameSource: p.nameSource } : {}), command: p.command ?? '', state: 'running' as const,
                startedAt: new Date().toISOString(),
                ...(p.sessionKey ? { panelHostProcessId: p.sessionKey as string } : {})
              } satisfies DesktopProcess;
            }
            if (p.type === 'agent') {
              if (p.isForeground) agentFront = p.id;
              return {
                id: p.id, sessionId: undefined, type: 'agent' as const,
                name: p.name, ...(p.nameSource === 'user' || p.nameSource === 'auto' ? { nameSource: p.nameSource } : {}), command: p.command, state: 'running' as const,
                startedAt: new Date().toISOString(),
                ...(p.command === 'acp' || p.command === 'copilot' || p.command === 'claude'
                  ? { agentKind: p.command as 'acp' | 'copilot' | 'claude' } : {}),
                ...(p.sessionKey ? { agentChatId: p.sessionKey as string } : {})
              } satisfies DesktopProcess;
            }
            // A PTY tile the daemon can be asked about keeps the foreground it had: it is about
            // to be verified and, if alive, reattached in place. So does one created but never
            // spawned (args recorded, no daemon process yet): it is about to be spawned. Only an
            // inert legacy tile yields the foreground to a process that will actually connect.
            if (p.isForeground && (!isPty || p.daemonProcessId || Array.isArray(p.args))) foregroundId = p.id;
            return {
              id: p.id, sessionId: undefined, type: p.type,
              ...(p.role === 'cli' ? { cliRole: 'cli' as const } : {}),
              ...(p.role === 'cli' && p.console ? { console: p.console } : {}),
              name: p.name, ...(p.nameSource === 'user' || p.nameSource === 'auto' ? { nameSource: p.nameSource } : {}), command: p.command, state: 'detached' as const,
              sessionManagerId: undefined,
              connectionProfileId: p.connectionProfileId,
              source: p.sourceKind
                ? { kind: p.sourceKind, uri: p.sourceUri ?? undefined, cwd: p.cwd ?? undefined }
                : undefined,
              startedAt: new Date().toISOString(), pid: undefined,
              // The argv the tile was started with — a restart relaunches exactly this.
              // Its presence (even `[]`) is also what marks a tile created by this build: a legacy
              // pre-linkage row has null args, and nothing to spawn or verify.
              ...(isPty && Array.isArray(p.args) ? { args: p.args as string[] } : {}),
              // Where the tile was started (persisted as the row's cwd), for a restart to spawn in.
              ...(isPty && typeof p.cwd === 'string' && p.cwd ? { startCwd: p.cwd as string } : {}),
              // The session-manager key the process connects under, when it is not the process's
              // own id: a PTY tile's spawn key, or the manager a PowerShell tab was attached to by an
              // earlier version — without it a reload reconnects that tab under its own id and the
              // daemon builds a fresh runspace in place of the one it had.
              ...(p.sessionKey ? { sessionKey: p.sessionKey as string } : {}),
              ...(isPty && p.daemonProcessId
                ? {
                    daemonProcessId: p.daemonProcessId as string,
                    daemonInstanceId: (p.daemonInstanceId ?? undefined) as string | undefined
                  }
                : {}),
              // A read-only terminal, by the daemon's tag on the row: its loss offers no Restart.
              ...(isPty && isReadonlyRow(p.tags) ? { readonly: true } : {}),
              // Where it was last seen working: its project while its host cannot be reached.
              ...(parsePlace(p.place) ? { lastPlace: parsePlace(p.place) } : {})
            };
          });

        const live = processes;
        const cli = extras.size > 0 ? live.find((p: any) => p.id === cliRow.id) : undefined;
        if (cli) for (const row of extras) void consoleStore.adoptExtra(cli as DesktopProcess, row as ShellRow);

        const processIds = new Set(live.map((p: any) => p.id));
        if (foregroundId && !processIds.has(foregroundId)) foregroundId = null;
        // Prefer a process that will actually connect; an unverifiable PTY tile is foreground
        // only when it is all the desktop has.
        // Never a docked one while an undocked one can take it: a front docked with no window open
        // (`bctl desktop dock`) is still the recorded front. A chat or a page is not put in front
        // here (see above); it is noted, and takes the front when it is up.
        // The rows' own placement: the dock store hears of it after this render.
        const placedAs = new Map<string, string | undefined>((d.processes ?? []).map((p: any) => [p.id, p.placement?.kind]));
        const isDocked = (id: string) => (placedAs.get(id) ? placedAs.get(id) === 'drawer' : dockStore.isDocked(d.id, id));
        // A page folded into a pane is that pane's tab, not a process in front of anything: its pane takes the front.
        const paneOf = (id: string | null) => {
          const host = id ? paneTabs.foldedHostOf(d.id, id) : null;
          return host && processIds.has(host) ? host : null;
        };
        const hostOfFront = paneOf(agentFront) ?? paneOf(foregroundId);
        if (hostOfFront) {
          agentFront = null;
          foregroundId = hostOfFront;
        }
        if (!foregroundId || isDocked(foregroundId)) {
          const undocked = live.filter((p: any) => !isDocked(p.id) && !paneOf(p.id));
          const next = fallbackForegroundProcessId(undocked.filter((p: any) => !isViewProcess(p)), isDocked);
          if (!next && !agentFront) agentFront = undocked[0]?.id ?? null;
          foregroundId = next ?? foregroundId ?? fallbackForegroundProcessId(live, isDocked);
        }
        // The chat comes back to the front once it is reopened into its row (overlay-manager).
        if (agentFront) agentProcesses.noteRestoredFront(d.id, agentFront, foregroundId);

        return {
          id: d.id, name: d.name,
          sortOrder: typeof d.sortOrder === 'number' ? d.sortOrder : undefined,
          foregroundProcessId: foregroundId,
          createdAt: d.createdAt ?? new Date().toISOString(),
          // The daemon's stored home machine (Decision 3); absent from an older daemon.
          homeHostKey: typeof d.homeHostKey === 'string' ? d.homeHostKey : null,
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
        if (rendered.length > 0 && activate) {
          ctx.setActiveDesktopId(only);
          renderedOnly = true;
        }
        return;
      }
      const before = ctx.getDesktops().flatMap((d) => d.processes.map((p) => p.id));
      ctx.setDesktops(rendered);
      const after = new Set(rendered.flatMap((d) => d.processes.map((p: { id: string }) => p.id)));
      console.debug(`[restore] rendered ${rendered.length} desktop(s); replaced processes not in the layout: ` +
        `${before.filter((id) => !after.has(id)).join(',') || 'none'}`);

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

    // Where each process sits is the daemon's (its placement); a row placed before that existed
    // carries none and leaves the window's own dock record alone.
    for (const d of uniqueDesktops) {
      if (only && d.id !== only) continue;
      dockStore.applyDockColumns(d.id, d.dockColumns);
      for (const p of d.processes ?? []) dockStore.applyPlacement(d.id, p.id, p.placement?.kind, p.placement?.column ?? null);
    }
    // Detached desktops too: the dock record's one-time move needs every row its owner holds.
    dockStore.desktopsListed(only ? allDesktops.filter((d: any) => d.id === only) : allDesktops);

    if (warm) {
      rebindWarm(only!, warm);
      reattachAgentsWarm(only!, uniqueDesktops.find((d: any) => d.id === only), warm);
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
    // A browser panel is an address: nothing to verify, nothing that can be "gone". Its page loads
    // from its process row (the command is its address); a panel the user left in front comes back
    // in front once its page is up — the rule a chat follows.
    for (const d of targets) restoreBrowserPages(d.id);
    for (const d of targets) {
      const attachments: DesktopAttachmentWire[] = Array.isArray(d.attachments) ? d.attachments : [];
      if (attachments.length === 0) continue;

      const ptys = attachments
        .filter((a) => (a.kind ?? 'pty') === 'pty')
        .map((a) => ({
          sessionId: a.id,
          command: a.command ?? '',
          ownerProcessId: a.ownerProcessId,
          daemonInstanceId: a.daemonInstanceId,
          // Where the process was started (recorded with it), so a restart can spawn there.
          cwd: typeof a.payload?.cwd === 'string' ? a.payload.cwd : null,
          argv: recordedArgv(a.payload?.argv)
        }));
      if (ptys.length > 0) recordedPtys.set(d.id, ptys);

      // Held until the desktop's session manager resolves below, because reattaching needs the
      // host the agent runs on — the chat has to be reopened against the same session it was
      // started in, not the default one.
      const agents = agentRecordsOf(attachments);
      if (agents.length > 0) recordedAgents.set(d.id, agents);

      // Widget panels need no liveness check — a binding cannot be "gone", only unresolvable —
      // so they are restored immediately. Panels whose owning process has not reconnected yet
      // come back frozen and are adopted by bindSession once it does.
      widgetPanelStore.restore(d.id, attachments, (ownerProcessId) =>
        ownerProcessId
          ? ctx.getDesktops().flatMap((x) => x.processes).find((x) => x.id === ownerProcessId)?.sessionManagerId
            ?? consoleStore.shellInfo(ownerProcessId)?.sessionManagerId
          : undefined
      );

      // Browser rows from before panels were processes: each becomes one, once.
      browserPanelStore.adoptLegacy(d.id, attachments);

      // The pane layout is a binding over process ids: nothing to verify; a pane whose process
      // did not come back is pruned when the layout is read.
      const panes = attachments.find((a) => a.kind === 'panes');
      if (panes) deps.restorePaneLayout?.(d.id, panes.payload);

      // A task is a binding too (a worktree on a host): restored at once, status re-derived, and a
      // worktree that has vanished comes back marked missing rather than dropped. Each task waits
      // for ITS owner (or a same-host adopter) to connect — `bindOwner` below — and never takes
      // whichever process on the desktop happens to have a session: that was another host's.
      // The console's other machines are no processes of the desktop, but their shells own tasks too.
      const rows = ctx.getDesktops().find((x) => x.id === d.id)?.processes ?? [];
      taskStore.restore(d.id, attachments, [...rows, ...rows.flatMap((p) =>
        consoleStore.machineShellsOf(p.id).map((s) => ({ id: s.processId, sessionManagerId: s.sessionManagerId })))]);

      // The panel is a binding too (a host and a notice id): restored at once, the notice
      // re-read from the notices store, and one no longer posted comes back marked gone.
      noticeColumn.restore(d.id, attachments);

      // The agent detail view's choices (carousel collapsed, terminals left un-stretched): a binding too.
      agentDetail.restore(d.id, attachments);

      // Which panel each folder panel opens its files in: a binding over two viewer processes.
      viewerFolderLinks.restore(d.id, attachments, ctx.getDesktops().find((x) => x.id === d.id)?.processes ?? []);

      // Which browser panel shows a served HTML page through which static server: the server ends with it.
      servedPageLinks.restore(d.id, attachments, ctx.getDesktops().find((x) => x.id === d.id)?.processes ?? []);

       // Editors carry a durable owner as well as the path and draft. They queue immediately;
       // the editor waits for that process's session instead of using whichever tab is focused.
       // Viewers also queue immediately for the
      // OverlayManager. A record with no path is malformed and dropped.
      const overlayRestores = attachments
        .filter((a): a is DesktopAttachmentWire & { kind: 'editor' | 'viewer' } =>
          a.kind === 'editor' || a.kind === 'viewer')
        .flatMap((a) => {
          const path = typeof a.payload?.path === 'string' ? a.payload.path : null;
          if (!path) return [];
          const draft = a.kind === 'editor' && typeof a.payload?.draft === 'string'
            ? a.payload.draft : undefined;
          // The editor's pinned file: a draft is restored against the absolute path and version
          // it was made on, never against what its (possibly relative) path names today.
          const identity = a.kind === 'editor' ? identityFromPayload(a.payload) : undefined;
          const round = a.kind === 'editor' && a.payload?.round && typeof a.payload.round === 'object'
            ? a.payload.round : undefined;
          const kept = a.kind === 'editor' && a.payload?.kept === true && draft !== undefined;
          return [{
            kind: a.kind, path, draft, ownerProcessId: a.ownerProcessId,
            ...(identity ? { identity } : {}),
            ...(round ? { round } : {}),
            ...(kept ? { kept: true, attachmentId: a.id } : {})
          } satisfies PendingOverlayRestore];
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
        // See the render above: a desktop-level PTY is verified against its own daemon process
        // when its record names one, spawned when it was created and never started, and
        // otherwise (a legacy record) has nothing to connect to.
        if (p.type === 'pty') {
          bringBackDesktopPty(desktop.id, p.id);
          continue;
        }
        // Through the context, inside a flushSync, like every other write here. Mutating the
        // $state proxy in place left the process rendering as `detached` until the connect's
        // `.then` reassigned it — imperceptible on a warm local connect, seconds on a cold SSH
        // one, and invisible to the rule that requires the write to paint from a WS handler.
        flushSync(() => {
          ctx.updateProcess(desktop.id, p.id, (pr) => ({ ...pr, state: 'running' }));
        });
        connectProcess(desktop.id, p.id, transcriptClaimed);
      }

      // Every process has now claimed what it can. Anything left is a record no one can bring
      // back this reload: report it rather than let it vanish.
      reportUnrestorableAgents(desktop, recordedAgents.get(desktop.id));
    }
  }

  /** Runs a step that draws, recording rather than propagating a render failure (see connectProcess). */
  function drawSafely(step: () => void): void {
    try {
      step();
    } catch (err) {
      recordDiagnostic('error', '[desktop] a reconnected process failed to draw:', err);
    }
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
    const born = lifetime;
    let connected = false;
    const connect = sessionManagerStore.createSessionManager(smKind, smUri, undefined, connectKey,
      ...connectOptions(p.connectionProfileId, opts.byUser));
    return trackConnect(connect.then((result) => {
      if (born !== lifetime) return null;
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
      void detachedRestart.hostUp(recordedHostKey(p.source),
        sessionManagerStore.getSessionManager(result.sessionManagerId)?.daemonInstanceId);
      // A tile whose terminal never started (its first connect failed): it gets that terminal, not a console.
      if (p.type === 'pty' && !p.daemonProcessId && Array.isArray(p.args) && !hasTileTerminal(p.id)) {
        exec.createDesktopPtyTerminal(p.id, { command: p.command, args: p.args }, { sessionManagerId: result.sessionManagerId });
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
      if (born !== lifetime) return null;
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

  /** Runs the root request with backoff, then renders — or exposes a retry surface. */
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
          connecting: p.type !== 'powershell' || connectsOut.has(p.id),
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
        detachedBindings.clear();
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

  // --- Agent chat reattach across reloads ---

  /** The agent-chat records (acp / copilot / claude) among a desktop's wire attachments. */
  function agentRecordsOf(attachments: DesktopAttachmentWire[]): RecordedAgentSession[] {
    return attachments
      .filter((a) => a.kind === 'acp' || a.kind === 'copilot' || a.kind === 'claude')
      .map((a) => {
        // Where the chat was launched (B2). Kept for the chat's re-record too, so a reattach
        // does not replace the launch directory with wherever the session has moved since.
        const payload = a.payload ?? {};
        const launchCwd = typeof payload.launchCwd === 'string' && payload.launchCwd ? payload.launchCwd : undefined;
        const launchHostKey = typeof payload.hostKey === 'string' && payload.hostKey ? payload.hostKey : undefined;
        rememberAgentLaunch(a.id, { launchCwd, hostKey: launchHostKey });
        return {
          sessionId: a.id,
          kind: a.kind,
          command: a.command ?? '',
          ownerProcessId: a.ownerProcessId,
          daemonInstanceId: a.daemonInstanceId,
          ...(launchCwd ? { launchCwd } : {}),
          ...(launchHostKey ? { launchHostKey } : {})
        };
      }) as RecordedAgentSession[];
  }

  /**
   * A warm reattach rebinds sessions, but NOT agent chats: their components unmounted with the
   * tab, so output, completion and permission prompts that arrived while detached went to
   * nobody. The overlay releases a detached desktop's chat slots (see `overlaysToRelease`), and
   * this reopens them the way a cold restore does — verified against the daemon's journal /
   * process list and re-attached with the transcript replayed — so the chat catches up instead
   * of showing a stale conversation. A record verification cannot confirm is reported or kept,
   * never dropped (the same contract as cold restore).
   */
  function reattachAgentsWarm(
    desktopId: string, wireDesktop: any, bindings: Map<string, DetachedProcessBinding>
  ) {
    const attachments: DesktopAttachmentWire[] = Array.isArray(wireDesktop?.attachments)
      ? wireDesktop.attachments : [];
    const agents = agentRecordsOf(attachments);
    const prior = recordedByDesktop.get(desktopId);
    recordedByDesktop.set(desktopId, { ptys: prior?.ptys ?? [], agents });
    if (agents.length === 0) return;

    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return;
    for (const p of desktop.processes) {
      const smId = bindings.get(p.id)?.sessionManagerId;
      if (smId) queueAgentsForProcess(desktopId, p.id, smId);
    }
    reportUnrestorableAgents(desktop, agents);
  }

  /**
   * Whether a process will itself bring its recorded agents back. Every non-PTY process connects
   * through {@link connectProcess}; a PTY tile only when its record carries a daemon process to
   * verify or args to spawn — a legacy pre-linkage tile has no session to ask.
   */
  /** Loads the page of every browser panel process a restored desktop holds. */
  function restoreBrowserPages(desktopId: string): void {
    for (const p of ctx.getDesktops().find((x) => x.id === desktopId)?.processes ?? []) {
      if (p.type === 'viewer' || p.type === 'panel') {
        // A viewer or a peeled-out panel has nothing to load before it can be in front: it says so itself.
        const desktop = ctx.getDesktops().find((x) => x.id === desktopId);
        if (agentProcesses.takeRestoredFront(desktopId, p.id, desktop?.foregroundProcessId ?? null)) {
          flushSync(() => ctx.setForeground(desktopId, p.id));
        }
        continue;
      }
      if (p.type !== 'browser') continue;
      void browserPanelStore.restore(p.id, p.command).then((page) => {
        const desktop = ctx.getDesktops().find((x) => x.id === desktopId);
        if (page && agentProcesses.takeRestoredFront(desktopId, p.id, desktop?.foregroundProcessId ?? null)) {
          flushSync(() => ctx.setForeground(desktopId, p.id));
        }
      });
    }
  }

  function processRestoresAgents(p: DesktopProcess): boolean {
    if (isViewProcess(p)) return false;
    return p.type !== 'pty' || !!p.daemonProcessId || Array.isArray(p.args);
  }

  /**
   * The console's machine shell a record belongs to: the one it names, or, for a chat the CLI asked for, the one on the
   * machine it was launched on. It is verified in that shell's session (onShellSettled), never in the CLI's own, which
   * would call it gone.
   */
  function shellOfRecord(r: { ownerProcessId?: string | null; launchHostKey?: string }): string | undefined {
    if (!r.ownerProcessId) return undefined;
    if (consoleStore.shellInfo(r.ownerProcessId)) return r.ownerProcessId;
    const owner = r.launchHostKey ? ctx.ownerOf(r.ownerProcessId)?.process : undefined;
    if (!owner || isSameMachine(processConnectionKey(owner), r.launchHostKey!)) return undefined;
    return consoleStore.shellOnMachine(owner.id, r.launchHostKey!);
  }

  /**
   * The recorded agents one process is responsible for: the ones it owns, plus — for the desktop's
   * anchor (its foreground process) — every record whose owner cannot restore itself.
   *
   * `LayoutService.RemoveProcess` keeps the desktop's attachment rows, so closing the tab a chat
   * came from strands a running agent whose `ownerProcessId` no longer names any process. The
   * record used to match nothing and be dropped on the floor: unreachable on every reload, never
   * reported. It is adopted by the anchor instead, and its owner rewritten so the reopened chat
   * binds to a process that actually exists. An owner that is present but inert (a legacy PTY
   * tile) is handled the same way. Exactly one process claims any record — only the anchor takes
   * unowned ones — so two processes cannot resurrect the same chat.
   */
  function agentsForProcess(
    desktopId: string, processId: string, anchor: boolean,
    recorded: RecordedAgentSession[] | undefined
  ): RecordedAgentSession[] {
    if (!recorded || recorded.length === 0) return [];
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    let claimed = (r: RecordedAgentSession): boolean => {
      if (shellOfRecord(r)) return false;
      if (r.ownerProcessId === processId) return true;
      if (!anchor) return false;
      const owner = r.ownerProcessId
        ? desktop?.processes.find((p) => p.id === r.ownerProcessId)
        : undefined;
      return !owner || !processRestoresAgents(owner);
    };
    return recorded.filter(claimed).map((r) =>
      r.ownerProcessId === processId ? r : { ...r, ownerProcessId: processId });
  }

  /**
   * The recorded agents no process on this desktop will bring back.
   *
   * A process restores agents only if it will itself connect ({@link processRestoresAgents}): a
   * legacy PTY tile is an inert row with no daemon to verify and no args to spawn, and a desktop
   * with no processes has nothing at all. Every other record is claimed by {@link agentsForProcess}
   * — its owner, or the anchor adopting an absent/inert owner's record — so what remains here is
   * exactly the set that would otherwise be dropped on the floor.
   */
  function agentsNoProcessRestores(
    desktop: Desktop, recorded: RecordedAgentSession[] | undefined
  ): RecordedAgentSession[] {
    if (!recorded || recorded.length === 0) return [];
    const anchor = desktop.processes.find((p) => p.id === desktop.foregroundProcessId);
    const anchorRestores = !!anchor && processRestoresAgents(anchor);
    return recorded.filter((r) => {
      const owner = r.ownerProcessId
        ? desktop.processes.find((p) => p.id === r.ownerProcessId)
        : undefined;
      if (shellOfRecord(r)) return false;
      // Its own owner will claim it; otherwise only the anchor could, and it cannot.
      if (owner && processRestoresAgents(owner)) return false;
      return !anchorRestores;
    });
  }

  /**
   * Reports every recorded agent an unrestorable desktop would otherwise drop on the floor.
   *
   * The desktop cannot verify or reattach its chats — but the daemon that owns them may still be
   * running them, so this is "could not verify", not "gone". The records are kept; only the
   * user's dismiss retires them, so a reload does not report the same loss forever.
   */
  function reportUnrestorableAgents(desktop: Desktop, recorded: RecordedAgentSession[] | undefined) {
    const stranded = agentsNoProcessRestores(desktop, recorded);
    if (stranded.length === 0) return;
    interruptions.report({
      sessionManagerId: desktop.id,
      sessionIds: stranded.map((r) => r.sessionId),
      reason: 'unverified',
      what: 'agent chat',
      detail: 'no process on this desktop can reattach it',
      retire: (sessionId) => deps.forgetAgentSession(sessionId)
    });
    // A WS reply callback: the banner paints now (flush-sync rule).
    flushSync();
  }

  /**
   * Queues a PTY tile's own recorded agents once its session is up — the same job
   * {@link connectProcess} does for a PowerShell tab. Without this a chat owned by a terminal
   * tile was never verified at all: the tile branch calls {@link bringBackDesktopPty} and moves
   * on, so the record sat in the layout, reachable by nothing.
   */
  function queueAgentsForProcess(desktopId: string, processId: string, sessionManagerId: string) {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return;
    ctx.noteOwnerBack(processId, sessionManagerId);
    queueAgentRestores(desktopId, processId,
      agentsForProcess(desktopId, processId, desktop.foregroundProcessId === processId,
        recordedByDesktop.get(desktopId)?.agents),
      sessionManagerId);
  }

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

    // One verification per surface. ACP chats are verified against the host's ACP journal
    // (acp:list / acp:attach). A Claude chat has no journal at all — it rides a pipes process in
    // the process:* id-space — so it is verified against the session manager's process list. A
    // `copilot` record is a LEGACY Copilot SDK chat: nothing runs behind it any more, so it is
    // reopened read-only over the transcript its host kept, or reported as lost.
    queueKindRestores(desktopId, ownerProcessId, recorded.filter((r) => (r.kind ?? 'acp') === 'acp'),
      sessionManagerId);
    queueLegacyCopilotRestores(desktopId, ownerProcessId, recorded.filter((r) => r.kind === 'copilot'),
      sessionManagerId);
    queueClaudeRestores(desktopId, ownerProcessId, recorded.filter((r) => r.kind === 'claude'),
      sessionManagerId);
  }

  /**
   * Sorts recorded agent chats that are NOT in the live list by the backend's verdict for each
   * (`restore-verdict.ts`): exited, lost to a daemon restart, or unverified.
   *
   * Same split as the inline-PTY path (see reattachPtySessions): an exit's record is forgotten; a
   * restart casualty's is KEPT and the loss is reported — through the interruptions store only. An
   * agent chat is a per-DESKTOP overlay with no owning process, so there is no pane it belongs
   * in: the tombstone this used to append to the foreground process's transcript sat in a tab
   * the record never named, with prose explaining as much. The banner names the loss instead.
   * An unverified one is kept too, and reported as such: nothing proved it gone.
   */
  function reportDeadAgentRecords(
    sessionManagerId: string,
    kind: string,
    dead: RecordedAgentSession[],
    verdicts: RestoreVerdicts,
    /**
     * Claims recovery before the verdict is acted on. The caller must verify a transcript or
     * require a proven restart for the Claude transcript lookup. A recovered chat can be recorded
     * against the current daemon on a previous reload.
     */
    recover?: (record: RecordedAgentSession) => boolean,
    /** Verifies the unverified records again — only those. */
    retry?: (records: RecordedAgentSession[]) => void
  ) {
    if (dead.length === 0) return;
    const lost: string[] = [];
    const unverifiedRecords: RecordedAgentSession[] = [];

    for (const r of dead) {
      if (recover?.(r)) continue;
      const v = verdictFor(verdicts, r.sessionId);
      if (v.verdict === 'exited') {
        deps.forgetAgentSession(r.sessionId);
      } else if (v.verdict === 'daemon-restarted') {
        lost.push(r.sessionId);
      } else {
        // Unverified — or 'alive' for a record the list did not show running, a reply that
        // contradicts itself and so proves nothing either. Same answer as the PTY paths.
        unverifiedRecords.push(r);
      }
    }
    const unverified = unverifiedRecords.map((r) => r.sessionId);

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
    if (unverified.length > 0) {
      // Could not VERIFY is not dead: kept, and said so. The user may retry or retire it.
      interruptions.report({
        sessionManagerId,
        sessionIds: unverified,
        reason: 'unverified',
        what: `/${kind} agent chat`,
        retry: retry ? () => retry(unverifiedRecords) : undefined,
        retire: (sessionId) => deps.forgetAgentSession(sessionId)
      });
    }
    // Called from a list reply's callback: flush after the write (flush-sync rule).
    if (lost.length > 0 || unverified.length > 0) flushSync();
  }

  /**
   * Publishes EVERY verified agent chat of one kind for its desktop's overlay — live ones first,
   * then the ones only a transcript survived of, each newest-first (the backend lists records by
   * created_at) — and each naming the process that owns it.
   *
   * This used to publish only the newest, on the grounds that the overlay holds one chat per
   * kind; every other survivor stayed recorded and running but unreachable. Restore's job is to
   * say what came back; which of them a consumer can show at once is the consumer's decision.
   * Ordering keeps today's single-slot overlay on the same choice it made before: the newest
   * live chat opens, and it outranks a recovered one.
   */
  function publishAgentRestores(
    desktopId: string,
    ownerProcessId: string,
    kind: string,
    sessionManagerId: string,
    live: RecordedAgentSession[],
    recovered: RecordedAgentSession[]
  ) {
    const ordered = [
      ...[...live].reverse().map((r) => ({ r, recovered: false })),
      ...[...recovered].reverse().map((r) => ({ r, recovered: true }))
    ];
    if (ordered.length === 0) return;
    for (const { r, recovered: isRecovered } of ordered) {
      const restore: PendingAgentRestore = {
        sessionId: r.sessionId,
        kind,
        command: r.command || undefined,
        sessionManagerId,
        ownerProcessId: r.ownerProcessId ?? ownerProcessId,
        ...(isRecovered ? { recovered: true } : {}),
        ...(r.launchCwd ? { launchCwd: r.launchCwd } : {}),
        ...(r.launchHostKey ? { launchHostKey: r.launchHostKey } : {})
      };
      ctx.setPendingAgentRestore(desktopId, restore);
    }
    // Written from a list reply's callback: flush so the overlay picks them up now.
    flushSync();
  }

  /** How to drop each list still out. Its outcome is about a layout `reset()` has forgotten, so nobody may act on it. */
  const openLists = new Set<() => void>();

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
    const endWork = beginWork();
    const abandoned = new AbortController();
    const abandon = () => {
      openLists.delete(abandon);
      if (done) return;
      done = true;
      legacyUnsub();
      abandoned.abort();
      endWork();
    };
    openLists.add(abandon);
    const finish = (outcome: { ok: true; value: T } | { ok: false; message: string }) => {
      if (done) return;
      done = true;
      openLists.delete(abandon);
      legacyUnsub();
      // Settled by a reply without an id: the correlated request has nothing left to wait for.
      abandoned.abort();
      try {
        settle(outcome);
      } finally {
        // After the consumer ran, so whatever it starts in turn is counted before this ends.
        endWork();
      }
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
      timeoutMs: VERIFY_TIMEOUT_MS,
      signal: abandoned.signal
    }).then((outcome) => {
      finish(outcome.ok
        ? { ok: true, value: outcome.value }
        : { ok: false, message: outcome.error.message });
    });
  }

  /**
   * Verifies recorded Claude chats against the session manager's live process list and publishes
   * every survivor. Same contract as queueKindRestores — dead records are forgotten, a timeout
   * keeps them (could not VERIFY is not the same as dead) — but the liveness question goes to
   * `sm:list-processes`, the same answer inline-PTY reattach uses, because a /claude chat IS a
   * process, not a journaled agent session.
   */
  function queueClaudeRestores(
    desktopId: string,
    ownerProcessId: string,
    records: RecordedAgentSession[],
    sessionManagerId: string
  ) {
    if (records.length === 0) return;

    listRequest<{
      processes: Array<{ id: string; state: string }> | null;
      verdicts?: RestoreVerdicts;
      /** Recorded pipes chats whose transcript the daemon kept past an exit (sm.listProcesses transcriptsFor). */
      keptTranscripts?: string[];
    }>('sm:list-processes', 'sm:processes', ['sm:error'],
      { sessionManagerId, verify: verifyRecords(records.map((r) => ({ id: r.sessionId, daemonInstanceId: r.daemonInstanceId }))) },
      sessionManagerId,
    (outcome) => {
      if (!outcome.ok) {
        // Could not VERIFY, which is not the same as dead. The records are KEPT and the failure
        // is surfaced with a retry rather than swallowed — a silent give-up is indistinguishable
        // from a successful list that said "nothing here".
        restoreStatus.reportVerifyFailure({
          desktopId,
          sessionManagerId,
          what: '/claude chats',
          message: outcome.message,
          retry: () => queueClaudeRestores(desktopId, ownerProcessId, records, sessionManagerId)
        });
        flushSync();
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
      // and the chat reads it back read-only.
      const recovered: RecordedAgentSession[] = [];
      reportDeadAgentRecords(
        sessionManagerId, 'claude', records.filter((r) => !alive.has(r.sessionId)),
        outcome.value.verdicts,
        (r) => {
          // Reopened read-only over the daemon's persisted stream when the restart took it, or when
          // the CLI exited and the daemon says it kept the transcript (an exit keeps it; only Close
          // forgets) — the daemon's verdict, the same one the journals give as `transcriptKept`.
          const verdict = verdictFor(outcome.value.verdicts, r.sessionId).verdict;
          // It may still run (a server that crashed left it, and the new one has not reached it yet): opened read-only it
          // would offer to resume, beside the CLI that writes the conversation. Reported, and verified again.
          if (verdict === 'unverified' || verdict === 'alive') return false;
          const kept = Array.isArray(outcome.value.keptTranscripts) && outcome.value.keptTranscripts.includes(r.sessionId);
          if (!kept && verdict !== 'daemon-restarted') return false;
          recovered.push(r);
          return true;
        },
        (again) => queueClaudeRestores(desktopId, ownerProcessId, again, sessionManagerId));
      // Verified again and running after all: the report goes, its record stays.
      for (const r of live) if (interruptions.reasonFor(r.sessionId) === 'unverified') interruptions.recovered(r.sessionId);
      publishAgentRestores(desktopId, ownerProcessId, 'claude', sessionManagerId, live, recovered);
      flushSync();
    });
  }

  /**
   * Legacy Copilot SDK chats (`kind: 'copilot'` records). BeagleTerm no longer runs the SDK, so
   * there is no journal to list and nothing to attach: each record's transcript is asked for
   * (`copilot:transcript`). Found → a recovered, read-only chat over it. Not found → the loss is
   * reported (never dropped silently), and Dismiss retires the record. A failed read is "could not
   * verify": the records are kept and the failure offered for retry.
   */
  function queueLegacyCopilotRestores(
    desktopId: string,
    ownerProcessId: string,
    records: RecordedAgentSession[],
    sessionManagerId: string
  ) {
    if (records.length === 0) return;
    const endWork = beginWork();
    const born = lifetime;
    void Promise.all(records.map((r) =>
      requestCopilotTranscript(sessionManagerId, r.sessionId, VERIFY_TIMEOUT_MS).then((outcome) => ({ r, outcome }))
    )).then((answers) => {
      if (born !== lifetime) return; // reset() ended the work
      try {
        const failed = answers.filter((a) => !a.outcome.ok);
        const found = answers.filter((a) => a.outcome.ok && a.outcome.value.found).map((a) => a.r);
        const lost = answers.filter((a) => a.outcome.ok && !a.outcome.value.found).map((a) => a.r.sessionId);
        if (failed.length < answers.length) restoreStatus.clearVerifyFailures(sessionManagerId);
        if (failed.length > 0) {
          // Could not VERIFY is not gone: the records are kept and the failure offered for retry.
          const first = failed[0].outcome;
          restoreStatus.reportVerifyFailure({
            desktopId,
            sessionManagerId,
            what: '/copilot agent chats',
            message: first.ok ? '' : first.error.message,
            retry: () => queueLegacyCopilotRestores(desktopId, ownerProcessId, failed.map((a) => a.r), sessionManagerId)
          });
        }
        if (lost.length > 0) {
          interruptions.report({
            sessionManagerId,
            sessionIds: lost,
            reason: 'daemon-restarted',
            what: '/copilot agent chat',
            // Dismissing retires the layout record, or the same loss is reported every reload.
            retire: (sessionId) => deps.forgetAgentSession(sessionId)
          });
        }
        if (found.length > 0) publishAgentRestores(desktopId, ownerProcessId, 'copilot', sessionManagerId, [], found);
        // Settled from replies: flush after the writes (flush-sync rule).
        flushSync();
      } finally {
        endWork();
      }
    });
  }

  function queueKindRestores(
    desktopId: string,
    ownerProcessId: string,
    records: RecordedAgentSession[],
    sessionManagerId: string
  ) {
    if (records.length === 0) return;
    const kind = 'acp';

    listRequest<{
      sessions: Array<{ sessionId: string; exited?: boolean; recovered?: boolean; transcriptKept?: boolean }> | null;
      verdicts?: RestoreVerdicts;
    }>(`${kind}:list`, `${kind}:sessions`, [`${kind}:error`],
      { sessionManagerId, verify: verifyRecords(records.map((r) => ({ id: r.sessionId, daemonInstanceId: r.daemonInstanceId }))) },
      sessionManagerId,
    (outcome) => {
      if (!outcome.ok) {
        // A failure means we could not VERIFY, not that the agents are dead. KEEP the records —
        // a slow reconnect must not permanently delete a running agent from the layout — and
        // offer the retry, which is what separates this from the silent give-up it replaced.
        restoreStatus.reportVerifyFailure({
          desktopId,
          sessionManagerId,
          what: `/${kind} agent chats`,
          message: outcome.message,
          retry: () => queueKindRestores(desktopId, ownerProcessId, records, sessionManagerId)
        });
        flushSync();
        return;
      }
      restoreStatus.clearVerifyFailures(sessionManagerId);

      const sessions = outcome.value.sessions ?? [];
      const alive = new Set(sessions.filter((x) => !x.exited).map((x) => x.sessionId));
      // Sessions whose agent is gone but whose conversation the journal kept: read back from a
      // previous daemon's transcript store (`recovered`), or exited on this one with the transcript
      // persisted (`transcriptKept`, the journal's verdict). Attachable: the replay hands it back.
      const recoverable = new Set(sessions.filter((x) => x.recovered || x.transcriptKept).map((x) => x.sessionId));

      // Records whose agent is gone are dropped now rather than reopened as a chat that can
      // never connect — otherwise a dead record reattaches, fails, and comes back every reload.
      // Unless the daemon itself is gone, in which case they are casualties, kept and reported
      // — or, when the host still holds their transcript, reopened read-only over it.
      //
      // EVERY survivor is published, not just the newest: the others used to stay recorded and
      // running with no way back to them. Ending an agent is a decision only the user makes, and
      // leaving it unreachable was that decision made for them by omission.
      const live = records.filter((r) => alive.has(r.sessionId));
      const recovered: RecordedAgentSession[] = [];
      reportDeadAgentRecords(
        sessionManagerId, kind, records.filter((r) => !alive.has(r.sessionId)),
        outcome.value.verdicts,
        (r) => {
          if (!recoverable.has(r.sessionId)) return false;
          recovered.push(r);
          return true;
        },
        (again) => queueKindRestores(desktopId, ownerProcessId, again, sessionManagerId));
      // Its record is gone, but a chat of it may be open here (a reconnect): it is told, or it goes on as if its agent ran.
      for (const { sessionId } of records) {
        if (alive.has(sessionId) || recoverable.has(sessionId) || verdictFor(outcome.value.verdicts, sessionId).verdict !== 'exited') continue;
        ctx.noteAgentEnded(sessionId);
      }
      publishAgentRestores(desktopId, ownerProcessId, kind, sessionManagerId, live, recovered);
      flushSync();
    });
  }

  /**
   * Refills a restored PowerShell tab's transcript from the daemon's console history.
   *
   * The runspace reattach brings back the session's variables and cwd; this brings back the
   * visible record of what ran there — commands, their rich output, exit codes — which
   * previously existed only server-side, so every reload opened onto a blank scrollback.
   *
   * Fills only a transcript the USER has not written to: by the time a slow reply lands the user
   * may have run something, and history must never clobber the present. Blocks restore rendered
   * itself — a tombstone, a reattached terminal — are not the user's (see `isRestoreOwnBlock`).
   *
   * A correlated request with a silence deadline, through the same `listRequest` the liveness
   * lists use. `SmHandler.HandleSmGetHistoryAsync` echoes the request's ids on `sm:history` and on
   * `sm:error`, so the correlated half settles on either and on silence; the uncorrelated half is
   * only the fallback for a host that predates the echo (it accepts a reply carrying no id at
   * all). A failure leaves the tab as it already was — history is a record of the past, and not
   * getting it deletes nothing.
   */
  /**
   * A CLI machine shell's history joins the CLI's list (docs/features/cli.md): each command keeps its machine and the
   * CLI order its daemon stored with it. Only commands the CLI does not already show are added; nothing is replaced.
   * One still running is bound as a restored tab's is, and the terminals and chats recorded as the shell's come back in
   * the CLI, attached through the shell's session.
   */
  consoleStore.onShellSettled((shellId) => {
    const info = consoleStore.shellInfo(shellId);
    if (!info?.sessionManagerId) return;
    const sessionManagerId = info.sessionManagerId;
    const desktopId = ctx.ownerOf(info.cliId)?.desktopId;
    if (desktopId) {
      // The panels and tasks of this shell, as for a tab that connected (connectProcess).
      drawSafely(() => widgetPanelStore.bindSession(desktopId, shellId, sessionManagerId));
      drawSafely(() => taskStore.bindOwner(desktopId, shellId, sessionManagerId));
    }
    bringBackShellWork(shellId, info.cliId, sessionManagerId);
    const seen = noteCompletions(sessionManagerId);
    listRequest<{ entries: HistoryEntryWire[] | null; recovered?: HistoryRecoveryWire | null; clearedThroughSeq?: number | null; clearedExecutionIds?: string[] | null; clearedCommands?: string[] | null }>(
      'sm:get-history', 'sm:history', ['sm:error'], { sessionManagerId }, sessionManagerId, (outcome) => {
        seen.stop();
        tidySpares(info.cliId);
        if (!outcome.ok) return;
        recallCleared(info.cliId, clearedCommandsOf(outcome.value), info.hostKey);
        if (!Array.isArray(outcome.value.entries) || outcome.value.entries.length === 0) return;
        const rebuilt = rebuildExecutionsFromHistory(outcome.value.entries, sessionManagerId, sessionManagerId,
          outcome.value.recovered, clearedThroughOf(outcome.value), clearedExecutionsOf(outcome.value));
        let bound: string[] = [];
        let standIns: string[] = [];
        ctx.updateProcessState(info.cliId, (state) => {
          endCutOffCommands(state, rebuilt);
          const have = new Set(state.executions.map((e) => e.id));
          const added = rebuilt.filter((e) => !have.has(e.id)).map((e): Execution =>
            ({ ...e, hostKey: info.hostKey, ...(e.consoleSeq ? {} : { orderApproximate: true }) }));
          bound = bindStillRunning(state, info.cliId, sessionManagerId, added, seen.completed);
          for (const e of added) joinedExecutionIds.add(e.id);
          standIns = dropStandIns(state, added, bound);
          state.executions.push(...added);
        });
        for (const id of standIns) ctx.retireExecution(id);
        enterBound(info.cliId, sessionManagerId, rebuilt, bound);
        flushSync();
      });
  });

  /** Executions that came from a machine shell's history: not the user's in this page, so the CLI's own still fills in. */
  const joinedExecutionIds = new Set<string>();
  /** Machine shells whose recorded chats were asked for: once per page, as for a tab. */
  const shellAgentsQueued = new Set<string>();

  function bringBackShellWork(shellId: string, cliId: string, sessionManagerId: string) {
    const desktopId = ctx.ownerOf(cliId)?.desktopId;
    const recorded = desktopId ? recordedByDesktop.get(desktopId) : undefined;
    if (!desktopId || !recorded) return;
    const inCli = <T extends { ownerProcessId?: string | null }>(records: T[]): T[] =>
      records.filter((r) => shellOfRecord(r) === shellId).map((r) => ({ ...r, ownerProcessId: cliId }));
    const ptys = inCli(recorded.ptys);
    if (ptys.length > 0) reattachPtySessions(cliId, sessionManagerId, ptys, false, desktopId);
    if (shellAgentsQueued.has(shellId)) return;
    shellAgentsQueued.add(shellId);
    queueAgentRestores(desktopId, cliId, inCli(recorded.agents), sessionManagerId);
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

  /** Completions of a session's commands while its history is on its way: they reach a page that has no block for them yet. */
  function noteCompletions(sessionManagerId: string): { completed: Map<string, number>; stop: () => void } {
    const completed = new Map<string, number>();
    const stop = trackUntilFired(on<{ sessionId?: string; executionId?: string; exitCode?: number }>('sm:complete', (p) => {
      if (p.sessionId === sessionManagerId && p.executionId) completed.set(p.executionId, p.exitCode ?? 0);
    }));
    return { completed, stop };
  }

  /**
   * The commands of a history that are still running, bound as the live executions they are — routed, so the rest of
   * their output and their completion land on their blocks, and active, so Ctrl+C has an execution id to cancel. One
   * that ended meanwhile is ended. Answers the ids bound.
   */
  function bindStillRunning(state: Pick<TabState, 'activeExecutionIds' | 'heldShells'>, processId: string, sessionManagerId: string,
    executions: readonly Execution[], completed: ReadonlyMap<string, number>): string[] {
    const bound: string[] = [];
    for (const e of executions) {
      if (!isStillRunning(e)) continue;
      const exitCode = completed.get(e.id);
      if (exitCode !== undefined) {
        // Ended while the page was reloading: a hydration, not a live transition.
        endExecution(e, { exit: exitCode, reason: 'complete', hydrating: true });
        continue;
      }
      ctx.setExecutionProcess(e.id, processId);
      if (!state.activeExecutionIds.includes(e.id)) state.activeExecutionIds.push(e.id);
      releaseShell(state, e.id);
      bound.push(e.id);
      // Its terminal, as `sm:terminal` adopts it live: this page never spawned it, so without
      // an entry its input, resize and kill would route to the default session manager.
      for (const o of e.outputs) {
        if (o.type === 'pty' && o.attachSessionId) processStore.adoptProcess(o.attachSessionId, sessionManagerId, e.command);
      }
    }
    return bound;
  }

  /**
   * A command's terminal (`sm:terminal`) is recorded twice: as an inline-PTY attachment, which reattach may already have
   * drawn as a block of its own, and in the history, inside the command that opened it. The command's block is the real
   * one — its completion lands on it — so restore's stand-in goes, and the terminal shows once. Dropping the stand-in only
   * detaches its view; the rebuilt block attaches the same process. (History first, reattach finds the command's block
   * by the process id and draws nothing.) Answers the blocks dropped, for the caller to retire.
   */
  function dropStandIns(state: { executions: Execution[]; activeExecutionIds: string[] }, rebuilt: readonly Execution[],
    bound: readonly string[]): string[] {
    const held = new Set(rebuilt.filter((e) => bound.includes(e.id)).flatMap((e) =>
      e.outputs.flatMap((o) => (o.type === 'pty' && o.attachSessionId ? [o.attachSessionId] : []))));
    const gone = new Set(state.executions.filter((e) => restoredPtyExecutionIds.has(e.id)
      && e.outputs.some((o) => o.type === 'pty' && !!o.attachSessionId && held.has(o.attachSessionId))).map((e) => e.id));
    if (gone.size > 0) {
      state.executions = state.executions.filter((e) => !gone.has(e.id));
      state.activeExecutionIds = state.activeExecutionIds.filter((id) => !gone.has(id));
    }
    return [...gone];
  }

  /** What follows once the blocks of {@link bindStillRunning} exist: their turns, the output held for them, their questions. */
  function enterBound(processId: string, sessionManagerId: string, executions: readonly Execution[], bound: readonly string[]) {
    // Live turns again — entered, not started: nothing ends or begins on a restore.
    const desktopId = ctx.ownerOf(processId)?.desktopId;
    if (desktopId && bound.length > 0) {
      turnIndex.hydrate(executions.filter((e) => bound.includes(e.id)).map((e) => ({
        workKey: commandWorkKey(processId, e.id), executionId: e.id, processId, desktopId,
        command: e.command, startedAt: e.startTime.getTime(), pty: false
      })));
    }
    // Output produced while the reply was in flight had no route and was held; the start that normally releases held
    // frames (`sm:exec:started`) never comes for a restored command. Released after the block exists, in order.
    for (const id of bound) exec.releaseEarlyEvents(id);
    // It may be waiting on a question (Read-Host), asked of the page that went: ask the daemon which are open.
    if (bound.length > 0) void exec.restorePrompts?.(sessionManagerId);
  }

  /** Commands whose output was cleared come back for recall only, ahead of what the page has cleared since. */
  function recallCleared(processId: string, commands: string[], hostKey?: string) {
    if (commands.length === 0) return;
    ctx.updateProcessState(processId, (state) => {
      const here = state.clearedCommands ?? [];
      const mine = here.filter((c) => c.hostKey === hostKey);
      const known = new Set(mine.map((c) => c.command));
      state.clearedCommands = withClearedCommands(commands.filter((c) => !known.has(c)).map((command) => ({ command, ...(hostKey ? { hostKey } : {}) })), here);
    });
  }

  function restoreTranscript(processId: string, sessionManagerId: string) {
    // A command still running when the history was read comes back open (see `isStillRunning`).
    // If it finishes while the reply is in flight, its `sm:complete` reaches a page that has no
    // block for it yet and is dropped — and the block would then wait for a completion that has
    // already gone by. Remember the completions seen meanwhile and apply them with the history.
    // Dropped by the settle below (the request ends on a reply, an error, silence or a dropped
    // link), or by a cleanup, which ends the request without one.
    const seen = noteCompletions(sessionManagerId);
    restoreResults.begin(processId);

    listRequest<{
      sessionManagerId?: string | null;
      entries: HistoryEntryWire[] | null;
      recovered?: HistoryRecoveryWire | null;
      clearedThroughSeq?: number | null;
      clearedExecutionIds?: string[] | null;
    }>('sm:get-history', 'sm:history', ['sm:error'], { sessionManagerId }, sessionManagerId,
    (outcome) => {
      seen.stop();
      if (!outcome.ok) {
        console.warn('[desktop] could not restore console history:', outcome.message);
        // What restore could not learn is said, never guessed (restore-results.svelte.ts).
        restoreResults.settle(processId, { kind: 'unresolved', reason: 'history-failed' });
        return;
      }
      /** Still-running executions the fill bound to this process. */
      const bound: string[] = [];
      /** Restore's own terminal blocks the history showed inside their command (below). */
      const supersededStandIns: string[] = [];
      const payload = outcome.value;
      const settleHistory = (executions: readonly Execution[]) => {
        const ended = new Map<string, { exit?: number }>();
        const running: string[] = [];
        for (const e of executions) {
          const key = commandWorkKey(processId, e.id);
          if (isStillRunning(e)) running.push(key);
          else ended.set(key, { exit: e.exitCode });
        }
        restoreResults.settle(processId, { kind: 'history-hydrated', ended, running });
      };
      if (!Array.isArray(payload.entries) || payload.entries.length === 0) {
        settleHistory([]);
        return;
      }

      // `recovered` names the entries a previous daemon persisted; the executions rebuilt from
      // those are marked so the transcript shows where the restart fell. What an older window or
      // daemon only marked as cleared is left out here (console-clear.ts).
      const rebuilt = rebuildExecutionsFromHistory(
        payload.entries, sessionManagerId, sessionManagerId, payload.recovered, clearedThroughOf(payload),
        clearedExecutionsOf(payload));
      if (rebuilt.length === 0) {
        settleHistory([]);
        return;
      }

      ctx.updateProcessState(processId, (state) => {
        endCutOffCommands(state, rebuilt);
        // "Empty" means nothing the USER put here. A tombstone for a session the daemon restart
        // took, and a terminal restore reattached, are restore's own doing, and both land before
        // this reply — the list is asked first. Counting them refused history to exactly the
        // panes that most need it: after a restart (the daemon persisted it for this), and on
        // any desktop still running a terminal. History goes ahead of them: what ran, then
        // what is still running or was lost.
        if (state.executions.some((e) => !isRestoreOwnBlock(e) && !joinedExecutionIds.has(e.id))) return;

        // The command that was running across the reload is still running: the manager kept its
        // id through the reattach and its notifications follow this client. Bind it as the live
        // execution it is — routed, so the rest of its output and its completion land on this
        // block, and active, so Ctrl+C has an execution id to cancel. Bound here, inside the
        // fill, so a refused fill never leaves a route to a block that does not exist.
        bound.push(...bindStillRunning(state, processId, sessionManagerId, rebuilt, seen.completed));
        supersededStandIns.push(...dropStandIns(state, rebuilt, bound));
        state.executions = [...rebuilt, ...state.executions];
      });
      // Their routes, live-session entries and turns go with them (a turn is re-entered below,
      // under the command, as it was live). Retiring never kills: the process is the daemon's.
      for (const id of supersededStandIns) ctx.retireExecution(id);
      settleHistory(rebuilt);
      enterBound(processId, sessionManagerId, rebuilt, bound);
      // This settles from a WS reply: paint now, not on the next interaction. Flushed after the
      // write so the mutation also happens under vitest's no-op `flushSync(fn)`.
      flushSync();
    });
  }

  /**
   * The server went and came back while this page stayed up, so its blocks are still here — among them the command
   * that was running, which nobody will ever complete: the daemon that ran it is gone, and the one that answers has
   * it in its history as cut off. It kept saying "Running..." (and the prompt "type to queue") for good. Ended here as
   * that history has it, with what the history says about the cut; its output stays as the page has it.
   *
   * The link can also go alone, with the server and the command untouched. A command that ended meanwhile told no page,
   * so its block said "Running..." for good as well. It ends as the history has it, with the history's output: the page
   * missed what was printed while the link was down. The history keeps a command's first rows only, so where the page has
   * more it keeps its own and says that some is missing. Only on a recorded end: no end recorded is a command still running.
   */
  function endCutOffCommands(state: Pick<TabState, 'executions' | 'activeExecutionIds' | 'heldShells'>, rebuilt: readonly Execution[]) {
    const ended = new Map(rebuilt.filter((e) => (e.recovered ? !isStillRunning(e) : e.endTime !== undefined)).map((e) => [e.id, e]));
    // A docked one has no block here, and a cleared one neither: its shell is free all the same.
    for (const id of ended.keys()) releaseShell(state, id);
    for (const e of state.executions) {
      const past = ended.get(e.id);
      // One sent to the background has an end time already, and still says "(backgrounded)" until it ends.
      if (!past || !(isStillRunning(e) || (e.backgrounded && !past.recovered)) || isRestoreOwnBlock(e)) continue;
      if (!past.recovered) {
        if (totalOf(past.outputs) >= totalOf(e.outputs)) {
          if (past.outputs.length > 0) e.outputs = past.outputs;
        } else {
          e.outputs = appendCappedOutputs(e.outputs, [{
            type: 'info', message: 'The connection dropped while this ran. What it printed meanwhile may be missing here.'
          }]);
        }
        endExecution(e, { exit: past.exitCode, endTime: past.endTime, reason: 'complete' });
        state.activeExecutionIds = state.activeExecutionIds.filter((id) => id !== e.id);
        // Its output is whole: a frame still under way is not added a second time.
        ctx.deleteExecutionProcess(e.id);
        continue;
      }
      // Its own terminal, if it had one, is the process id-space's to verify.
      if (e.outputs.some((o) => o.type === 'pty')) continue;
      const last = past.outputs.at(-1);
      if (last && (past.cutOff || last.type === 'error')) e.outputs = [...e.outputs, last];
      e.recovered = past.recovered;
      if (past.cutOff) e.cutOff = true;
      if (past.exitCode === undefined) e.cancelled = true;
      endExecution(e, { exit: past.exitCode, endTime: past.endTime, reason: 'lost' });
      state.activeExecutionIds = state.activeExecutionIds.filter((id) => id !== e.id);
    }
  }

  /** A block restore itself rendered — a restart tombstone or a reattached terminal. */
  function isRestoreOwnBlock(e: { id: string; lostSessionId?: string }): boolean {
    return !!e.lostSessionId || restoredPtyExecutionIds.has(e.id);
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
    recorded: RecordedPtySession[],
    isDesktopFallbackOwner: boolean,
    desktopId?: string
  ) {
    // Claim this process's records, and — for the desktop's anchor — every record no process on
    // the desktop can claim for itself: one with no owner (written before the owner was known),
    // one whose owner is no longer on the desktop (`LayoutService.RemoveProcess` keeps attachment
    // rows, so closing the PowerShell process a terminal came from left it naming nothing), and
    // one owned by a PTY tile (only PowerShell processes verify inline terminals). The same
    // adoption agent chats get (agentsForProcess). Exactly one process is the anchor, so two
    // processes on one desktop can never both resurrect the same terminal; an adopted record is
    // re-owned here, and re-recorded under its new owner when its block binds.
    const desktop = desktopId ? ctx.getDesktops().find((d) => d.id === desktopId) : undefined;
    const isAnchor = desktop
      ? ptyAnchorOf(desktop) === ownerProcessId
      : isDesktopFallbackOwner;
    const mine = recorded
      .filter((r) => {
        // A terminal a tile already holds (docked out of this transcript) is the tile's to verify.
        // Reattaching it here as well made a second block whose attach took the tile's stream.
        if (heldByTile(r.sessionId)) return false;
        if (r.ownerProcessId === ownerProcessId) return true;
        if (!isAnchor || shellOfRecord(r)) return false;
        if (!r.ownerProcessId) return true;
        const owner = desktop?.processes.find((p) => p.id === r.ownerProcessId);
        return !owner || owner.type === 'pty';
      })
      .map((r) => (r.ownerProcessId === ownerProcessId ? r : { ...r, ownerProcessId }));
    if (mine.length === 0) return;

    listRequest<{
      processes: Array<{ id: string; kind?: string; state: string; name?: string }> | null;
      verdicts?: RestoreVerdicts;
      /** OSC 7577: recorded terminals whose program left a resume command on the host (`resumeFor`). */
      resumable?: unknown;
      /** What a stop or replace cut off and the daemon decided comes back by itself (its shutdown ledger). */
      continuable?: unknown;
    }>('sm:list-processes', 'sm:processes', ['sm:error'],
      { sessionManagerId, verify: verifyRecords(mine.map((r) => ({ id: r.sessionId, daemonInstanceId: r.daemonInstanceId }))) },
      sessionManagerId,
    (outcome) => {
    if (!outcome.ok) {
      restoreResults.settle(ownerProcessId, { kind: 'unresolved', reason: 'unverified' });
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
      flushSync();
      return;
    }
    restoreStatus.clearVerifyFailures(sessionManagerId);

    const continuable = parseContinuable(outcome.value.continuable);
    const processes = outcome.value.processes ?? [];
    const alive = new Set(
      processes.filter((p) => p.state !== 'exited' && p.state !== 'stopped').map((p) => p.id)
    );

    // A recorded session that is not alive means one of three things, and the backend's verdict
    // (restore-verdict.ts — SessionReconciler, the one owner of the rule) says which:
    //   - exited           -> the daemon that owned it says it is gone. Forget it, or dead tiles
    //                         accumulate forever.
    //   - daemon-restarted -> a different daemon answered, and it took EVERY session with it.
    //                         Casualties, not exits. Keeping them is the whole point: the previous
    //                         behaviour deleted the linkage row for each one, so a restart silently
    //                         erased the desktop's contents and they eroded to nothing over time.
    //   - unverified       -> nothing proves either. Kept and reported, never ended.
    const lost: string[] = [];
    const unverified: RecordedPtySession[] = [];
    const settled = new Set<string>();

    // Written directly, flushed once at the end (flush-sync rule: `flushSync(fn)` never runs fn
    // under vitest's server build, so the wrapped form hid these writes from every unit test).
    for (const rec of mine) {
      if (!alive.has(rec.sessionId)) {
        const verdict = verdictFor(outcome.value.verdicts, rec.sessionId).verdict;
        const restarted = verdict === 'daemon-restarted';
        // A terminal started in this page that is not proven a restart casualty is left to its
        // own `process:exited`: the block on screen is the live view, and only a proven restart
        // is evidence enough to end it from here.
        if (rec.inPage && !restarted) continue;
        if (verdict === 'unverified' || verdict === 'alive') {
          // Not settled: the record stays, and a reconnect verifies it again.
          unverified.push(rec);
          continue;
        }
        // A verdict at last: whatever "could not verify" was said (or is being retried quietly)
        // about this record is over. Cleared before any restart casualty below re-marks it.
        interruptions.clearSession(rec.sessionId);
        settled.add(rec.sessionId);
        if (restarted) {
          lost.push(rec.sessionId);
          // A terminal this page was showing for it (a reconnect's re-verify, not a cold boot) is
          // ended in place, and IS the tombstone: its own pane marker shows the loss with Restart
          // and Dismiss, above the last screen it had. A second tombstone block beside it said the
          // same loss twice — two "session lost" panes, two Dismiss buttons, for one terminal.
          if (endLiveTerminalBlock(ownerProcessId, rec.sessionId)) continue;
          // Nothing on screen for it (a cold boot): render the loss where the terminal was.
          // Keeping the record without showing anything would leave the pane silently missing,
          // which is the behaviour this whole change exists to remove. The tombstone names the
          // session it stands for, so the block can carry a Dismiss that retires the record (F8).
          exec.createLostSessionExecution(
            ownerProcessId,
            rec.command || '(session)',
            lostText(continuable[rec.sessionId], sessionManagerId, rec.command, pressRunsAgain(continuable[rec.sessionId], rec)),
            rec.sessionId,
            // Where it ran, from its record: the tombstone says so as the live block did.
            { cwd: rec.cwd ?? undefined, sessionManagerId }
          );
          continue;
        }
        deps.forgetInlinePtySession(rec.sessionId);
        continue;
      }
      // Proven alive: an earlier "could not verify" for it is over (quiet recovery's evidence).
      interruptions.clearSession(rec.sessionId);
      // Adopt before rendering: this page never spawned the process, so without
      // an entry the terminal's foreground/input/resize calls no-op and route to
      // the default session manager instead of this desktop's host.
      processStore.adoptProcess(rec.sessionId, sessionManagerId, rec.command || '');
      // Idempotent on attachSessionId: a block already bound to this process is kept, not
      // doubled (see createPtyExecutionForProcess) — the command's own block when the history
      // fill rebuilt it with its terminal inside. A block made here is remembered as restore's
      // own, so a history fill does not mistake it for something the user ran (restoreTranscript);
      // a block that was already there keeps whatever it was.
      const had = new Set(ctx.getProcessState(ownerProcessId)?.executions.map((e) => e.id) ?? []);
      const executionId = exec.createPtyExecutionForProcess(
        ownerProcessId, rec.command || '(reattached)', {
          args: [],
          attachSessionId: rec.sessionId,
          sessionManagerId,
          // Where it started, recorded with it: the block's header shows it (an attach spawns nothing).
          ...(rec.cwd ? { cwd: rec.cwd } : {})
        });
      if (executionId) {
        if (!had.has(executionId)) restoredPtyExecutionIds.add(executionId);
        // A terminal found alive is a live turn again, under the key that survived the reload.
        const turnDesktopId = desktopId ?? ctx.ownerOf(ownerProcessId)?.desktopId;
        if (turnDesktopId) {
          turnIndex.hydrate([{
            workKey: ptyWorkKey(rec.sessionId), executionId, processId: ownerProcessId,
            desktopId: turnDesktopId, command: rec.command || '', startedAt: Date.now(), pty: true
          }]);
        }
      }
    }

    // What this pass learned, for the Inbox's reconcile (restore-results.svelte.ts): a restart
    // casualty or an unverified record proves neither alive nor exited.
    if (lost.length > 0 || unverified.length > 0) {
      restoreResults.settle(ownerProcessId, { kind: 'unresolved', reason: 'unverified' });
    } else {
      restoreResults.settle(ownerProcessId, {
        kind: 'live-verified',
        alive: mine.filter((r) => alive.has(r.sessionId)).map((r) => ptyWorkKey(r.sessionId)),
        exited: mine.filter((r) => settled.has(r.sessionId)).map((r) => ptyWorkKey(r.sessionId))
      });
    }

    // A record this pass settled — reported lost, or forgotten as exited — leaves the set a
    // reconnect re-verifies. Otherwise every reconnect re-ran the same verdict on the same stale
    // record and raised the same interruption again: one more banner per reconnect for a loss
    // the user had already been told about. The layout row is untouched (a casualty's row is
    // still retired only by the user's dismiss); the next reload starts from the backend's
    // records as always.
    if (desktopId && settled.size > 0) {
      const entry = recordedByDesktop.get(desktopId);
      if (entry) {
        recordedByDesktop.set(desktopId, {
          ...entry,
          ptys: entry.ptys.filter((r) => !settled.has(r.sessionId))
        });
      }
    }

    if (lost.length > 0) {
      // The daemon's answer, not ours: what each casualty's own program said it resumes with.
      const resumable = parseResumable(outcome.value.resumable);
      const resumeInline = deps.resumeInlinePty;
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
        // Restart: the record holds the command as typed (`/x pwsh -NoLogo`, or a bare command);
        // a fresh inline PTY under the same owner, on the same host, is spawned from it. The record itself is retired by the marker's dismiss that follows.
        // A record with no directory is proven one from its claude conversation where it names
        // one, else asked of the user ("Restart in…", `choice`); never placed by itself.
        restart: (sessionId, choice, byItself) => {
          const rec = mine.find((r) => r.sessionId === sessionId);
          return deps.restartInlinePty(ownerProcessId, {
            command: rec?.command ?? '', argv: rec?.argv, cwd: whereNow(continuable[sessionId], rec?.cwd), continueOf: sessionId,
            ...(byItself ? { byItself } : {})
          }, sessionManagerId, choice);
        },
        restartNeedsCwd: (sessionId) => {
          const rec = mine.find((r) => r.sessionId === sessionId);
          // The daemon's record of where its work was counts as recorded (its restart starts there in any case).
          return restartNeedsChoice(whereNow(continuable[sessionId], rec?.cwd), recordArgv({ command: rec?.command ?? '', argv: rec?.argv }));
        },
        runsAgain: (sessionId) => {
          const rec = mine.find((r) => r.sessionId === sessionId);
          return pressRunsAgain(continuable[sessionId], { command: rec?.command ?? '', argv: rec?.argv });
        },
        // Resume, when the program recorded how (OSC 7577): offered by the marker in place of
        // Restart, run as given; by itself only when the daemon says its conversation comes back.
        resumeCommand: (sessionId) => resumable[sessionId],
        resume: resumeInline
          ? (sessionId) => {
            const cmd = resumable[sessionId];
            return cmd
              ? resumeInline(ownerProcessId, cmd, sessionManagerId, sessionId)
              : { ok: false, message: 'Not resumed: no resume command was recorded for this terminal.' };
          }
          : undefined,
        // Continue's target (a replace's last phase): a fresh block under the same owner.
        resumeTarget: deps.spawnInlineTerminal
          ? (sessionId): ResumeTarget => ({
            surface: 'terminal',
            spawn: (label, info) => deps.spawnInlineTerminal!(ownerProcessId, label, { ...info, sessionManagerId, continueOf: sessionId })
          })
          : undefined,
        // Whether it comes back by itself, and how, is the daemon's decision.
        autoRestart: (sessionId) => returnsBy(continuable[sessionId]),
        gone: (sessionId) => continuable[sessionId]?.gone
      });
    }

    if (unverified.length > 0) {
      // Could not VERIFY is not dead (AGENTS.md: never make a failed reattach delete state). The
      // records stay; the user is told, and can retry or retire them.
      interruptions.report({
        sessionManagerId,
        sessionIds: unverified.map((r) => r.sessionId),
        reason: 'unverified',
        what: 'terminal',
        ownerProcessId,
        detail: unverifiedReason(outcome.value.verdicts, unverified.map((r) => r.sessionId)),
        retry: () => reattachPtySessions(
          ownerProcessId, sessionManagerId, unverified, isDesktopFallbackOwner, desktopId),
        retire: (sessionId) => deps.forgetInlinePtySession(sessionId),
        // Usually a host still coming up: re-verified quietly first, shown only if it stays so.
        recoverQuietly: true
      });
    }

    // Settled from a WS reply: the terminals, tombstones and banner paint now, not on the next
    // user interaction.
    flushSync();
    });
  }

  /**
   * The process that adopts a desktop's unclaimable inline-terminal records: its foreground
   * process when that verifies inline terminals (a PowerShell process), else its first one that
   * does. A PTY tile in front must not strand them.
   */
  /** True when a desktop-level PTY tile on any desktop is bound to this daemon process. */
  function heldByTile(daemonProcessId: string): boolean {
    return ctx.getDesktops().some((d) =>
      d.processes.some((p) => p.type === 'pty' && p.daemonProcessId === daemonProcessId));
  }

  function ptyAnchorOf(desktop: Desktop): string | null {
    const fg = desktop.processes.find((p) => p.id === desktop.foregroundProcessId);
    if (fg && fg.type === 'powershell') return fg.id;
    return desktop.processes.find((p) => p.type === 'powershell')?.id ?? null;
  }

  /**
   * Closes the still-open terminal block bound to `sessionId`, if this page holds one. True when it
   * did: that block now shows the loss itself (InlinePtyTerminal's pane marker).
   */
  function endLiveTerminalBlock(ownerProcessId: string, sessionId: string): boolean {
    const block = ctx.getProcessState(ownerProcessId)?.executions.find((e) =>
      !e.endTime && !e.lostSessionId
      && (ctx.getLiveInlinePtySession(e.id) === sessionId
        || e.outputs.some((o) => o.type === 'pty' && o.attachSessionId === sessionId)));
    if (!block) return false;
    exec.completePtyExecution(block.id, null, 'lost');
    return true;
  }

  /**
   * An inline terminal started in THIS page joins the set a reconnect re-verifies. The set was
   * filled from the wire at boot only, so `/x htop` followed by a daemon restart left the block
   * looking live — no tombstone, no interruption, no Restart — until the next reload reported it.
   */
  function noteInlinePty(desktopId: string, rec: RecordedPtySession) {
    const entry = recordedByDesktop.get(desktopId) ?? { ptys: [], agents: [] };
    if (entry.ptys.some((r) => r.sessionId === rec.sessionId)) return;
    recordedByDesktop.set(desktopId, { ...entry, ptys: [...entry.ptys, { ...rec, inPage: true }] });
  }

  /** The recorded inline PTY with this session id, from any desktop (its command, cwd, host). */
  function recordedPty(sessionId: string): RecordedPtySession | undefined {
    for (const entry of recordedByDesktop.values()) {
      const rec = entry.ptys.find((r) => r.sessionId === sessionId);
      if (rec) return rec;
    }
    return undefined;
  }

  /** The session exited, was killed, or its record was retired: nothing left to re-verify. */
  function dropInlinePty(sessionId: string) {
    for (const [desktopId, entry] of recordedByDesktop) {
      if (!entry.ptys.some((r) => r.sessionId === sessionId)) continue;
      recordedByDesktop.set(desktopId, { ...entry, ptys: entry.ptys.filter((r) => r.sessionId !== sessionId) });
    }
  }

  /**
   * Ends `p` in the session manager a restore connected for it (desktop-shared `endingOf`): the
   * backend reads what that names from the layout record, and the daemon keeps whatever else lives
   * there (SessionManagerStopRule); this never judges who else uses the manager.
   */
  function releaseFor(sessionManagerId: string, desktopId: string,
    p: Pick<DesktopProcess, 'id' | 'type' | 'sessionKey' | 'daemonProcessId'>) {
    void sessionManagerStore.disconnect(sessionManagerId, endingOf(desktopId, p));
  }

  /** A tile the user closed while its session was being connected: its terminal ends too, or the user is told. */
  function releaseClosedTile(sessionManagerId: string, desktopId: string, p: DesktopProcess): void {
    void sessionManagerStore.disconnect(sessionManagerId, endingOf(desktopId, p)).then((terminal) => settleClosedTerminal(p, terminal));
  }

  /**
   * The desktop that holds a process once a connect started for it on `desktopId` settles. The user can move it meanwhile,
   * and its old desktop alone would read as "closed", which ends a terminal that is on screen elsewhere.
   */
  function holderOf(processId: string, desktopId: string): string {
    return ctx.ownerOf(processId)?.desktopId ?? desktopId;
  }

  /** Processes another client moved to a desktop that is no tab here, since their last connect started. */
  const movedAway = new Set<string>();

  /** `processPresence`, except that one moved to a desktop this window does not show runs on there: nobody closed it. */
  function presenceOf(desktopId: string, processId: string): ReturnType<typeof processPresence> {
    const presence = processPresence(ctx.getDesktops(), desktopId, processId);
    return presence === 'killed' && movedAway.has(processId) ? 'detached' : presence;
  }

  /** Where a process is once a connect started for it on `desktopId` settles; `elsewhere`: on a desktop only other windows show. */
  function standingOf(desktopId: string, processId: string): ConnectStanding {
    const holder = holderOf(processId, desktopId);
    const presence = presenceOf(holder, processId);
    return { desktopId: holder, presence, elsewhere: presence !== 'present' && movedAway.has(processId) };
  }

  /**
   * Processes whose session is being connected (two can overlap: a tab closed and opened again meanwhile). `closed`: the
   * terminal tile as it was when the user closed it before it had one, so a connect here ends its terminal, once (`ended`).
   * Kept here and not read off the desktops: the tab may go too. `bound`: it has the session one of the overlapping connects
   * got, and nobody has asked for another since.
   */
  const connectsOut = new Map<string, ConnectsOut>();

  /** Tiles whose host answered a check since the last one was asked for: another check that fails has nothing to add. */
  const checked = new Set<string>();

  /** A connect of `processId` starts: what an earlier one reported is over. */
  function connectStarted(processId: string) {
    restoreStatus.clearConnectFailure(processId);
    restoreStatus.clearVerifyFailureOf(processId);
    checked.delete(processId);
    movedAway.delete(processId);
    const connecting: ConnectsOut = connectsOut.get(processId) ?? { inFlight: 0, closed: null, ended: false, bound: false };
    connecting.inFlight++;
    connecting.bound = false;
    connectsOut.set(processId, connecting);
    return connecting;
  }

  function closedWhileConnecting(tile: DesktopProcess): boolean {
    const connecting = connectsOut.get(tile.id);
    if (connecting) connecting.closed = tile;
    return !!connecting;
  }

  /**
   * One connect of `processId` settled: it is still `open`, or a tile closed meanwhile and this one `ends` its terminal or
   * not. `overtaken`: this one failed, and the process has a session from another, or that one is still out.
   */
  function connectSettled(processId: string, connected: boolean): 'open' | 'overtaken' | 'ends' | 'closed' {
    const connecting = connectsOut.get(processId);
    if (!connecting) return 'open';
    connecting.inFlight--;
    if (connecting.inFlight === 0) connectsOut.delete(processId);
    // A failed one leaves it to a connect still out.
    if (!connecting.closed) return !connected && (connecting.bound || connecting.inFlight > 0) ? 'overtaken' : 'open';
    if (connecting.ended || (!connected && connecting.inFlight > 0)) return 'closed';
    connecting.ended = true;
    return 'ends';
  }

  /** A connect landed for a tile closed meanwhile (`connectSettled`). False when the tile is still open. */
  function closedAsItLanded(settled: ReturnType<typeof connectSettled>, sessionManagerId: string, desktopId: string, closed: DesktopProcess | null): boolean {
    if (settled === 'open' || !closed) return false;
    if (settled === 'ends') releaseClosedTile(sessionManagerId, desktopId, closed);
    // Its terminal is dealt with, but this connect can have made a session of its own after that.
    else releaseFor(sessionManagerId, desktopId, closed);
    return true;
  }

  /** A connect failed that has nothing to report on its process (`connectSettled`). False when it has. */
  function settledAsItFailed(settled: ReturnType<typeof connectSettled>, closed: DesktopProcess | null, err: Error): boolean {
    if (settled === 'open') return false;
    // Only this connect failed; its host may still be reached another way.
    if (settled === 'ends' && closed) endThroughItsHost(closed, `Its session could not be connected, so it could not be ended: ${err.message}`);
    return true;
  }

  /** The session a desktop-level PTY tile lives on: its recorded host, else local. */
  function tileConnection(p: DesktopProcess): { kind: ConnectionKind; uri: string | null; key: string } {
    const src = p.source;
    const isRemote = !!(src && src.kind !== 'local' && src.uri);
    return {
      kind: isRemote ? connectionKindFromString(src!.kind) : 'local',
      uri: isRemote ? src!.uri! : null,
      // The key the tile was created under (createPtyProcess keys it on the tile's own id).
      key: p.sessionKey ?? p.id
    };
  }

  /**
   * Brings a restored desktop-level PTY tile back, by what its record can prove:
   *   - a daemon process id      -> verified against that daemon (verifyDesktopPty);
   *   - args but no daemon id    -> created and never spawned: spawned now (spawnUnstartedDesktopPty);
   *   - neither (null args)      -> a legacy pre-linkage row: an inert detached tile, as before.
   * `onEnded` hears that the program had ended and the tile is gone: for a tile the user has just asked for.
   */
  function bringBackDesktopPty(desktopId: string, processId: string, onEnded?: () => void): Promise<unknown> | undefined {
    const p = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((x) => x.id === processId);
    if (!p || p.type !== 'pty') return;
    if (p.daemonProcessId) return verifyDesktopPty(desktopId, processId, undefined, onEnded);
    else if (Array.isArray(p.args)) spawnUnstartedDesktopPty(desktopId, processId);
  }

  /** A tile's terminal block that is (or will be) a live PTY — not a tombstone. */
  function hasTileTerminal(processId: string): boolean {
    return !!ctx.getProcessState(processId)?.executions.some((e) =>
      !e.lostSessionId && e.outputs.some((o) => o.type === 'pty'));
  }

  /**
   * A tile that was created but whose terminal never spawned before the page went away — its
   * desktop was hidden through the cold connect, or the reload came first. Its record has args
   * (every tile this build creates persists them, `[]` included) and no daemon process, so there
   * is nothing to verify and nothing was lost: it is given what creation would have given it, a
   * spawn block on its own session. Treating it as a legacy row left a permanently inert tab.
   *
   * Idempotent: a tile that already holds its spawn block (a reconnect before the spawn landed)
   * is left alone, and the spawn's `process:spawned` records the daemon linkage as usual.
   */
  function spawnUnstartedDesktopPty(desktopId: string, processId: string, byUser?: boolean) {
    // A retry names the desktop the tile was on when it failed; it may have been moved since.
    desktopId = holderOf(processId, desktopId);
    const p = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((x) => x.id === processId);
    if (!p || p.type !== 'pty' || p.daemonProcessId || !Array.isArray(p.args)) return;
    if (hasTileTerminal(processId)) return;
    const conn = tileConnection(p);

    const connecting = connectStarted(processId);
    const born = lifetime;
    let connected = false;
    void trackConnect(sessionManagerStore.createSessionManager(conn.kind, conn.uri, undefined, conn.key, ...connectOptions(p.connectionProfileId, byUser)).then((result) => {
      if (born !== lifetime) return;
      const sessionManagerId = result.sessionManagerId;
      connected = true;
      if (closedAsItLanded(connectSettled(processId, true), sessionManagerId, desktopId, connecting.closed)) return;
      desktopId = holderOf(processId, desktopId);
      const current = ctx.getDesktops().find((d) => d.id === desktopId)
        ?.processes.find((x) => x.id === processId);
      if (!current) {
        // Closed (or its tab detached) while the connect was out. Nothing was spawned yet, so
        // nothing runs in this session; a reattach spawns the tile again (rebindWarm). Moved to a desktop that is no
        // tab here: the window that shows it uses the same session.
        if (!movedAway.has(processId)) releaseFor(sessionManagerId, desktopId, p);
        return;
      }
      if (current.daemonProcessId || hasTileTerminal(processId)) return;
      ctx.updateProcess(desktopId, processId, (pr) => ({
        ...pr, sessionManagerId, state: 'running', connectionStatus: undefined,
        // Known now, so the spawn's linkage can be recorded (bindDesktopPtyDaemon needs it).
        sessionKey: pr.sessionKey ?? conn.key
      }));
      connecting.bound = true;
      exec.createDesktopPtyTerminal(processId, { command: current.command, args: current.args }, { sessionManagerId });
      drawSafely(() => widgetPanelStore.bindSession(desktopId, processId, sessionManagerId));
      drawSafely(() => taskStore.bindOwner(desktopId, processId, sessionManagerId));
      queueAgentsForProcess(desktopId, processId, sessionManagerId);
      flushSync();
    }).catch((err: Error) => {
      if (born !== lifetime) return;
      if (!connected && settledAsItFailed(connectSettled(processId, false), connecting.closed, err)) return;
      desktopId = holderOf(processId, desktopId);
      if (presenceOf(desktopId, processId) === 'killed') return;
      // Could not reach the session. Not a verdict: the tile stays, with a retry.
      ctx.updateProcess(desktopId, processId, (pr) => ({
        ...pr,
        connectionStatus: connectFailedStatus(err)
      }));
      restoreStatus.reportConnectFailure({
        processId,
        desktopId,
        message: err.message,
        setup: setupOf(err),
        retry: (pressedAgain) => spawnUnstartedDesktopPty(desktopId, processId, pressedAgain)
      });
      flushSync();
    }));
  }

  /**
   * Verifies a desktop-level PTY tile against the daemon that owns it, and brings it back.
   *
   * The same verdict `reattachPtySessions` gives an inline PTY, over the same answer
   * (`sm:list-processes` + the daemon instance id), for a PTY that is a desktop PROCESS rather
   * than a block inside one:
   *   - alive                      -> adopted and reattached as a live terminal in its own tile
   *                                   (InlinePtyTerminal sends `process:attach` on mount);
   *   - missing, same daemon       -> it exited while the GUI was away: the row is forgotten
   *     (or unknown on either side)    (`desktop:removeProcess`) and its session released;
   *   - missing, different daemon  -> a restart casualty: KEPT, a tombstone is drawn in the tile
   *                                   and the loss is reported with a restart offer.
   * A failed connect or list is "could not verify": nothing is removed, and a retry is offered.
   *
   * The session is reconnected under the key the PTY was spawned under (`sessionKey`, else the
   * tile's own id, which is what createPtyProcess keys it on), because `process.*` ids are per
   * session manager — asking any other session would report the PTY missing.
   */
  /** Resolves once the tile's session is connected (or failed); its verify answers on its own. */
  function verifyDesktopPty(desktopId: string, processId: string, byUser?: boolean, onEnded?: () => void): Promise<unknown> | undefined {
    desktopId = holderOf(processId, desktopId); // as above: a retry after a move
    const p = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((x) => x.id === processId);
    if (!p || p.type !== 'pty' || !p.daemonProcessId) return;
    const daemonProcessId = p.daemonProcessId;
    const command = p.command || '';
    // What the tile runs. Reattach and restart both hand it to the same renderer creation uses
    // (exec.createDesktopPtyTerminal), so the three cannot disagree about the argv.
    const tileCommand = { command: p.command, args: p.args };

    const conn = tileConnection(p);

    const connecting = connectStarted(processId);
    const born = lifetime;
    let connected = false;
    return trackConnect(sessionManagerStore.createSessionManager(conn.kind, conn.uri, undefined, conn.key, ...connectOptions(p.connectionProfileId, byUser)).then((result) => {
      if (born !== lifetime) return;
      const sessionManagerId = result.sessionManagerId;
      connected = true;
      if (closedAsItLanded(connectSettled(processId, true), sessionManagerId, desktopId, connecting.closed)) return;
      desktopId = holderOf(processId, desktopId);
      // The tile may have gone while the connect was out — the same check every other connect
      // path makes. Killed: the session connected for it belongs to nothing, so it is released.
      // Detached: not a verdict (detaching keeps the tile and its PTY); the reattach verifies it
      // again (rebindWarm), so nothing is decided or ended here.
      const presence = presenceOf(desktopId, processId);
      if (presence !== 'present') {
        if (presence === 'killed') releaseFor(sessionManagerId, desktopId, p);
        return;
      }
      ctx.updateProcess(desktopId, processId, (pr) => ({ ...pr, sessionManagerId, connectionStatus: undefined }));
      connecting.bound = true;
      drawSafely(() => flushSync());
      // Widget panels and tasks owned by this tile were restored frozen (no session yet): re-point
      // and thaw them, as a PowerShell tab's reconnect and a warm rebind do. Without it a panel
      // opened beside a tile (`bctl http`) came back frozen and empty after every reload.
      drawSafely(() => widgetPanelStore.bindSession(desktopId, processId, sessionManagerId));
      drawSafely(() => taskStore.bindOwner(desktopId, processId, sessionManagerId));
      drawSafely(() => flushSync());
      // A chat recorded against this tile is verified on this tile's host before the tile's own
      // liveness is known, so a tile that turns out dead on the same daemon cannot strand it.
      queueAgentsForProcess(desktopId, processId, sessionManagerId);

      listRequest<{
        processes: Array<{ id: string; state: string }> | null;
        verdicts?: RestoreVerdicts;
        /** OSC 7577: the tile's resume command, when its program left one on the host (`resumeFor`). */
        resumable?: unknown;
        /** What a stop or replace cut off and the daemon decided comes back by itself (its shutdown ledger). */
        continuable?: unknown;
      }>('sm:list-processes', 'sm:processes', ['sm:error'],
        { sessionManagerId, verify: verifyRecords([{ id: daemonProcessId, daemonInstanceId: p.daemonInstanceId }]) },
        sessionManagerId,
      (outcome) => {
        // The tile may have been closed, or rebound to a restarted PTY, while the list was out. A
        // tile the user killed meanwhile leaves the session this verify connected to nobody.
        desktopId = holderOf(processId, desktopId);
        const current = ctx.getDesktops().find((d) => d.id === desktopId)
          ?.processes.find((x) => x.id === processId);
        if (outcome.ok) restoreStatus.clearVerifyFailures(sessionManagerId);
        if (!current) {
          if (presenceOf(desktopId, processId) === 'killed') {
            // The tile was bound to this session by then, so closing it already ended the terminal and said if it could not.
            releaseFor(sessionManagerId, desktopId, p);
          }
          return;
        }
        if (current.daemonProcessId !== daemonProcessId) return;
        if (!outcome.ok) {
          if (checked.has(processId)) return;
          restoreResults.settle(processId, { kind: 'unresolved', reason: 'unverified' });
          // Could not VERIFY is not dead: the tile stays, and the failure is offered a retry.
          restoreStatus.reportVerifyFailure({
            desktopId,
            processId,
            sessionManagerId,
            what: 'terminal',
            message: outcome.message,
            retry: () => verifyDesktopPty(desktopId, processId, undefined, onEnded)
          });
          flushSync();
          return;
        }
        checked.add(processId);
        // An overlapping check can have failed through another session of the same host.
        restoreStatus.clearVerifyFailureOf(processId);

        const alive = (outcome.value.processes ?? []).some((x) =>
          x.id === daemonProcessId && x.state !== 'exited' && x.state !== 'stopped');

        if (alive) {
          // Proven alive: an earlier "could not verify" for it is over (quiet recovery's evidence).
          interruptions.clearSession(daemonProcessId);
          // Adopt before rendering, as for an inline PTY: this page never spawned the process,
          // so without an entry its input/resize/kill route to the default session manager.
          processStore.adoptProcess(daemonProcessId, sessionManagerId, command);
          // A read-only tile is marked before its first activity arrives (readonly-terminals.svelte.ts).
          if (p.readonly) readonlyTerminals.note(daemonProcessId);
          ctx.updateProcess(desktopId, processId, (pr) => ({ ...pr, state: 'running' }));
          // Idempotent on attachSessionId, so a re-verify after a reconnect rebinds, never doubles.
          const executionId = exec.createDesktopPtyTerminal(processId, tileCommand, {
            attachSessionId: daemonProcessId,
            sessionManagerId,
            ...(current.startCwd ? { cwd: current.startCwd } : {})
          });
          if (executionId) restoredPtyExecutionIds.add(executionId);
          // The tile's turn, live again under the key that survived the reload; the tile is its
          // process and no inline block points at it.
          turnIndex.hydrate([{
            workKey: ptyWorkKey(daemonProcessId), processId, desktopId, command,
            startedAt: Date.now(), pty: true
          }]);
          restoreResults.settle(processId, { kind: 'live-verified', alive: [ptyWorkKey(daemonProcessId)], exited: [] });
          flushSync();
          return;
        }

        // The backend's verdict on the tile's process (restore-verdict.ts). The record verified is
        // the one sent above; a tile rebound meanwhile returned already (daemonProcessId check).
        const verdict = verdictFor(outcome.value.verdicts, daemonProcessId);
        // Proven either way: an unverified report for it is over before the verdict re-marks it.
        if (verdict.verdict === 'exited' || verdict.verdict === 'daemon-restarted') {
          interruptions.clearSession(daemonProcessId);
        }

        if (verdict.verdict === 'exited') {
          restoreResults.settle(processId, { kind: 'live-verified', alive: [], exited: [ptyWorkKey(daemonProcessId)] });
          if (verdict.exitCode) {
            // It failed while nobody was told: the tile says so until it has been seen, as one that fails in front of the
            // user does (ended-leave.ts), and its row then goes with it.
            ctx.updateProcess(desktopId, processId, (pr) => ({ ...pr, state: 'exited', exitCode: verdict.exitCode ?? undefined }));
            flushSync();
            return;
          }
          // Proven exited: forget the row, or a dead tile comes back on every reload. The session this verify just connected
          // holds a runspace for nothing, so it is released with it.
          ctx.removeProcess(desktopId, processId);
          releaseFor(sessionManagerId, desktopId, p);
          onEnded?.();
          flushSync();
          return;
        }

        // Dismissing retires the record — here the desktop process row itself — so the same loss is
        // not reported again on every reload against a daemon id that stays different.
        const retireTile = (sessionId: string) => {
          const now = holderOf(processId, desktopId); // moved since, perhaps
          const still = ctx.getDesktops().find((d) => d.id === now)
            ?.processes.find((x) => x.id === processId);
          if (!still || still.daemonProcessId !== sessionId) return;
          ctx.removeProcess(now, processId);
          releaseFor(sessionManagerId, now, p);
          flushSync();
        };
        restoreResults.settle(processId, { kind: 'unresolved', reason: 'unverified' });
        if (verdict.verdict !== 'daemon-restarted') {
          // Unverified (or a list that disagreed with itself): nothing proves the tile gone, so it
          // stays — never removed on an unproven answer — and the user is told, with a retry and
          // the choice to retire it.
          interruptions.report({
            sessionManagerId,
            sessionIds: [daemonProcessId],
            reason: 'unverified',
            what: 'terminal',
            ownerProcessId: processId,
            detail: verdict.verdict === 'unverified' ? verdict.reason ?? undefined : undefined,
            retry: () => verifyDesktopPty(desktopId, processId, undefined, onEnded),
            // Usually a host still coming up: re-verified quietly first, shown only if it stays so.
            recoverQuietly: true,
            retire: retireTile
          });
          flushSync();
          return;
        }

        if (p.readonly) {
          // A read-only terminal lost to the restart: its feed ended with the daemon. There is no
          // command to re-run and its feeder owns it, so the reporter offers no Restart or Resume —
          // only Dismiss, which retires the tile. Running the recorded command (the title it was
          // given) is exactly what must never happen.
          exec.createLostSessionExecution(processId, command || '(read-only)', readonlyLostText(p.name || command), daemonProcessId);
          interruptions.report({
            sessionManagerId,
            sessionIds: [daemonProcessId],
            reason: 'daemon-restarted',
            what: 'read-only terminal',
            ownerProcessId: processId,
            detail: READONLY_LOST_DETAIL,
            retire: retireTile
          });
          flushSync();
          return;
        }

        const tileContinuable = parseContinuable(outcome.value.continuable)[daemonProcessId];
        const tileRunsAgain = pressRunsAgain(tileContinuable, { command, argv: tileArgvList(p) });
        // A restart casualty. Kept, and the loss is drawn where the terminal was.
        exec.createLostSessionExecution(
          processId,
          command || '(session)',
          lostText(tileContinuable, sessionManagerId, command || tileArgvList(p).join(' '), tileRunsAgain),
          daemonProcessId,
          // The directory the tile was started in, as its row records it (`startCwd`).
          { cwd: p.startCwd, sessionManagerId }
        );
        // A restart spawns a new PTY into this tile and rebinds the record to it; the marker's
        // dismiss that follows a restart must not then retire the tile that now holds it.
        let restarted = false;
        // It can be moved to another desktop before the user presses one of these.
        const holder = () => holderOf(processId, desktopId);
        // OSC 7577: the command the tile's own program said it resumes with, as the daemon kept it.
        const tileResume = parseResumable(outcome.value.resumable)[daemonProcessId];
        // Where a restart runs: the tile's recorded start, else where the daemon recorded its work at the cut. The
        // daemon starts a restart naming `continueOf` in its record's directory regardless (WorkCwd.ForSpawn); this
        // only spares the user a "Restart in…" question the daemon can already answer.
        const restartCwd = whereNow(tileContinuable, p.startCwd);
        interruptions.report({
          sessionManagerId,
          sessionIds: [daemonProcessId],
          reason: 'daemon-restarted',
          what: 'terminal',
          ownerProcessId: processId,
          // Not after a restart: the tile now holds the new process.
          retire: (sessionId) => {
            if (restarted) return;
            retireTile(sessionId);
          },
          // A fresh PTY in the same tile, same session, from the recorded command and args —
          // never a whitespace split of a joined line, which loses a quoted argument. Its spawn
          // rebinds the tile's daemon linkage (recordInlinePtySession → the desktop process
          // record), so the next reload verifies the new process, not the lost one.
          // Once only: a second invocation (a double click, the marker and the dock card both
          // offering it) would append a second spawn block, and two processes would run in the
          // tile with only one of them ever recorded.
          // The tile's own argv, for what it names (a claude conversation the host can place).
          restartNeedsCwd: () => restartNeedsChoice(restartCwd, tileArgvList(p)),
          runsAgain: () => tileRunsAgain,
          restart: (_sessionId: string, choice?: RestartChoice, byItself?: boolean): RestartResult | Promise<RestartResult> => {
            if (restarted) return { ok: true };
            // On the tile's CURRENT session manager: by the time Restart is clicked the tab has
            // usually reconnected under a new one and the backend has retired the one this loss
            // was verified against.
            const currentManager = () => ctx.ownerOf(processId)?.process.sessionManagerId ?? sessionManagerId;
            const startIn = (where: StartCwd): RestartResult => {
              if (restarted) return { ok: true };
              desktopId = holderOf(processId, desktopId);
              // No directory recorded, none provable from its claude conversation, none chosen:
              // refused, and the marker asks ("Restart in…"). Run in the fresh session's home it
              // would be a different project, and a claude tile would silently start an empty
              // conversation — so nothing places it but the record, the host's proof, or the user.
              if (!where.ok) return where.refusal;
              // In that directory, resumed the way its program resumes. One nobody asked for runs as recorded.
              const plan = planTileRestart(p.command, p.args, where.cwd, byItself ? [] : deps.resumeRules?.() ?? mergeRules(undefined));
              // Refused: said on the marker, which stays (a toast-less error on whichever tab is in
              // front was the whole report, and the tombstone was dismissed regardless).
              if (!plan.ok) return { ok: false, message: plan.message };
              restarted = true;
              ctx.updateProcess(holder(), processId, (pr) => ({ ...pr, state: 'running' }));
              const current = currentManager();
              const spawnInTile = (run: RestartInvocation, continueOf?: string) => exec.createDesktopPtyTerminal(
                processId,
                { command: run.command, args: run.args },
                { sessionManagerId: current, ...(run.cwd ? { cwd: run.cwd } : {}), ...(continueOf ? { continueOf } : {}) });
              const executionId = spawnInTile(plan.run, daemonProcessId);
              // A `claude --continue` refused because its conversation runs in the background is
              // followed by `claude attach <id>`, as on an inline restart (inline-pty-restart.ts).
              if (executionId) followBackgroundRefusal(executionId, plan.run, spawnInTile);
              flushSync();
              // Named only for the note a reopened shell carries (noteReopened).
              return { ok: true, ...(executionId && tileContinuable?.gone ? { executionId } : {}) };
            };
            const where = startCwdFor(restartCwd, tileArgvList(p), currentManager(), choice, deps.restartCwd);
            return where instanceof Promise ? where.then(startIn) : startIn(where);
          },
          // Resume: the program's own command, run as given in this tile — no resume rule, no
          // directory question (the daemon judged the report). Once only, like Restart.
          resumeCommand: () => tileResume,
          resume: tileResume
            ? (): RestartResult => {
              if (restarted) return { ok: true };
              restarted = true;
              ctx.updateProcess(holder(), processId, (pr) => ({ ...pr, state: 'running' }));
              const current = ctx.ownerOf(processId)?.process.sessionManagerId ?? sessionManagerId;
              // The one resume path (resume-records.ts), into this tile.
              const outcome = resumeFromRecord({ kind: 'argv', ...tileResume }, {
                surface: 'terminal',
                spawn: (_label, info) => {
                  exec.createDesktopPtyTerminal(
                    processId,
                    { command: info.command, args: info.args },
                    { sessionManagerId: current, ...(info.cwd ? { cwd: info.cwd } : {}), continueOf: daemonProcessId });
                  return processId;
                }
              });
              flushSync();
              return outcome;
            }
            : undefined,
          // Continue's target: this tile, once (as for its own Resume).
          resumeTarget: tileResume
            ? (): ResumeTarget | undefined => {
              if (restarted) return undefined;
              return {
                surface: 'terminal',
                spawn: (_label, info) => {
                  if (restarted) return null;
                  restarted = true;
                  ctx.updateProcess(holder(), processId, (pr) => ({ ...pr, state: 'running' }));
                  const current = ctx.ownerOf(processId)?.process.sessionManagerId ?? sessionManagerId;
                  exec.createDesktopPtyTerminal(
                    processId,
                    { command: info.command, args: info.args },
                    { sessionManagerId: current, ...(info.cwd ? { cwd: info.cwd } : {}), continueOf: daemonProcessId });
                  flushSync();
                  return processId;
                }
              };
            }
            : undefined,
          // Whether it comes back by itself, and how, is the daemon's decision.
          autoRestart: () => returnsBy(tileContinuable),
          gone: () => tileContinuable?.gone
        });
        flushSync();
      });
    }).catch((err: Error) => {
      if (born !== lifetime) return;
      if (!connected && settledAsItFailed(connectSettled(processId, false), connecting.closed, err)) return;
      desktopId = holderOf(processId, desktopId);
      if (presenceOf(desktopId, processId) === 'killed') return;
      // Could not reach the session at all. Not a verdict: the tile stays, with a retry.
      ctx.updateProcess(desktopId, processId, (pr) => ({
        ...pr,
        connectionStatus: connectFailedStatus(err)
      }));
      restoreStatus.reportConnectFailure({
        processId,
        desktopId,
        message: err.message,
        setup: setupOf(err),
        retry: (pressedAgain) => void verifyDesktopPty(desktopId, processId, pressedAgain, onEnded)
      });
      flushSync();
    }));
  }

  return {
    renderRestoredLayout,
    bringBackDesktopPty,
    rememberDetached,
    detachedWithClaudeChat,
    noteChangedElsewhere,
    forgetDetached,
    forgetDesktop,
    dropAgent,
    shutdownBindings,
    rebindProcess,
    verifyDesktopPty,
    connectStarted,
    connectSettled,
    closedWhileConnecting,
    standingOf,
    movedOffTabs: (processId: string) => {
      movedAway.add(processId);
      restoreStatus.clearVerifyFailureOf(processId);
    },
    noteInlinePty,
    recordedPty,
    dropInlinePty,
    /** The boot sequence — see startBootstrap. Returns its subscriptions for cleanup(). */
    startBootstrap,
    /** Test seam / cleanup: drops everything this module remembers across a re-initialize. */
    reset() {
      lifetime++;
      for (const abandon of [...openLists]) abandon();
      for (const done of [...openWork]) done();
      inFlightRebinds.clear();
      detachedBindings.clear();
      recordedByDesktop.clear();
      reconnectTracker.reset();
      restoredPtyExecutionIds.clear();
      joinedExecutionIds.clear();
      if (tidyTimer !== null) clearTimeout(tidyTimer);
      tidyTimer = null;
      shellAgentsQueued.clear();
      connectsOut.clear();
      movedAway.clear();
      checked.clear();
    }
  };
}
