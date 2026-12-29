import type { RunOutcome } from '$lib/utils/run-outcome';
import type { PaneLayout } from '$lib/utils/pane-layout';
// Desktop session model types
// Each tab is a "desktop" that hosts multiple processes with a unified output stream.

import type { RepoIdentity } from './terminal';
import type { ProcessPlace } from '$lib/utils/process-place';

/**
 * `agent` is an agent chat (/claude, /acp, or a legacy read-only Copilot transcript) presented as a desktop process: it is a tab,
 * a pane, a split partner and a dock card exactly like a terminal. What it shows is the chat
 * (DesktopOverlayState's slot whose `processId` is this process); what runs is the agent, in the
 * session server — the process row is the view of it, never its lifetime.
 */
/** Where a process's name came from (`DesktopProcess.nameSource`). */
export type ProcessNameSource = 'user' | 'auto';

export type ProcessType = 'powershell' | 'pty' | 'agent' | 'browser' | 'viewer' | 'panel';

/**
 * `browser` is a browser panel presented as a desktop process, the way `agent` presents a chat: a
 * tab, a pane, a split partner, a dock card. Its row's `command` is the address the page is on
 * (kept current as it navigates) and its `name` the page's title. What it shows is the page, mounted
 * in OverlayStack and moved into the pane that hosts it (BrowserHost), so the iframe is never
 * reloaded by a split or a dock; the page state lives in browser-panels, keyed by the process id,
 * which is also the panel id agents address it by.
 */
export const BROWSER_PROCESS_TYPE = 'browser' satisfies ProcessType;

/**
 * `viewer` is a file or folder viewer presented as a desktop process, the way `browser` presents a
 * page: a tab, a pane beside the terminal, a split partner, a dock card. It is the non-modal form of
 * the viewer overlay — a video keeps playing while the user types to the terminal beside it. Its
 * row's `command` is the path it shows (absolute once the host resolved it) and its `sessionKey` the
 * terminal whose host the file is on (`viewerOwnerProcessId`). What it shows is mounted in
 * OverlayStack and moved into the pane that hosts it (ViewerHost), so a split or a dock does not
 * restart a video.
 */
export const VIEWER_PROCESS_TYPE = 'viewer' satisfies ProcessType;

/**
 * `panel` is a panel peeled out of its pane's tab group (utils/pane-tabs.ts, model `pane-tabs`): a surface
 * a program posted, or a widget panel, given a tile of its own — a pane, a split partner, a dock card, a
 * desktop's process — like a browser panel. Its row's `command` is the tab key of what it shows, and its
 * session key the pane it came from (`panelHostProcessId`), where Put back returns it. What runs is the
 * program that posted it; the process is only the view of its panel.
 */
export const PANEL_PROCESS_TYPE = 'panel' satisfies ProcessType;

/**
 * True for a process that is the VIEW of something else — an agent chat, a web page — rather than a
 * session of its own: nothing to connect, verify, spawn or stop in a session manager, and never
 * restore's anchor for records another process could claim.
 */
export function isViewProcess(p: { type: ProcessType | string } | null | undefined): boolean {
  return p?.type === 'agent' || p?.type === 'browser' || p?.type === 'viewer' || p?.type === 'panel';
}
/** The agent chat providers an `agent` process can present. */
export type AgentProcessKind = 'acp' | 'copilot' | 'claude';
export type ProcessState = 'running' | 'backgrounded' | 'suspended' | 'detached' | 'exited';
export type SourceKind = 'local' | 'ssh' | 'workspace' | 'wsl' | 'docker' | 'psremote' | 'mosh';

export interface ProcessSource {
  kind: SourceKind;
  uri?: string;
  hostname?: string;
  cwd?: string;
}

