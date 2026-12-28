/**
 * Agent chats as desktop processes: the two links between a chat slot (desktop-overlay) and the
 * `agent` process that presents it (desktop store).
 *
 * - **Hosts.** A pane that shows an agent process (Terminal.svelte's main or split pane) registers
 *   an element here under the process id. The chat's component stays mounted where it always was
 *   (OverlayStack, so a pane change never remounts it — a remount would re-attach the agent) and
 *   its body is moved into the host while one exists. "Is this chat on screen" is therefore "does
 *   its process have a host", and nothing else keeps a second answer.
 * - **Closer.** Closing an agent process (taskbar ×, middle-click, kill) must end its chat, and
 *   the process store cannot reach overlay state, which lives in a component context. The overlay
 *   manager registers the closer; process-state calls it.
 *
 * Process ids are UUIDs minted per process, so one registry serves every desktop.
 */
import { SvelteMap } from 'svelte/reactivity';

const hosts = new SvelteMap<string, HTMLElement>();

type Closer = (desktopId: string, processId: string) => void;
let closer: Closer | null = null;

/** The chats with nothing behind them any more: whether a process shows one, and taking it off the desktop. */
export interface DeadChats {
  has(desktopId: string, processId: string): boolean;
  dismiss(desktopId: string, processId: string): void;
}
let deadChats: DeadChats | null = null;

/** Per desktop: the agent process a reload found in front, and the anchor restore put there. */
const restoredFronts = new Map<string, { processId: string; anchorId: string | null }>();

export const agentProcesses = {
  /** The element a pane offers an agent process's chat, or undefined when none is on screen. */
  hostOf(processId: string | null | undefined): HTMLElement | undefined {
    return processId ? hosts.get(processId) : undefined;
  },

  /** True while some pane shows this process. */
  isHosted(processId: string | null | undefined): boolean {
    return !!processId && hosts.has(processId);
  },

  /**
   * Offers `el` as the process's pane. Returns the release; a release for an element that has
   * since been replaced (the process moved panes) leaves the newer host alone.
   */
  registerHost(processId: string, el: HTMLElement): () => void {
    hosts.set(processId, el);
    return () => {
      if (hosts.get(processId) === el) hosts.delete(processId);
    };
  },

  registerCloser(fn: Closer): () => void {
    closer = fn;
    return () => { if (closer === fn) closer = null; };
  },

  /**
   * Restore keeps the foreground on a process that connects (it is the anchor for agent records)
   * and notes the agent that was in front, so the chat can take the front back once it is reopened
   * into its row — a chat comes back where the user left it, as a tile does.
   */
  noteRestoredFront(desktopId: string, processId: string, anchorId: string | null): void {
    restoredFronts.set(desktopId, { processId, anchorId });
  },

  /**
   * True once, for the noted agent of this desktop, while the front is still the restore's anchor:
   * a front the user has since moved is theirs, and is not taken back.
   */
  takeRestoredFront(desktopId: string, processId: string, currentFront: string | null): boolean {
    const noted = restoredFronts.get(desktopId);
    if (!noted || noted.processId !== processId) return false;
    restoredFronts.delete(desktopId);
    return currentFront === noted.anchorId;
  },

  /** The user went to a process on this desktop: what its restore noted no longer takes the front, also over the anchor itself. */
  dropRestoredFront(desktopId: string): void {
    restoredFronts.delete(desktopId);
  },

  registerDeadChats(chats: DeadChats): () => void {
    deadChats = chats;
    return () => { if (deadChats === chats) deadChats = null; };
  },

  /**
   * True when the chat this process shows is disconnected for good: its computer answers, and no agent is behind it nor
   * on its way. One whose computer cannot be reached is not: it comes back with it.
   */
  isChatDead(desktopId: string, processId: string): boolean {
    return deadChats?.has(desktopId, processId) ?? false;
  },

  /** Takes a dead chat off its desktop (the overlay then removes the process). Its conversation stays on its host. */
  dismissChat(desktopId: string, processId: string): void {
    if (this.isChatDead(desktopId, processId)) deadChats?.dismiss(desktopId, processId);
  },

  /** Ends the chat an agent process presents (the overlay then removes the process). */
  closeChat(desktopId: string, processId: string): void {
    closer?.(desktopId, processId);
  }
};
