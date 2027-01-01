/**
 * Shared state context for desktop sub-stores.
 *
 * The facade (desktop.svelte.ts) owns the $state signals and provides
 * accessor/mutator functions via this interface so sub-stores can read
 * and write shared state without owning Svelte 5 runes directly.
 */
import type { Desktop, DesktopProcess } from '$lib/types/desktop';
import { isViewProcess } from '$lib/types/desktop';
import type { Execution, HistoryEntry } from '$lib/types';
import type { EditorFileIdentity } from '$lib/utils/editor-file';
import { turnIndex, type EndReason } from './turn-index.svelte';
import type { RunOutcome } from '../utils/run-outcome';
import type { ClearedCommand } from '../utils/console-clear';

export type { EndReason } from './turn-index.svelte';

export interface TabState {
  executions: Execution[];
  /** Commands on a shell's runspace, or accepted into its queue. A program in its own terminal is never one of these. */
  activeExecutionIds: string[];
  /** Commands taken off `activeExecutionIds` while they still run (Background, Dock): see {@link takeOffActive}. */
  heldShells?: HeldShell[];
  pendingCommandQueue: string[];
  history: HistoryEntry[];
  historyIndex: number;
  /** Commands whose output was cleared, for recall (utils/console-clear.ts). */
  clearedCommands?: ClearedCommand[];
  inputBuffer: string;
}

/** A command out of the way that still holds its shell: what is typed there next waits until it ends. */
export interface HeldShell {
  executionId: string;
  command: string;
  sessionManagerId: string;
}

/**
 * Takes a command that keeps running off the active list, as Background and Dock do. The shell runs one command at a
 * time, so it is remembered as holding it until its `sm:complete`; the block may be cleared or gone by then. A program in
 * its own terminal was never on the active list and holds nothing.
 */
export function takeOffActive(state: TabState, execution: Pick<Execution, 'id' | 'command' | 'sessionManagerId'>,
  ownerSessionManagerId: string | undefined): void {
  if (!state.activeExecutionIds.includes(execution.id)) return;
  state.activeExecutionIds = state.activeExecutionIds.filter((id) => id !== execution.id);
  const sessionManagerId = execution.sessionManagerId ?? ownerSessionManagerId;
  if (!sessionManagerId) return;
  state.heldShells = [...(state.heldShells ?? []), { executionId: execution.id, command: execution.command, sessionManagerId }];
}

/** The shell is free of `executionId`: it ended, or it is on the active list again. */
export function releaseShell(state: Pick<TabState, 'heldShells'>, executionId: string): void {
  if (!state.heldShells?.some((h) => h.executionId === executionId)) return;
  state.heldShells = state.heldShells.filter((h) => h.executionId !== executionId);
}

export function createDefaultTabState(): TabState {
  return {
    executions: [],
    activeExecutionIds: [],
    pendingCommandQueue: [],
    history: [],
    historyIndex: -1,
    inputBuffer: ''
  };
}

/**
 * Executions retained per process. Under the tmux model a session lives for days, so without a
 * bound the list grows by one Execution per command forever — each holding up to MAX_OUTPUTS
 * output records. This is the scrollback depth of the rich-output pane; older commands scroll
 * off exactly as terminal scrollback does.
 */
export const MAX_EXECUTIONS = 500;

/**
 * Appends an execution and evicts the oldest ones beyond {@link MAX_EXECUTIONS}.
 *
 * Live executions are never evicted: one still running (`activeExecutionIds`) or still awaiting
 * its server-assigned id (`pendingCommandQueue`) is an active routing target for in-flight
 * output, so dropping it would strand that output. An execution `isPinned` says is live — a
 * block holding a running inline PTY — is kept for the same reason: evicting it would orphan the
 * process, since eviction removes the block without ending what it held.
 */
export function appendExecution(
  state: TabState,
  execution: Execution,
  isPinned?: (executionId: string) => boolean
): void {
  state.executions.push(execution);

  let overflow = state.executions.length - MAX_EXECUTIONS;
  if (overflow <= 0) return;

  state.executions = state.executions.filter((e) => {
    if (overflow <= 0) return true;
    if (state.activeExecutionIds.includes(e.id)) return true;
    if (state.pendingCommandQueue.includes(e.id)) return true;
    if (isPinned?.(e.id)) return true;
    overflow--;
    return false;
  });
}

