/** What every part of an inline terminal works on: its elements, its emulator, its process and the size it has. */
import type { SpawnedLaunch } from '$lib/stores/launch';
import { processStore } from '$lib/stores/process.svelte';
import type { PtyInstance } from '$lib/utils/pty-setup';

export interface PtyProps {
  command?: string;
  args?: string[];
  psSessionId?: string;
  attachSessionId?: string;
  sessionManagerId?: string;
  /** Where the process starts (an isolated task's worktree). Applies to a fresh spawn only; a reattach keeps its own. */
  cwd?: string;
  /**
   * A terminal opened beside another (a pane's Split): that terminal's daemon id. The daemon starts this one where
   * that one is NOW (`process:spawn {cwdOf}`), which `cwd` — where it was first started — is not. Fresh spawn only.
   */
  cwdOf?: string;
  /** "Start again": the daemon spawns the request it kept under this id; command/args/cwd only label it. */
  respawnOf?: string;
  /** A restart of a terminal a stop or replace cut off: its id on the daemon that went (`process:spawn {continueOf}`). */
  continueOf?: string;
  /** Attached, but a program the user's own command started (`sm:terminal`): may take the keyboard. */
  fromCommand?: boolean;
  /** When the command that started it was submitted (ms). */
  submittedAt?: number;
  /** No typed line opened it (Execution.untyped). */
  untyped?: boolean;
  executionId: string;
  /** The desktop process whose pane holds this block: its command box gets what the program never read. */
  ownerProcessId?: string | null;
  isFullscreen?: boolean;
  completed?: boolean;
  refreshToken?: number;
  /** `launch`: what the daemon says it started, on a spawn (never on an attach). */
  onSessionCreated?: (sessionId: string, launch?: SpawnedLaunch) => void;
  onSessionExited?: (sessionId: string, exitCode: number | null) => void;
  onFocus?: () => void;
  onBlur?: () => void;
  /**
   * The console's card size for this running terminal (docs/features/cli.md, Decision 2): `focus` is a window of
   * at most `focusPx` (at least 12 rows), `glance` its last 3 rows. Null: as tall as it is (the only live item,
   * or a card the user sized). A window onto the terminal, never a resize: the PTY keeps its rows.
   */
  cardSize?: { size: 'focus' | 'glance'; focusPx: number } | null;
  /** The user dragged this card's bottom edge: they chose its size, so the console stops sizing it. */
  onUserSized?: () => void;
}

/** The component's props, its defaults filled in. Read through it, so that a part sees the value of now. */
export type BlockProps = Readonly<PtyProps & Required<Pick<PtyProps, 'args' | 'fromCommand' | 'ownerProcessId' | 'isFullscreen' | 'completed' | 'refreshToken' | 'untyped'>>>;

export function createPtyBlock(props: BlockProps) {
  let containerRef: HTMLDivElement;
  let wrapperRef: HTMLDivElement;
  let pty: PtyInstance | null = null;
  let processId: string | null = $state(null);
  /**
   * The session manager that answered this block's spawn, when it is not the one the block was
   * mounted with: a spawn refused by a retired manager is resent on the process's new one
   * (desktopStore.respawnAfterSessionManagerGone), and input sent through the prop's old id was
   * refused as "unknown session manager" — keystrokes went nowhere.
   */
  let answeringManager: string | undefined;

  /**
   * The session manager every request about `id` goes to: the process's binding in the store (the
   * manager whose answer last proved it alive — a re-verify rebinds it), else the one that answered
   * this block's spawn, else the prop. ONE route for attach, input, sizes, acks and paths. Input used to send
   * through the prop while attach used the binding, so after a rebind the block re-attached on the
   * new manager and then typed into the old one, which the backend no longer knew. A size sent with no
   * manager, for a program this page did not start, went to this computer's daemon: refused there, unseen.
   */
  function routeManager(id: string | null | undefined): string | undefined {
    return (id ? processStore.getProcess(id)?.sessionManagerId : undefined) ?? answeringManager ?? props.sessionManagerId;
  }
  let exited = $state(false);
  let focused = $state(false);
  const programName = $derived((props.command ?? '').trim().split(/\s+/)[0]?.split(/[\\/]/).pop() || 'the program');
  let cellWidth = 0;
  let cellHeight = 0;
  let lastCols = 0;
  let lastRows = 0;
  let destroyed = false;
  let pendingWrites = 0;
  let maxCursorY = 0;

  return {
    get containerRef() { return containerRef; },
    set containerRef(value: HTMLDivElement) { containerRef = value; },
    get wrapperRef() { return wrapperRef; },
    set wrapperRef(value: HTMLDivElement) { wrapperRef = value; },
    get pty() { return pty; },
    set pty(value: PtyInstance | null) { pty = value; },
    get processId() { return processId; },
    set processId(value: string | null) { processId = value; },
    get answeringManager() { return answeringManager; },
    set answeringManager(value: string | undefined) { answeringManager = value; },
    get exited() { return exited; },
    set exited(value: boolean) { exited = value; },
    get focused() { return focused; },
    set focused(value: boolean) { focused = value; },
    get cellWidth() { return cellWidth; },
    set cellWidth(value: number) { cellWidth = value; },
    get cellHeight() { return cellHeight; },
    set cellHeight(value: number) { cellHeight = value; },
    get lastCols() { return lastCols; },
    set lastCols(value: number) { lastCols = value; },
    get lastRows() { return lastRows; },
    set lastRows(value: number) { lastRows = value; },
    get destroyed() { return destroyed; },
    set destroyed(value: boolean) { destroyed = value; },
    get pendingWrites() { return pendingWrites; },
    set pendingWrites(value: number) { pendingWrites = value; },
    get maxCursorY() { return maxCursorY; },
    set maxCursorY(value: number) { maxCursorY = value; },
    get programName() { return programName; },
    routeManager
  };
}

export type PtyBlock = ReturnType<typeof createPtyBlock>;
