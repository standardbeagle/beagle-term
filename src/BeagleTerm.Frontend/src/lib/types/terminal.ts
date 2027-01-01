import type { RunOutcome } from '../utils/run-outcome';
import type { OtherMachine } from '../stores/console.svelte';
import type { HostSetup } from '$lib/stores/connection.svelte';
// Core terminal types: output, objects, execution, widgets, history, environment

// Message protocol types
export interface Message<T = unknown> {
  type: string;
  payload: T;
}

// Rich terminal session (PowerShell tab)
export interface TerminalSession {
  id: string;
  name: string;
  createdAt: Date;
  host?: string;
}

export interface TerminalClearPayload {
  /** The SESSION-MANAGER id the `sm:exec` named (historical spelling). */
  sessionId?: string;
  /**
   * The execution id of the `cls` / `clear` block that asked. It names the asking process exactly;
   * a session-manager id does not, because several processes can ride one manager.
   */
  executionId?: string;
}

// Output types
export type OutputStream = 'stdout' | 'stderr' | 'warning' | 'verbose' | 'debug' | 'information';

export interface OutputBlock {
  content: string;
  stream: OutputStream;
  timestamp: string;
}

export type ObjectKind =
  | 'generic'
  | 'fileInfo'
  | 'directoryInfo'
  | 'process'
  | 'service'
  | 'module'
  | 'command'
  | 'variable'
  | 'error'
  | 'gitCommit'
  | 'gitBranch'
  | 'gitRemote'
  | 'gitStatus'
  | 'gitDiff'
  | 'gitStash'
  | 'gitReflog'
  | 'gitBlame'
  | 'gitTag'
  | 'gitDag'
  | 'gitBisect'
  | 'gitConflict'
  | 'gitHistory'
  | 'plugin'
  | 'fileEntry'
  | 'fileSearchResult'
  | 'diskUsageEntry'
  | 'processEntry'
  | 'processTree'
  | 'serviceEntry'
  | 'serviceLog'
  | 'connectionEntry'
  | 'listenerEntry'
  | 'interfaceEntry'
  | 'pingResult'
  | 'traceHop'
  | 'portTestResult'
  | 'codeSymbol'
  | 'codeFunction'
  | 'codeType'
  | 'codeSearchResult'
  | 'codeComplexity'
  | 'bashTextOutput';

export type ColumnAlign = 'left' | 'right' | 'center';

export interface ColumnDef {
  name: string;
  label: string;
  align?: ColumnAlign;
  width?: number;
}

export interface ObjectActionDef {
  icon: string;
  label: string;
  title: string;
  /** "execute" = run PS command, "copy" = clipboard, "edit" / "view" / "database" = open in that overlay, "download" = file transfer */
  actionType: string;
  /**
   * For "execute": the command's fixed text — row data comes through `arguments`, never by
   * substitution. For the other types: a template with {PropertyName} placeholders.
   */
  value: string;
  /** For "execute": properties appended to `value`, each as one quoted literal. */
  arguments?: string[];
}

// Widget types for rich output rendering
export type WidgetKind =
  | 'serverReady'
  | 'testResult'
  | 'compilationError'
  | 'buildResult'
  | 'httpRequest'
  | 'sqlResult'
  | 'noSqlResult'
  | 'graphqlResult'
  | 'apiEndpoint'
  | 'serviceStatus'
  | 'dockerContainer'
  | 'logStream'
  | 'progress'
  | 'markdown'
  | 'gitStatus'
  | 'gitDag'
  | 'gitBlame'
  | 'gitBisect'
  | 'gitConflict'
  | 'gitHistory'
  | 'checks'
  | 'apiResponse'
  | 'httpRequest'
  | 'dbResultGrid'
  | 'fileGrid'
  | 'processGrid'
  | 'serviceGrid'
  | 'networkGrid'
  | 'codeGrid'
  | 'transferProgress'
  | 'metrics'
  | (string & {});

export interface WidgetData {
  kind: WidgetKind;
  data: Record<string, unknown>;
}