/**
 * The ONE way a block ends (phase 1c-i, SPEC 2.5). Nothing else assigns `endTime`; the hygiene test
 * `execution-end-writer.test.ts` fails on any other writer.
 *
 * `endTime` is presentation — it stops the block's spinner and timer. The lifecycle fact is the
 * turn leaving the turn index, so this always calls `turnIndex.finished` (idempotent on the turn)
 * and writes `endTime` only if the block has none: a block that backgrounding already stamped
 * still finishes, and keeps the time it left the foreground. A real outcome clears `backgrounded`,
 * which the header tests before the exit code — that is what turns "(backgrounded)" into ✓ / ✗ N.
 *
 * `hydrating` (history replay, a turn that completed while the page reloaded) sets the fields and
 * does not touch the index: a restore never produces an end transition.
 */
export function endExecution(
  e: Execution,
  end: { exit?: number; endTime?: Date; reason: EndReason; hydrating?: boolean; outcome?: RunOutcome }
): void {
  if (!end.hydrating) turnIndex.finished(e.id, { exit: end.exit, reason: end.reason, outcome: end.outcome });
  if (!e.endTime) e.endTime = end.endTime ?? new Date();
  if (end.exit !== undefined) e.exitCode = end.exit;
  // The daemon's verdict on how it ended (run-outcome.ts): what the block, the dock and the tab render.
  if (end.outcome) e.outcome = end.outcome;
  if (e.backgrounded && end.exit !== undefined) e.backgrounded = false;
}

/** A block created already ended — a system message, a lost-session tombstone. Never a turn. */
export function endedExecution(
  fields: Omit<Execution, 'endTime' | 'exitCode'>,
  end: { exit?: number; endTime: Date; reason: EndReason }
): Execution {
  const e: Execution = { ...fields };
  e.endTime = end.endTime;
  if (end.exit !== undefined) e.exitCode = end.exit;
  return e;
}

/**
 * The one `endTime` write that is not an ending: the block leaves the foreground and stops its
 * spinner while the command keeps running. Its turn stays live; `sm:complete` ends it.
 */
export function backgroundExecution(e: Execution): void {
  turnIndex.backgrounded(e.id);
  if (!e.endTime) e.endTime = new Date();
  e.backgrounded = true;
}

/**
 * The process a desktop falls back to when it has no foreground: a PowerShell process first,
 * because it is the one that takes typed commands, then a terminal tile, and an agent chat only
 * (or a browser panel) when it is all the desktop has. A chat is never restore's anchor for agent records while any
 * other process could be (restore-agents `agentsForProcess`): it connects no session of its own.
 *
 * The ONE rule, for restore (a persisted foreground that did not come back) and for removing the
 * foreground process (a tile found exited, a killed process). Leaving a desktop with processes but
 * no foreground drops every typed command silently — `execute` has nowhere to send it.
 *
 * A docked process is out of the way by the user's own act, so it is not brought to the front while
 * anything else is on the desktop. With everything docked the shell is in front (still docked: its
 * card is not emptied by somebody else's exit), because there must be something to type into.
 */
export function fallbackForegroundProcessId(
  processes: readonly Pick<DesktopProcess, 'id' | 'type'>[],
  isDocked: (processId: string) => boolean
): string | null {
  const shown = processes.filter((p) => !isDocked(p.id));
  return (firstForFront(shown) ?? firstForFront(processes))?.id ?? null;
}

function firstForFront<P extends Pick<DesktopProcess, 'id' | 'type'>>(processes: readonly P[]): P | undefined {
  return processes.find((p) => p.type === 'powershell') ?? processes.find((p) => !isViewProcess(p)) ?? processes[0];
}

/**
 * Who takes the front when `leavingId` stops being there but stays on the desktop — docked,
 * backgrounded, or a tile whose program exited: the fallback among the OTHER live processes that are
 * on the desktop, else `leavingId` itself. Never a docked one: docking the front used to put another
 * docked process there, highlighted on the rail and filling the view at once.
 *
 * Never null while the desktop has processes. Docking a tab's only process, or a tile exiting with
 * nothing live beside it, used to set the front to null — and the input read "Connecting..." for
 * good, disabled, with no connect anywhere to end it (placeholder.ts treats "no session in front"
 * as connecting). Keeping the process in front keeps its session typeable.
 */
