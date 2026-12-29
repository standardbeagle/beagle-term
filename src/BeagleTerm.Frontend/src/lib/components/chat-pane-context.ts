/**
 * What a chat can do about where it sits, now that it is a desktop process (an `agent` process,
 * agent-processes.svelte.ts). Handed to the shared chat shell (AiChat) by the OverlayStack slot that
 * mounts it (ChatPaneSlot) rather than threaded as props through each provider (ClaudeChat,
 * AcpChat, LegacyCopilotChat), which have nothing to add to it. Each control is the one a terminal
 * process has — the split toggle, Dock, and leaving for the process beside it — reached from the
 * chat's own header and keyboard.
 */
import { getContext, setContext } from 'svelte';

export interface ChatPaneControls {
  /** True when the chat is one side of the desktop's split. */
  readonly split: boolean;
  /** Show the chat beside its terminal, or alone again. */
  toggleSplit(): void;
  /** True while the chat's process is docked — shown from its card, still on the dock. */
  readonly docked: boolean;
  /** Dock the chat's process: a card on the dock, still running. */
  dock(): void;
  /** Take the chat's process off the dock and keep it in front. */
  undock(): void;
  /**
   * Escape with nothing to stop: leave the chat for the terminal. Split, the other pane takes the
   * keyboard and the chat stays on screen; alone, the process it was opened from comes to the
   * front and the chat stays a tab. Never ends the agent — that is the ✕'s deliberate act.
   */
  leave(): void;
  /**
   * The agent's directory on its host — its own when the provider reported one, else the session
   * it runs on — or null. Relative paths in its replies are resolved against it.
   */
  readonly cwd: string | null;
  /** The session manager of the agent's host, or null: a link in its output is that host's address. */
  readonly sessionManagerId: string | null;
  /**
   * Open a file (absolute on the agent's host): in the viewer, whose Edit button switches to the editor; in a panel
   * beside the chat; its folder in such a panel; or in the editor, at `line`.
   */
  openPath(path: string, where?: 'viewer' | 'panel' | 'folder' | 'editor', at?: { line?: number; column?: number }): void;
  /**
   * Open a shell on the agent's host, split beside the chat: in `cwd` when given (a directory on that host the daemon
   * named — the chat's place), else in {@link cwd}.
   */
  openTerminalBeside(cwd?: string): void;
  /** Open the git status panel for a working tree on the agent's host (the chat's place's root). */
  openGitPanel(root: string): void;
}

const KEY = Symbol('chat-pane-controls');

export function setChatPaneControls(controls: ChatPaneControls): void {
  setContext(KEY, controls);
}

export function getChatPaneControls(): ChatPaneControls | undefined {
  return getContext<ChatPaneControls | undefined>(KEY);
}