export interface DesktopProcess {
  id: string;
  /**
   * What this row is to the desktop's one CLI, as its owner's daemon decided (docs/features/cli.md): `cli` (the
   * desktop's console; the window marks the first shell it adds the same way), `extra-shell` (a console from before one-CLI-per-desktop; a pane that keeps its history and
   * work). Absent for anything else and from a daemon that predates the CLI. Machine shells are never rows here.
   */
  cliRole?: 'cli' | 'extra-shell';
  /** The CLI's machines, target and shell, as its row carries them. */
  console?: import('../utils/console-target').ConsoleSettings;
  sessionId?: string;
  sessionManagerId?: string;
  // Correlation id for a PTY process created before its sessionId is known, so the pty:created
  // event binds to the exact pending process rather than "the first pending one" (see the
  // pty:created handler in desktop.svelte.ts and .claude/rules/correlation-ids.md).
  correlationId?: string;
  type: ProcessType;
  name: string;
  /**
   * Where `name` came from, recorded (persisted as the row's `nameSource`): `user` when someone
   * chose it (Rename, a pane title set on purpose, a name given at the spawn), `auto` when it is
   * what the process was launched under — the line typed at a prompt (`cdsp -c`), the program, the
   * host. Absent on a row written before this was recorded (`chosenName` decides those by shape).
   */
  nameSource?: ProcessNameSource;
  command: string;
  state: ProcessState;
  source?: ProcessSource;
  startedAt: string;
  exitCode?: number;
  /** How it ended, as its daemon classified it (run-outcome.ts). */
  exitOutcome?: RunOutcome;
  pid?: number;
  connectionProfileId?: string;
  connectionStatus?: string;
  /**
   * Desktop-level PTY only: the daemon's `process.*` id the terminal runs under — the same
   * id-space an inline PTY attachment is keyed by, NOT the legacy `pty:*` `sessionId`. Persisted
   * (with the two fields below) so a reload can ask the daemon whether the PTY still lives.
   */
  daemonProcessId?: string;
  /**
   * Desktop-level PTY only: the directory the terminal was started in, recorded when its process
   * is bound and persisted as the process row's `cwd`. A restart spawns there; with none recorded
   * the restart is refused (see `planTileRestart`).
   */
  startCwd?: string;
  /**
   * Desktop-level PTY only: the repository `startCwd` is in, as the daemon read it when the
   * terminal was spawned (`process:spawned`'s `repo`). In memory only — it groups the tile in the
   * Projects lens; after a reload the lens resolves `startCwd` against the roots it has learned.
   */
  startRepo?: RepoIdentity;
  /**
   * Where the process was last seen working — its directory and repository as its host's daemon
   * last reported them (`utils/process-place.ts`). Persisted on the row (`place`), so a terminal
   * whose host is down keeps its project in the Projects lens. Read only when nothing live says.
   */
  lastPlace?: ProcessPlace;
  /** The daemon instance that owned `daemonProcessId` when it was recorded (restart vs exit). */
  daemonInstanceId?: string;
  /**
   * The session-manager key this process connects under; absent means the process id. A PTY tile
   * records the key it was spawned under; a PowerShell tab that attached an existing session
   * records the key the daemon published that session under, so it reconnects to the same shell.
   */
  sessionKey?: string;
  /**
   * Desktop-level PTY only: the argv `command` was started with. Persisted as a list (never a
   * joined string) so a restart relaunches exactly what ran; absent on records written before it
   * existed, which restart from `command` alone (see `tileArgv`).
   */
  args?: string[];
  /** Agent process only: the chat provider it presents. Persisted as the row's `command`. */
  agentKind?: AgentProcessKind;
  /**
   * Agent process only: the chat it presents, by the id a restore record names it by (the session
   * id for /acp and a legacy Copilot chat, the daemon process id for /claude). Absent until the chat binds.
   * Persisted as the row's `sessionKey`, so a reload reopens the chat INTO this process — its
   * tab position, foreground, split and dock state come back with it.
   */
  agentChatId?: string;
  /**
   * Viewer process only: the desktop process whose session the file is read through (the terminal
   * that printed or listed it). Persisted as the row's `sessionKey`, so a reload reads the same
   * host's file. Absent: this machine.
   */
  viewerOwnerProcessId?: string;
  /**
   * Panel process only: the pane process its panel was peeled out of, where Put back returns it.
   * Persisted as the row's `sessionKey`.
   */
  panelHostProcessId?: string;
  /**
   * Viewer process only: the host the file is on, taken from the owner when the panel opened and
   * persisted in the row's source columns. Kept apart from `source` on purpose: a viewer is not a
   * session on that host (nothing connects it), it only reads through one. When the owner is gone
   * the viewer reads through any live session on this host, never this machine (viewer-owner.ts).
   */
  viewerHost?: { kind: SourceKind; uri: string };
  /**
   * Desktop-level PTY only: a read-only terminal (docs/features/readonly-terminals.md), fed by a
   * client and never typed into. Known live from the daemon's own facts (`readonly` on the pane it
   * placed), and after a restart from the `beagle:readonly` tag the daemon mirrored onto the row —
   * so a tombstoned one offers no Restart: there is nothing to re-run, and its feeder owns it.
   */
  readonly?: boolean;
}

export type OutputBlockType = 'rich' | 'xterm-snapshot' | 'system';

export interface XtermSnapshot {
  command: string;
  duration: number;
  exitCode: number | null;
  ansiBuffer: string;
}

export interface OutputBlock {
  id: string;
  type: OutputBlockType;
  processId: string;
  timestamp: string;
  executionId?: string;
  snapshot?: XtermSnapshot;
  message?: string;
}

export interface Desktop {
  id: string;
  name: string;
  /**
   * The backend's tab position, as delivered by `desktop:restored` / `desktop:reattached`. Used
   * to put a reattached desktop back where a reload would render it. Absent on a desktop created
   * locally this session; the layout broadcast is not consumed, so it is never updated here.
   */
  sortOrder?: number;
  processes: DesktopProcess[];
  foregroundProcessId: string | null;
  /**
   * The desktop's live panes (pane-layout.ts / desktop-panes.ts): undefined = never set this page
   * (a restore or the legacy two-way split decides), null = no layout.
   */
  paneLayout?: PaneLayout | null;
  outputStream: OutputBlock[];
  createdAt: string;
  /**
   * The desktop's home machine, as the daemon stored it (`utils/desktop-home.ts`): `local` or its first terminal's
   * source URI. Absent from a daemon that predates it, and null for a desktop that has never held a terminal.
   */
  homeHostKey?: string | null;
}