export function successorForegroundProcessId(
  processes: readonly Pick<DesktopProcess, 'id' | 'type' | 'state'>[],
  leavingId: string,
  isDocked: (processId: string) => boolean
): string {
  return firstForFront(processes.filter((p) => p.id !== leavingId && p.state !== 'exited' && !isDocked(p.id)))?.id
    ?? leavingId;
}

/**
 * Where a process stands once a connect started for it resolves — the question every
 * connect-then-bind path has to ask, because a cold connect is seconds long and the user can act
 * in the meantime:
 *
 *   present   still on a tab: bind the session to it.
 *   killed    its desktop is still a tab and the process is no longer on it — the user closed it.
 *             The session connected for it belongs to nothing; release it (if nothing else uses it).
 *   detached  its desktop is no longer a tab. Detaching keeps a desktop's processes and their
 *             sessions by design, so this is not a verdict: nothing is ended, and the reattach
 *             brings the process back.
 */
export type ProcessPresence = 'present' | 'killed' | 'detached';

/**
 * {@link ProcessPresence} asked of the desktop that holds the process NOW, not the one its connect started on: the
 * user can move a tab that is still connecting. `elsewhere`: another client moved it to a desktop this window does not
 * show, so the session belongs to the window that does.
 */
export interface ConnectStanding {
  desktopId: string;
  presence: ProcessPresence;
  elsewhere: boolean;
}

export function processPresence(
  desktops: readonly Pick<Desktop, 'id' | 'processes'>[],
  desktopId: string,
  processId: string
): ProcessPresence {
  const desktop = desktops.find((d) => d.id === desktopId);
  if (!desktop) return 'detached';
  return desktop.processes.some((p) => p.id === processId) ? 'present' : 'killed';
}

/**
 * The daemon process an unended inline terminal block runs: the page's live binding, else the one
 * the block itself records (`attachSessionId`, stamped by its spawn or set by a restore).
 *
 * The live binding is filled only when the block's terminal mounts and binds, so a restored block
 * that has not been on screen since (another tab, another desktop, a reload) had none — and every
 * end of it (Stop, Dismiss, ×, Close, clear) asked the live binding alone, found nothing and sent
 * nothing: the block read "Stopped" while its agent ran on in the daemon. A block that has ended, or
 * whose process a daemon restart took (`lostSessionId`), runs nothing, so it names nothing here.
 */
export function inlinePtyProcessOf(
  ctx: Pick<DesktopContext, 'getLiveInlinePtySession'>,
  execution: Pick<Execution, 'id' | 'outputs' | 'endTime' | 'lostSessionId'>
): string | undefined {
  const live = ctx.getLiveInlinePtySession(execution.id);
  if (live) return live;
  if (execution.endTime || execution.lostSessionId) return undefined;
  const pty = execution.outputs.find((o) => o.type === 'pty');
  return pty && pty.type === 'pty' ? pty.attachSessionId || undefined : undefined;
}

/**
 * The process an `sm:disconnect` is ending — FACTS about it, never a verdict about the manager.
 *
 * Which ids that names (its daemon terminal, the inline terminals recorded as its own, its shell when
 * it owns it) is decided by the GUI backend from the desktop's layout record, by the one rule the
 * daemon's own shutdown uses (`DesktopStopNames`), and the daemon then decides what that ends for
 * the manager (SessionManagerStopRule) — keeping whatever else lives in it and answering `retained`.
 * The page used to keep its own copy of the naming rule (`namedForEnd`); it cannot see detached
 * desktops or other windows, and its copy drifted from the daemon's.
 *
 * `type` / `sessionKey` / `daemonProcessId` are what this page knows of the process, used only when
 * the backend finds no record of it (a stub whose connect landed after it was removed).
 */
export interface EndingProcess {
  desktopId?: string | null;
  processId: string;
  type?: string;
  sessionKey?: string | null;
  daemonProcessId?: string | null;
  /** The daemon terminals this process's blocks hold live — a fact the record may not have caught up with. */
  shownDaemonProcessIds?: string[];
}