export interface ObjectData {
  id: string;
  typeName: string;
  displayName: string;
  kind: ObjectKind;
  properties: Record<string, unknown>;
  children?: ObjectData[];
  widget?: WidgetKind;
  path?: string;
  isExpandable?: boolean;
  columns?: ColumnDef[];
  columnValues?: string[];
  actions?: ObjectActionDef[];
  /** Set when the daemon sent the row reduced (it was over its per-row cap): the row's original JSON size. */
  truncated?: number;
  /** `properties` leaves members out (a file row of a listing): an info panel asks for them all (`sm:grid-details`). */
  partial?: boolean;
}

export interface HistoryEntry {
  index: number;
  command: string;
  timestamp: string;
  duration?: string;
  exitCode?: number;
}

// Environment info
/**
 * What repository a session's directory is in NOW, as the session daemon read it from the
 * host's files (backend B1; `RepoIdentity` in BeagleTerm.Capabilities). Normalised daemon-side:
 * `root` / `mainRoot` are canonical paths on the session's host, `originUrl` is scheme- and
 * credential-free (`github.com/Acme/Repo`). `state: 'none'` is "not in a repository"; `'error'`
 * is "there is a `.git` that could not be read". An identity that has not arrived is
 * `undefined` — "unknown repository", never a guess.
 */
export interface RepoIdentity {
  state: 'repo' | 'none' | 'error';
  /** The working tree's root (the directory holding `.git`). Present only for `repo`. */
  root?: string;
  /** The main checkout's root: `root` itself unless this is a linked worktree. */
  mainRoot?: string;
  /** The checked-out branch; absent when HEAD is detached (or not `repo`). */
  branch?: string;
  isLinkedWorktree?: boolean;
  /** Normalised `remote "origin"` url; absent when there is no origin. */
  originUrl?: string;
  /** HEAD names a commit, not a branch. */
  detached?: boolean;
  /**
   * The daemon's project key for this repository (`origin:<url>` or `repo:<mainRoot>`), the one rule for
   * what a project is (`RepoIdentity.ProjectKey`). Absent from an older daemon.
   */
  projectKey?: string;
}

export interface EnvironmentInfo {
  user: string;
  hostname: string;
  cwd: string;
  home: string;
  gitBranch?: string;
  gitRepo?: string;
  /**
   * The repository identity delivered with the session's cwd (`sm:complete`, `sm:connected`).
   * Read it as `environmentStore.getSessionInfo(id)?.repo`.
   */
  repo?: RepoIdentity;
  /** The session command sequence `repo` was delivered under; an older delivery is dropped. */
  repoSeq?: number;
  pythonVersion?: string;
  platform: string;
  powerShellVersion: string;
}

// Terminal state
/**
 * Render state preserved across component destroy/recreate cycles.
 *
 * When the user switches desktops, Svelte destroys all components for the
 * hidden desktop and recreates them when switching back. Any visual state
 * stored only in component-local variables or DOM attributes (dataset, inline
 * styles) is lost. This object stores render state that must survive those
 * cycles — it lives in the desktop store alongside execution data, not in
 * the DOM.
 */
export interface ExecutionRenderState {
  /** Height in px after an exited PTY terminal shrinks to fit its content.
   *  Applied as inline style on remount so the terminal doesn't flash
   *  back to its default 300px height. */
  shrunkHeight?: string;
  /**
   * The terminal's last screen (scrollback included), serialized by xterm's SerializeAddon, and
   * the column width it was drawn at. Taken when an inline PTY exits and when a mounted one is
   * torn down. A COMPLETED block has no process left to attach to, so a remount (a foreground
   * switch, a dock) has nothing else to draw from: it replays this into a read-only terminal.
   * Without it the block came back as an empty box where its output had been. `marks` are its
   * OSC 133 prompts, which the serialized bytes cannot carry (see PromptMark). `midRun`: taken while the
   * program still ran (a dock, a foreground switch), so what it wrote after that is missing.
   */
  screen?: { data: string; cols: number; midRun?: true; /** Set for a full-screen program's screen: it has no scrollback, so it needs its rows. */ rows?: number; marks?: { line: number; code?: number }[] };
  /**
   * Where the program says it is now (OSC 7 / OSC 9;9), over the directory it was started in
   * (the pty output's `cwd`). Shown in the block header and kept here so a remount, a dock or a
   * desktop switch shows the same directory rather than falling back to the start one.
   */
  cwd?: string;
  /** The program's own window title (OSC 0/2), last reported. */
  title?: string;
}

