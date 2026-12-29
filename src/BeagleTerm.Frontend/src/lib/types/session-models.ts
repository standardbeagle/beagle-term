// Session architecture data model types (Slice 0).
// These types exist alongside the old types in desktop.ts and index.ts.
// They will be adopted incrementally by later slices.

import type { HostSetup } from '$lib/stores/connection.svelte';
import type { RepoIdentity } from './terminal';

export type ConnectionKind = 'local' | 'ssh' | 'wsl' | 'docker' | 'psremote' | 'mosh';

/**
 * `retired`: its daemon was replaced (`sm:retired`), so its id reaches nothing and never will again. The model stays
 * readable by id, because a tab names its host from it until the tab has connected again; it is no session on its host.
 */
export type SessionManagerState = 'connected' | 'reconnecting' | 'disconnected' | 'failed' | 'retired';

export type ProcessKind = 'pty' | 'job' | 'console';

export type ProcessModelState = 'running' | 'backgrounded' | 'exited' | 'detached';

export type HistoryEntryKind = 'output' | 'object' | 'error' | 'snapshot' | 'system';

/** Where a shell is, as the daemon says it on `sm:complete` / `sm:connected` (`place`): a listing row's project and folder. */
export interface PlaceDelivery {
  project?: { key?: string | null; name?: string | null; branch?: string | null } | null;
  folder?: string | null;
  /** The directory itself (a terminal's push or listing row; `PlaceObserver` on the daemon). */
  cwd?: string | null;
  /** Which fact said it: agent, foreground, osc7, remote, process, start, unknown, pending. */
  cwdSource?: string | null;
  /** The host a `remote` report named (OSC 7's `file://host/path`). */
  cwdHost?: string | null;
  /** How long before the daemon sent this it observed the directory (its clock; the page subtracts from its own). */
  cwdObservedAgoMs?: number | null;
  /** Where the terminal was started, when the daemon knows. */
  startedIn?: string | null;
}

/** How long a host keeps a PowerShell remoting session after a lost connection, as the daemon worded it from what the host granted. */
export interface RemoteIdleLimit {
  grantedSeconds: number;
  askedSeconds: number;
  /** The host allows less than the connection asks for. */
  capped: boolean;
  sentence: string;
  /** With `capped`: what an administrator of the host would run (`command`), or who decides (`advice`). Only ever shown. */
  raise?: HostSetup | null;
}

export interface SessionManagerModel {
  id: string;
  connectionKind: ConnectionKind;
  connectionUri: string | null;
  /**
   * The key this manager's connection reports its state under (`connection:stateChanged`), as
   * the backend computed it. Never derive it from `connectionUri`: the backend fills in what the
   * URI leaves out (the default distro, port 22, the current user).
   */
  connectionKey?: string;
  /** The host as a person names it (a hostname, a distro), from the backend. */
  hostLabel?: string;
  /**
   * The computer the connection reaches, as the backend named it (`TransportConfig.ComputerNameFor`:
   * the host's own name, `basebox (WSL Ubuntu)` for a distro). Print a host through
   * `hostLabelOf`, never this field: it is remembered there per key, renames and twins included.
   */
  computerName?: string;
  /** A PowerShell remoting (WinRM) session's idle limit; unset for anything else. */
  remoteIdleLimit?: RemoteIdleLimit;
  /** When this page's connect for the manager was answered (`Date.now()`); unset when adopted. */
  connectedAt?: number;
  cwd: string;
  env: Record<string, string>;
  shellPath: string;
  state: SessionManagerState;
  /**
   * Identifies the daemon process serving this session manager. It changes on every daemon
   * restart, which is the only way to tell "that session exited on its own" from "the daemon
   * that owned it is gone" — the two look identical from a list of live sessions.
   */
  daemonInstanceId?: string;
  /**
   * The saved connection profile this manager was connected through, when it was. A process
   * created on the manager records it (`DesktopProcess.connectionProfileId`) so a restore
   * connects through the same profile, not through a reparse of its URI.
   */
  profileId?: string;
  /**
   * The repository the manager's cwd is in, as the daemon last delivered it (`sm:connected`,
   * `sm:complete`; backend B1). Undefined until one arrives — unknown, never guessed. Per
   * process it is read through `environmentStore.getSessionInfo(process.sessionId)?.repo`,
   * which is seeded from here when a process's session binds.
   */
  repo?: RepoIdentity;
  /** The session command sequence {@link repo} was delivered under. */
  repoSeq?: number;
  /** Where `cwd` is as a project · branch, else a folder (the daemon's rule, `place`); absent from an older daemon. */
  place?: PlaceDelivery;
  /**
   * The last command run on this session failed — as the DAEMON decided it (`CommandFailureVerdict`, `sm:complete`'s
   * `commandFailure`): a nonzero exit or a reported error, never a cancel; most specifically a folder change (`cd`,
   * `Set-Location`, `pushd`, `popd`) that left the shell where it was. The command bar draws it. Cleared when the
   * session's next command starts (`sm:exec:started` / `sm:exec:routed`), so it always belongs to the latest command.
   */
  lastFailure?: CommandFailure;
  /**
   * The user cleared {@link lastFailure} from the bar. It hides the message only: the failure stays the session's last
   * verdict, so a program started after a failed `cd` still asks first. Goes with the failure it was cleared from.
   */
  lastFailureCleared?: boolean;
}