/** The facts an `sm:disconnect` for `proc` on `desktopId` carries. */
export function endingOf(
  desktopId: string | null | undefined,
  proc: Pick<DesktopProcess, 'id' | 'type' | 'sessionKey' | 'daemonProcessId'>,
  shownDaemonProcessIds: readonly (string | null | undefined)[] = []
): EndingProcess {
  const shown = shownDaemonProcessIds.filter((id): id is string => !!id);
  return {
    desktopId: desktopId ?? null,
    processId: proc.id,
    type: proc.type,
    sessionKey: proc.sessionKey ?? null,
    daemonProcessId: proc.daemonProcessId ?? null,
    ...(shown.length > 0 ? { shownDaemonProcessIds: shown } : {})
  };
}

/**
 * One desktop attachment as it arrives in `desktop:restored` / `desktop:layout`.
 *
 * The backend sends a single list per desktop and restore partitions it by `kind` — see the
 * partition in `restoreDesktops`. `payload` is kind-specific and opaque to everything except the
 * code that owns that kind; `command` and `daemonInstanceId` are null for kinds that are not
 * sessions.
 */
export interface DesktopAttachmentWire {
  id: string;
  kind: string;
  ownerProcessId?: string | null;
  command?: string | null;
  sourceKind?: string | null;
  sourceUri?: string | null;
  daemonInstanceId?: string | null;
  payload?: Record<string, unknown> | null;
}

/** An inline PTY the backend recorded against a desktop, after the partition. */
export interface RecordedPtySession {
  sessionId: string;
  command: string;
  ownerProcessId?: string | null;
  daemonInstanceId?: string | null;
  /** The directory the process was started in, recorded with it; what a restart spawns in. */
  cwd?: string | null;
  /** What was actually spawned (an alias's expansion, not the typed text); what a restart runs. */
  argv?: string[] | null;
  /** Started in this page, not read from the layout at boot (see restore-transcripts `noteInlinePty`). */
  inPage?: boolean;
}

/**
 * An agent chat the backend recorded against a desktop, after the partition.
 * `kind` names the RPC surface that owns the session (`acp` today) — restore must ask the right
 * one, since neither surface knows the other's ids.
 */
export interface RecordedAgentSession {
  sessionId: string;
  kind?: string;
  command?: string;
  ownerProcessId?: string | null;
  sourceKind?: string | null;
  sourceUri?: string | null;
  /**
   * The daemon that owned the chat when it was recorded. Restore compares it against the daemon
   * it then reaches: a missing session on the SAME daemon exited, one on a DIFFERENT daemon is a
   * restart casualty. Same contract as {@link RecordedPtySession}.
   */
  daemonInstanceId?: string | null;
  /**
   * The directory the chat was launched in (`attachments[].payload.launchCwd`), on its own host.
   * Undefined for a record written before it was kept, or when nothing knew it.
   */
  launchCwd?: string;
  /** The connection key of the host the chat was launched on (`payload.hostKey`). */
  launchHostKey?: string;
}

/**
 * A surviving agent chat waiting for its overlay to be reopened, with the host to reattach on.
 * Published by restore and consumed by the OverlayManager — see `setPendingAgentRestore`.
 */
export interface PendingAgentRestore {
  sessionId: string;
  kind: string;
  command?: string;
  sessionManagerId: string;
  /**
   * The agent died with a previous session daemon; only its transcript survives, in the host's
   * transcript store. The chat opens read-only over that transcript instead of a live agent.
   */
  recovered?: boolean;
  /**
   * The desktop process whose pane the chat belongs to. A desktop can hold several chats of one
   * kind, each bound to its own session; the overlay keeps this on the chat's slot so the chat
   * stays attributed to the process it was opened from.
   */
  ownerProcessId?: string;
  /** Where the chat was launched, from its record ({@link RecordedAgentSession.launchCwd}). */
  launchCwd?: string;
  /** The launch host's connection key ({@link RecordedAgentSession.launchHostKey}). */
  launchHostKey?: string;
}

/**
 * A recorded editor or viewer overlay waiting to be reopened after a reload. A binding, not a
 * session: there is nothing to verify against a daemon — the file is re-read on open, and an
 * editor's unsaved draft rides along so a reload stops being silent data loss.
 */
export interface PendingOverlayRestore {
  kind: 'editor' | 'viewer';
  path: string;
  ownerProcessId?: string | null;
  /** Unsaved editor buffer persisted while dirty. Restored as the buffer, not the file. */
  draft?: string;
  /**
   * The file the editor was pinned to (absolute path, host, baseline version, encoding). Absent
   * for a record written before identities were kept: such a draft restores unverified.
   */
  identity?: EditorFileIdentity;
  /**
   * The Program Edit round the editor was answering (`payload.round`, edit-rounds' link), passed through unread:
   * the editor answers it again after the reload.
   */
  round?: unknown;
  /** A draft a closed editor kept (`payload.kept`): restored as kept for its file's next open, never opened. */
  kept?: boolean;
  /** The record a kept draft came from. */
  attachmentId?: string;
}