/** What ran instead of the typed command (docs/features/enhanced-commands.md): a BeagleTerm view, or another command. */
export interface EnhancedRun {
  title: string;
  /** Absent for a block read back from history, which keeps the title only. */
  view?: boolean;
}

export interface Execution {
  id: string;
  command: string;
  /** Set when a rule ran an enhanced command for `command`, which stays as typed. */
  enhanced?: EnhancedRun;
  sessionId: string;
  /**
   * The CLI's machine this ran on, when it ran in one of the CLI's machine shells (docs/features/cli.md); absent
   * for the process's own shell. The list's machine column reads it.
   */
  hostKey?: string;
  /** The CLI order the desktop owner's daemon gave it (desktop:consoleAccept): what the list sorts by. */
  consoleSeq?: number;
  /** Joined the CLI's list from a folded shell: placed by its own time, once, not by the daemon's order. */
  orderApproximate?: boolean;
  /** Session-manager id of the process that produced this execution. Routes follow-up
   *  RPCs (e.g. sm:children for tree expansion) to the SAME host that produced the
   *  output — sessionId diverges from sessionManagerId on remote channels (WSL/SSH/
   *  workspace), and the backend defaults missing ids to the local session. */
  sessionManagerId?: string;
  startTime: Date;
  /** When a command that waited in the queue was submitted: starting restarts `startTime` and renames the block. */
  submittedAt?: Date;
  /**
   * A message from the app, not a command: it collapses nothing above it and does not count towards the Earlier fold.
   * Absent on the answer to a typed line (`/help`, an unknown command), which counts as that command.
   */
  notice?: true;
  /** Opened from a button or menu (Split right, Resume, Start again), not by a typed line: what is typed ahead is not for it. */
  untyped?: true;
  endTime?: Date;
  outputs: TerminalOutput[];
  exitCode?: number;
  /**
   * How it ended, as the session daemon classified it (run-outcome.ts). A command that ran and failed is a
   * finding (`failed-verdict`), not a failed terminal; only `alerts` turns the block, the dock and the tab red.
   * Absent for one still running, one read back from history, or from an older daemon: then nothing alarms.
   */
  outcome?: RunOutcome;
  cancelled?: boolean;
  backgrounded?: boolean;
  /** Render state that survives component unmount/remount on desktop switch.
   *  See ExecutionRenderState for details. */
  renderState?: ExecutionRenderState;
  /**
   * This block is a TOMBSTONE for the session named here — a terminal that did not come back
   * because the daemon that owned it restarted. The id is what lets the block offer a Dismiss
   * that retires the layout record: without it the tombstone is rendered again on every reload,
   * since the record is still not alive and the daemon id is still different.
   */
  lostSessionId?: string;
  /**
   * This execution was read back from a transcript a PREVIOUS session daemon persisted: the
   * runspace that ran it is gone, and only its record came back. Rendered with a marker so a
   * command from before the restart is never mistaken for one this daemon ran.
   */
  recovered?: boolean;
  /**
   * The session server went while this command ran, so it never finished. It was not run again and won't be by itself:
   * the block says so and offers Rerun. Ended, and not a failure.
   */
  cutOff?: boolean;
  /**
   * The user pressed Stop on this block and it has not settled yet. The cancel went to the
   * block's OWN session manager; nothing about it depends on a reply (see execution-actions
   * `stopExecution`).
   */
  stopRequested?: boolean;
  /**
   * A Stop that the server has not confirmed in time — or could not even be sent (no session
   * manager, a disconnected one, a cancel that errored). The block's control turns into Dismiss,
   * which ends it locally.
   */
  stopEscalated?: boolean;
  /**
   * Ended HERE, by the page, without a completion from the server; anything that still arrives
   * for it is ignored. `user`: the user's Dismiss after a Stop the server did not confirm —
   * "Stopped — the server did not confirm". `not-found`: the cancel was answered `not-found` (the
   * daemon does not know the execution, or its manager is gone), so nothing will ever complete it.
   */
  dismissed?: 'user' | 'not-found';
  /**
   * The DAEMON gave up on it (`sm:complete { abandoned: true }`): it ignored the cancel, and the
   * runspace stays busy until it really ends — later commands in the tab queue behind it until it
   * ends or the session is stopped. Distinct from `cancelled`, which stopped.
   */
  abandoned?: boolean;
  /**
   * What each stage of the pipeline emitted (`sm:xray`), when the command was one the daemon could X-ray. In memory
   * only: a reload rebuilds the block from the transcript, which does not carry it.
   */
  xray?: import('./xray').XrayReport;
}