/** `sm:complete`'s `commandFailure`, with the execution it belongs to. */
export type CommandFailure =
  | { kind: 'folder-change'; executionId: string; command: string; cwd: string; exitCode: number }
  | { kind: 'failed'; executionId: string; exitCode: number };

/** Reads `sm:complete`'s `commandFailure` off the wire; anything else (absent, null, malformed) is "it did not fail". */
export function parseCommandFailure(raw: unknown, executionId: string): CommandFailure | undefined {
  if (!raw || typeof raw !== 'object' || !executionId) return undefined;
  const r = raw as Record<string, unknown>;
  const exitCode = typeof r.exitCode === 'number' ? r.exitCode : 1;
  if (r.kind === 'folder-change' && typeof r.cwd === 'string' && r.cwd) {
    return { kind: 'folder-change', executionId, command: typeof r.command === 'string' && r.command ? r.command : 'cd', cwd: r.cwd, exitCode };
  }
  if (r.kind === 'failed' || r.kind === 'folder-change') return { kind: 'failed', executionId, exitCode };
  return undefined;
}

export interface ProcessModel {
  id: string;
  sessionManagerId: string;
  pid: number | null;
  kind: ProcessKind;
  command: string;
  name: string;
  state: ProcessModelState;
  exitCode: number | null;
  cols: number;
  rows: number;
  history: HistoryEntryModel[];
  startedAt: string;
  exitedAt: string | null;
}

export interface HistoryEntryModel {
  id: string;
  seq: number;
  timestamp: string;
  kind: HistoryEntryKind;
  data: unknown;
}

export type DesktopLayoutKind = 'single' | 'tiled';

export interface DesktopLayout {
  kind: DesktopLayoutKind;
}

export interface DesktopModel {
  id: string;
  name: string;
  defaultSessionManagerId: string;
  layout: DesktopLayout;
  foregroundProcessId: string | null;
  processIds: string[];
  sortOrder: number;
}

export interface DesktopSnapshot {
  id: string;
  name: string;
  defaultSessionManagerId: string;
  layout: DesktopLayout;
  foregroundProcessId: string | null;
  processIds: string[];
  sortOrder: number;
}

const validTransitions: ReadonlySet<string> = new Set([
  'running->backgrounded',
  'running->exited',
  'running->detached',
  'backgrounded->running',
  'backgrounded->exited',
  'backgrounded->detached',
  'detached->running',
  'detached->exited',
]);

/**
 * Returns true if the transition from one ProcessModelState to another is valid.
 */
export function isValidTransition(from: ProcessModelState, to: ProcessModelState): boolean {
  return validTransitions.has(`${from}->${to}`);
}

/**
 * Attempts to transition a process to the given state.
 * Returns the new state if valid, or null if the transition is rejected.
 * Does not mutate the input process.
 */
export function tryTransition(
  process: Pick<ProcessModel, 'state'>,
  to: ProcessModelState,
): ProcessModelState | null {
  if (!isValidTransition(process.state, to)) return null;
  return to;
}
