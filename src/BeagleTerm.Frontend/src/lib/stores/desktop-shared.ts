/**
 * Shared state context for desktop sub-stores.
 *
 * The facade (desktop.svelte.ts) owns the $state signals and provides
 * accessor/mutator functions via this interface so sub-stores can read
 * and write shared state without owning Svelte 5 runes directly.
 */
import type { Desktop, DesktopProcess } from '$lib/types/desktop';
import type { Execution, HistoryEntry } from '$lib/types';

export interface TabState {
  executions: Execution[];
  activeExecutionIds: string[];
  pendingCommandQueue: string[];
  history: HistoryEntry[];
  historyIndex: number;
  inputBuffer: string;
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
 * output, so dropping it would strand that output.
 */
export function appendExecution(state: TabState, execution: Execution): void {
  state.executions.push(execution);

  let overflow = state.executions.length - MAX_EXECUTIONS;
  if (overflow <= 0) return;

  state.executions = state.executions.filter((e) => {
    if (overflow <= 0) return true;
    if (state.activeExecutionIds.includes(e.id)) return true;
    if (state.pendingCommandQueue.includes(e.id)) return true;
    overflow--;
    return false;
  });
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
}

/**
 * A recorded editor or viewer overlay waiting to be reopened after a reload. A binding, not a
 * session: there is nothing to verify against a daemon — the file is re-read on open, and an
 * editor's unsaved draft rides along so a reload stops being silent data loss.
 */
export interface PendingOverlayRestore {
  kind: 'editor' | 'viewer';
  path: string;
  /** Unsaved editor buffer persisted while dirty. Restored as the buffer, not the file. */
  draft?: string;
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
}

export interface DesktopContext {
  // Desktop state accessors
  getDesktops(): Desktop[];
  setDesktops(desktops: Desktop[]): void;
  getActiveDesktopId(): string | null;
  setActiveDesktopId(id: string | null): void;
  getActiveDesktop(): Desktop | undefined;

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

  // Inline PTY correlations
  registerInlinePtyCorrelation(correlationId: string): void;
  consumeInlinePtyCorrelation(correlationId: string): boolean;

  // Agent chats that survived a reload, waiting to be reopened.
  //
  // A handoff rather than a direct call, because overlay state lives in the OverlayManager
  // (Svelte context) and this store has no access to it. Restore publishes; the manager takes.
  // `take` clears the entries, so a chat is reopened once even though the manager's effect
  // reruns whenever the desktop list changes. A LIST, because the surfaces are independent: a
  // desktop holding both an ACP chat and a Copilot chat gets both back, one restore per kind.
  setPendingAgentRestore(desktopId: string, restore: PendingAgentRestore): void;
  takePendingAgentRestores(desktopId: string): PendingAgentRestore[];

  // Persistence
  persistDesktops(): void;

  // Output append (fast path)
  findDesktopIdByProcessId(processId: string): string | undefined;
  appendOutputToExecution(processId: string, executionId: string, items: import('$lib/types').TerminalOutput[]): void;
  findProcessBySessionId(sessionId: string): { desktopId: string; processId: string } | undefined;
  findProcessBySessionManagerId(sessionManagerId: string): { desktopId: string; processId: string } | undefined;
}