/** Which tile a spawn starts, and the daemon process it had when the spawn was decided (none: it never had one). */
export interface TileStart {
  startOf: string;
  replaces?: string;
  /**
   * The user asked for this program to be kept running (a server started from Serve): the daemon may run it again
   * after a stop or update cut it off. Sent for nothing else; no other command ever runs a second time by itself.
   */
  rerun?: true;
}

/** A console machine whose connect failed, as its entry in the output names it (stores/console-add.ts). */
export interface ConnectFailed {
  cliId: string;
  hostKey: string;
  other: OtherMachine;
  /** The host has no session server and the user is asked first (utils/first-install-text.ts). */
  setup?: HostSetup;
}

/** What a terminal whose program never ran was to run (`process:exited`). */
export interface FailedLaunch { command: string; args?: string[] | null; cwd?: string | null }

export type TerminalOutput =
  | { type: 'text'; block: OutputBlock }
  | { type: 'object'; data: ObjectData }
  | { type: 'error'; message: string; /** A machine that could not be connected: the entry offers Edit, Retry and Back. */ connectFailed?: ConnectFailed }
  | { type: 'info'; message: string;
      /**
       * On the note a block ends with when its agent-slot wait ended without starting: the id the
       * daemon kept the spawn's request under, which "Start again" hands back (`respawnOf`).
       */
      startAgain?: { /** None for a tile, whose block holds its own request. */ respawnId?: string;
        /** The daemon process that was started and whose program never ran; the new start takes its place. */ replaces?: string;
        /** What that process was to run, for a block that was restored and does not hold it. */ launch?: FailedLaunch;
        /** The message is a question: may its helper be compiled on that computer. "Allow and start" is the yes. */ remoteCompile?: true };
      /** The line that ran in this shell before the computer restarted, offered as "Run again" (`gone-work.ts`). */
      runAgain?: string }
  | { type: 'pty'; command?: string; args: string[]; psSessionId?: string; attachSessionId?: string; cwd?: string; sessionManagerId?: string;
      /**
       * A program the user's own running command started (`sm:terminal`: the htop of `clear && htop`),
       * attached rather than spawned. Like a spawn, it may take the keyboard (center-focus claimSpawn);
       * an attach for any other reason (restore, re-attach, a tmux pane) never does. Never persisted.
       */
      fromCommand?: boolean;
      /** Spawn the request the daemon kept under this id (a "Start again"), not command/args/cwd, which only label it. */
      respawnOf?: string;
      /**
       * A restart of a terminal a stop or replace cut off: its id on the daemon that went. The spawn names it so the
       * daemon takes its shutdown-ledger record (and types the continuation into an agent that was working).
       */
      continueOf?: string;
      /** Opened beside another terminal (a pane's Split): that one's daemon id. The daemon starts this one where it is now. */
      cwdOf?: string;
      /** The tile whose command this starts. The daemon starts it once, whichever window asks (`TileStarts`). */
      tileStart?: TileStart;
      /** The repository `cwd` is in, as the daemon read it at the spawn (its reply's `repo`). In memory only. */
      repo?: RepoIdentity }
  | { type: 'ai-response'; content: string; done: boolean }
  /**
   * A question the running command asked (`sm:prompt-opened`: Read-Host, Get-Credential, -Confirm). Names the prompt
   * only: what it asks and how it ended live in `consolePrompts`, and no answer is ever kept here. A reload rebuilds the
   * block from the transcript, which records the closed prompt as text (`token: [hidden input]`).
   */
  | { type: 'prompt'; promptId: string };