/**
 * What was going on in a desktop as it was closed: how many of its children were live, and how
 * many were blocked on the user, each counted by node kind (`agent`, `terminal`, `process`,
 * `task`, ...). Sent with `desktop:close`, kept by the layout on the desktop row, and returned as
 * `closeSummary` on each detached desktop of `desktop:restored`. Past tense by construction: a
 * detached desktop's children are not in memory, so nothing updates it while the desktop is away.
 *
 * The backend checks the shape only — kinds match `^[a-z][a-zA-Z0-9-]{0,31}$`, at most 16 per
 * bucket, counts are integers 0..100000 — and drops zero counts, so an absent kind means zero.
 */
export interface DesktopCloseSummary {
  live: Record<string, number>;
  blocked: Record<string, number>;
}

/**
 * A desktop that is no longer a tab but still exists, with everything it owns and its sessions
 * still running in the daemon. The reconnect list.
 */
export interface DetachedDesktop {
  id: string;
  name: string;
  /** ISO-8601. The list says how long ago, which is why this is a time and not a flag. */
  detachedAt: string;
  /** How much is still running on it — what makes shutting it down a considered decision. */
  processCount: number;
  /** What was live and blocked in it when it was closed; null when none was recorded. */
  closeSummary?: DesktopCloseSummary | null;
  /** The host whose daemon owns it, as a restore said (null: this computer's); absent when none has said. */
  host?: string | null;
  /**
   * A `desktop:reattach` is in flight. The entry stays in the list until the reply renders the
   * desktop as a tab: removing it early left the id in neither list, which the OverlayManager
   * reads as "forgotten" and answers by closing the desktop's editor, viewer and chats.
   */
  reattaching?: boolean;
}

export interface DesktopContext {
  // Desktop state accessors
  getDesktops(): Desktop[];
  setDesktops(desktops: Desktop[]): void;
  getActiveDesktopId(): string | null;
  setActiveDesktopId(id: string | null): void;
  getActiveDesktop(): Desktop | undefined;

  /**
   * The other machine a line typed in `proc` runs on now, and a machine shell as the process it is (console.svelte.ts).
   * Handed in, not imported: the console store reads the connections, which read the desktops these stores make up.
   */
  shellAt(proc: DesktopProcess | undefined): { processId: string; hostKey: string; sessionManagerId?: string } | undefined;
  shellRow(processId: string | null | undefined): Pick<DesktopProcess, 'id' | 'name' | 'sessionManagerId' | 'source'> | undefined;

  // Desktops that are detached rather than closed — see DetachedDesktop.
  getDetachedDesktops(): DetachedDesktop[];
  setDetachedDesktops(desktops: DetachedDesktop[]): void;

  // Desktop mutation helpers
  updateDesktop(id: string, updater: (d: Desktop) => Desktop): void;
  updateProcess(desktopId: string, processId: string, updater: (p: DesktopProcess) => DesktopProcess): void;
  removeProcess(desktopId: string, processId: string): void;

  // Backend-authoritative process membership/foreground. The backend LayoutService
  // owns process membership + foreground; these apply the change optimistically for
  // snappy UX (preserving creation-time runtime fields) and mirror the matching
  // command. The desktop:layout broadcast reconciles structure back, merging runtime.
  addProcess(desktopId: string, process: DesktopProcess): void;
  setForeground(desktopId: string, processId: string | null): void;

  // Process state accessors
  getProcessState(processId: string): TabState | undefined;
  updateProcessState(processId: string, updater: (state: TabState) => void): void;
  initProcessState(processId: string): void;
  hasProcessStates(): boolean;
  processStateEntries(): IterableIterator<[string, TabState]>;

  // Unread counts
  getDesktopUnreadCount(desktopId: string): number;
  clearDesktopUnread(desktopId: string): void;
  incrementDesktopUnread(desktopId: string, count: number): void;

  // Foreground derived state
  getForegroundProcessId(): string | null;
  getActiveSessionId(): string | null;

  // Execution-to-process tracking
  getExecutionProcess(executionId: string): string | undefined;
  setExecutionProcess(executionId: string, processId: string): void;
  deleteExecutionProcess(executionId: string): void;

  // Retiring per-execution runtime state (process-runtime.ts). A block that leaves a transcript
  // retires EVERYTHING the page holds for it — its route, its live terminal binding, and what each
  // module registered — through one call, never a remover's own subset. Retiring never kills.
  retireExecution(executionId: string): void;
  /** Registers what a module forgets when an execution is retired. */
  onRetireExecution(hook: (executionId: string) => void): () => void;
  /** Registers what a module forgets when a whole process is retired (removed, shut down). */
  onRetireProcess(hook: (processId: string) => void): () => void;

  /**
   * Reconnects one process under its own session key after its daemon forgot its session
   * manager (a restart this page outlived). Resolves to the new manager id, or null on failure.
   * Optional so test contexts that never exercise it need not stub it.
   */
  rebindProcess?(processId: string, byUser?: boolean): Promise<string | null>;

  // Inline PTYs still running inside an execution block, by execution id.
  //
  // The store keeps this rather than the Terminal component because the paths that REMOVE
  // executions live in the store (`clear`, `terminal:clear`, retention eviction) and each of them
  // must end the PTY an execution held — once the block is gone there is nothing to re-attach the
  // process to, so it would run on unseen. `take` removes the entry as it reads it, so a kill is
  // issued once. An unmount never touches this: it is a detach, and the next mount re-attaches.
  getLiveInlinePtySession(executionId: string): string | undefined;
  takeLiveInlinePtySession(executionId: string): string | undefined;
  /**
   * The block's PTY spawn has been sent and not yet answered. A Stop in that window is not
   * "unreachable": the process is ended as soon as it is bound (recordInlinePtySession).
   */
  hasPendingInlineSpawn?(executionId: string): boolean;
  /**
   * Sends a block's spawn NOW, from the store, instead of when its terminal first has a box to measure. For a
   * restart of a terminal a stop or replace cut off (`continueOf`): its block may sit on a desktop nobody is
   * looking at, behind a docked owner, or not be mounted at all, and the terminal must come back regardless —
   * waiting for the layout is what held each restart until its desktop was opened. The terminal adopts the
   * pending spawn (or attaches to what it bound) when it does mount, and fits its real size then.
   */
  spawnInlineNow?(executionId: string, request: { sessionManagerId: string; command: string; args: string[]; cwd?: string; continueOf: string }): void;

  // Agent chats that survived a reload, waiting to be reopened.
  //
  // A handoff rather than a direct call, because overlay state lives in the OverlayManager
  // (Svelte context) and this store has no access to it. Restore publishes; the manager takes.
  // `take` clears the entries, so a chat is reopened once even though the manager's effect
  // reruns whenever the desktop list changes. A LIST, because the surfaces are independent: a
  // desktop holding both an ACP chat and a Claude chat gets both back, one restore per kind.
  setPendingAgentRestore(desktopId: string, restore: PendingAgentRestore): void;
  takePendingAgentRestores(desktopId: string): PendingAgentRestore[];
  /** Restore found the agent of this /acp chat ended, with nothing kept to reopen: a chat of it that is open has to hear so. */
  noteAgentEnded(sessionId: string): void;
  /** This process has a session again, the one named: the open chats it owns heard nothing since the old one was lost. */
  noteOwnerBack(processId: string, sessionManagerId: string): void;

  // Renders a `desktop:reattached` reply — this window's, matched by correlation id in
  // core.reattachDesktop — through the restore pipeline, scoped to that one desktop.
  renderReattachedDesktop(id: string, desktops: unknown[], opts?: { activate?: boolean }): void;

  // Output append (fast path)
  /**
   * The desktop a process belongs to, tab or detached (desktop-membership.ts). Detaching keeps a
   * desktop's work running, so what lands for its processes meanwhile still has an owner.
   */
  ownerOf(processId: string): import('./desktop-membership').ProcessOwner | undefined;
  appendOutputToExecution(processId: string, executionId: string, items: import('$lib/types').TerminalOutput[]): void;
  findProcessBySessionId(sessionId: string): { desktopId: string; processId: string } | undefined;
  findProcessBySessionManagerId(sessionManagerId: string): { desktopId: string; processId: string } | undefined;
}
