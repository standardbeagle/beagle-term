import { claudeRests } from '$lib/stores/claude-rests.svelte';
import { viewerPanels } from '$lib/stores/viewer-panels';
import { parentDirectory } from '$lib/utils/host-path';
import { viewerSourceOf } from '$lib/stores/viewer-host-lookup';
import type { AskingChat } from '$lib/stores/claude-conversations';
import type { ResumeWanted } from '$lib/utils/claude-command';
import { buildClaudeSpawnArgs } from '$lib/utils/claude-pty';
import { goToTerminal } from '$lib/utils/post-owner';
import { openNode } from '$lib/utils/rail-open';
import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
import { centerFocus } from '$lib/stores/center-focus.svelte';
import { successorForegroundProcessId } from '$lib/stores/desktop-shared';
import type { ChatPaneControls } from '../chat-pane-context';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { dockStore } from '$lib/stores/dock.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import type { AiChatInit } from '$lib/stores/ai-chat.svelte';
import { sessionToRestartOn, type getOverlayManager, type PtyRequestEvent } from '$lib/stores/overlay-manager.svelte';
import type { AgentChatSlot, DesktopOverlayState } from '$lib/stores/desktop-overlay.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';

/** What an agent chat can do from its pane: split, dock, step aside, open things on its host, restart, go to another chat. */
export function createChatPanes(stack: {
  readonly desktopId: string | undefined;
  readonly overlay: DesktopOverlayState;
}, overlayManager: ReturnType<typeof getOverlayManager>) {
  /**
   * The process a chat steps aside for: the one it was opened from, else the desktop's fallback. Not a
   * docked one: bringing it to the front would take it off the dock, and the user acted on the chat.
   */
  function returnTarget(slot: AgentChatSlot): string | null {
    const d = desktopStore.desktops.find((d) => d.id === stack.desktopId);
    if (!d || !slot.processId) return null;
    if (slot.ownerProcessId && slot.ownerProcessId !== slot.processId
        && d.processes.some((p) => p.id === slot.ownerProcessId)
        && !dockStore.isDocked(d.id, slot.ownerProcessId)) return slot.ownerProcessId;
    const next = successorForegroundProcessId(d.processes, slot.processId, (id) => dockStore.isDocked(d.id, id));
    return next !== slot.processId ? next : null;
  }

  function splitOther(slot: AgentChatSlot): string | null {
    if (!stack.desktopId || !slot.processId) return null;
    const pair = desktopStore.splitPairFor(stack.desktopId);
    if (!pair) return null;
    if (pair.main === slot.processId) return pair.split;
    if (pair.split === slot.processId) return pair.main;
    return null;
  }

  /** The chat stepped aside (docked): whatever is now in front takes the keyboard. */
  function focusTerminalSoon() {
    if (stack.desktopId) centerFocus.request(stack.desktopId);
  }

  /**
   * A chat's ✕: the view closes and the agent keeps running, docked (panel-close.ts — closing a view onto
   * running work detaches it). A chat with no process of its own has no dock card to go to; it closes.
   */
  function closeChatView(kind: 'claude' | 'acp', slot: AgentChatSlot) {
    if (stack.desktopId && slot.processId) controlsFor(slot).dock();
    else stack.overlay.closeChat(kind, slot.id);
  }

  /** The controls a terminal process has, for a chat: split, dock, step aside. */
  function controlsFor(slot: AgentChatSlot): ChatPaneControls {
    return {
      get split() { return splitOther(slot) !== null; },
      toggleSplit() {
        const pid = slot.processId;
        if (!stack.desktopId || !pid) return;
        if (splitOther(slot)) {
          desktopStore.closeSplit(stack.desktopId);
          desktopStore.foregroundProcess(stack.desktopId, pid);
        } else {
          const partner = returnTarget(slot);
          desktopStore.foregroundProcess(stack.desktopId, pid);
          if (partner) desktopStore.splitWith(stack.desktopId, partner);
        }
        // The button was clicked from the chat, so the chat keeps the keyboard either way.
        slot.session.requestFocus();
      },
      get docked() {
        return !!stack.desktopId && !!slot.processId && dockStore.isDocked(stack.desktopId, slot.processId);
      },
      dock() {
        if (stack.desktopId && slot.processId) desktopStore.dockProcess(stack.desktopId, slot.processId);
        focusTerminalSoon();
      },
      undock() {
        const pid = slot.processId;
        if (!stack.desktopId || !pid) return;
        // A dock card's click: off the dock and in front, since it is
        // being looked at — bringing it to the front is what undocks it.
        desktopStore.foregroundProcess(stack.desktopId, pid);
        centerFocus.request(stack.desktopId);
      },
      leave() {
        if (!stack.desktopId) return;
        const other = splitOther(slot);
        if (other) desktopStore.focusSplitPane(stack.desktopId, other);
        else {
          // Nothing else is on the desktop: stepping aside is then asking for the shell, docked or not.
          const target = returnTarget(slot) ?? slot.ownerProcessId;
          if (target) desktopStore.foregroundProcess(stack.desktopId, target);
        }
        focusTerminalSoon();
      },
      get cwd() { return chatCwd(slot); },
      get sessionManagerId() { return chatSessionManagerId(slot); },
      openPath(path, where = 'viewer', at = {}) {
        // Owned by the process the agent was opened from: its session is the agent's host, so
        // the viewer reads the file there (and its Edit button opens the editor there too). The host
        // is named as well, for when that terminal is gone: never this machine's file of the same path.
        const owner = slot.ownerProcessId ?? null;
        const host = viewerSourceOf({ sessionManagerId: chatSessionManagerId(slot) ?? undefined });
        if (where === 'editor') overlayManager.openEditor(stack.overlay, path, { ownerProcessId: owner, ...at });
        else if (where === 'viewer') {
          overlayManager.openViewer(stack.overlay, path, { ownerProcessId: owner, ...(host?.uri ? { host: { kind: host.kind, uri: host.uri } } : {}) });
        } else if (stack.desktopId) {
          viewerPanels.open(stack.desktopId, where === 'folder' ? parentDirectory(path) || path : path,
            { owner, host, ...(slot.processId ? { beside: slot.processId } : {}) });
        }
      },
      openTerminalBeside(cwd?: string) {
        openTerminalBeside(slot, cwd);
      },
      openGitPanel(root: string) {
        // Bound to the chat's host and owner process, like a panel a `git status` there spawns.
        const smId = chatSessionManagerId(slot);
        if (!stack.desktopId || !smId) return;
        widgetPanelStore.open(stack.desktopId, 'gitStatus', { sessionManagerId: smId, repoPath: root }, null, slot.ownerProcessId ?? null);
      }
    };
  }

  /** The chat's session manager: the one it was started on, else its owner process's. */
  function chatSessionManagerId(slot: AgentChatSlot): string | null {
    const fromInit = slot.session.init?.sessionManagerId as string | undefined;
    if (fromInit) return fromInit;
    const d = desktopStore.desktops.find((x) => x.id === stack.desktopId);
    return d?.processes.find((p) => p.id === slot.ownerProcessId)?.sessionManagerId ?? null;
  }

  /** Chats whose restart waits for their session: a second press meanwhile is the same restart. */
  const restarts = new Set<string>();

  async function restart(kind: 'claude' | 'acp', slot: AgentChatSlot, init: AiChatInit, how?: { quiet?: boolean; sessionManagerId?: string; from?: Element | null }) {
    if (restarts.has(slot.id)) return;
    const from = how?.from ?? document.activeElement;
    restarts.add(slot.id);
    try {
      const sessionManagerId = how?.sessionManagerId
        ?? await sessionToRestartOn({ init: slot.session.init, ownerProcessId: slot.ownerProcessId });
      await stack.overlay.restartChat(kind, slot.id, { ...init, sessionManagerId }, { ...how, from });
    } finally {
      restarts.delete(slot.id);
    }
  }

  /** Who asked for another chat: a chat, or a line at the prompt. */
  interface Asker { sessionManagerId?: string; ownerProcessId?: string | null }
  const askerOf = (slot: AgentChatSlot): Asker =>
    ({ sessionManagerId: slot.session.init?.sessionManagerId as string | undefined, ownerProcessId: slot.ownerProcessId });

  /** The resume list `/claude --resume` or `--continue` opened, and the line's terminal, which gets the keyboard back. */
  let resuming = $state.raw<{ from: AskingChat; what: ResumeWanted; asker: Asker; went?: boolean } | null>(null);

  function openRequested(event: PtyRequestEvent): void {
    if (!event.resume || event.type === 'acp') overlayManager.handlePtyRequest(stack.overlay, event);
    else if (event.sessionManagerId && event.cwd) {
      resuming = {
        from: { sessionManagerId: event.sessionManagerId, cwd: event.cwd, argv: ['claude', ...buildClaudeSpawnArgs(event.args)] },
        what: event.resume, asker: event
      };
    }
  }

  function closeResumeList(): void {
    if (!resuming?.went) focusTerminalSoon();
    resuming = null;
  }

  /** Opens a chat on a /claude process its host runs already, beside the one that asked. */
  function attachClaudeChat(asker: Asker, chatProcessId: string, at: { sessionManagerId?: string; cwd?: string } = {}): void {
    overlayManager.handlePtyRequest(stack.overlay, {
      type: 'claude',
      args: [],
      attachProcessId: chatProcessId,
      // Finished and stopped by its host: there is no process to attach to, only its conversation to read back.
      ...(claudeRests.of(chatProcessId) ? { recovered: true } : {}),
      ...(at.cwd ? { cwd: at.cwd } : {}),
      sessionManagerId: at.sessionManagerId ?? asker.sessionManagerId,
      ownerProcessId: asker.ownerProcessId
    });
  }

  /** Goes to the chat or terminal that has a conversation, on whatever desktop; a chat no desktop shows is opened here. */
  async function showConversation(
    asker: Asker, holder: { processId: string; sessionManagerId?: string; state: string; title: string }
  ): Promise<string | null> {
    const here = stack.overlay.findChat('claude', holder.processId);
    if (here) { stack.overlay.selectChat('claude', here.id); return null; }
    if (holder.state === 'terminal') return goToTerminal({ processId: holder.processId, name: holder.title });
    const there = desktopStore.locateClaudeChat(holder.processId);
    if (!there) { attachClaudeChat(asker, holder.processId, holder); return null; }
    const show = () => openNode({ to: 'process', desktopId: there.desktopId, processId: there.processId }, overlayManager);
    if (there.detached) desktopStore.reattachDesktop(there.desktopId, show); else show();
    return null;
  }

  /** Goes to an /acp chat on whatever desktop; one that no desktop shows is opened here. */
  function showAcpChat(asker: AgentChatSlot, sessionId: string): string | null {
    const here = stack.overlay.findChat('acp', sessionId);
    if (here) { stack.overlay.selectChat('acp', here.id); return null; }
    const there = desktopStore.locateAcpChat(sessionId);
    if (!there) {
      overlayManager.handlePtyRequest(stack.overlay, {
        type: 'acp', args: [], command: asker.session.init?.command as string | undefined, attachSessionId: sessionId, ...askerOf(asker)
      });
      return null;
    }
    const show = () => openNode({ to: 'process', desktopId: there.desktopId, processId: there.processId }, overlayManager);
    if (there.detached) desktopStore.reattachDesktop(there.desktopId, show); else show();
    return null;
  }

  function chatCwd(slot: AgentChatSlot): string | null {
    return slot.session.agentCwd
      ?? (slot.session.init?.cwd as string | undefined)
      ?? sessionManagerStore.getCwd(chatSessionManagerId(slot))
      ?? null;
  }

  /**
   * "Terminal here": a shell tile on the agent's host, in the agent's directory, split beside the
   * chat. Its own session on that host (the tile's own key, so it restores like any `/tile`), never
   * the agent's session — closing the shell must not disturb the agent.
   */
  function openTerminalBeside(slot: AgentChatSlot, at?: string) {
    if (!stack.desktopId) return;
    const smId = chatSessionManagerId(slot);
    const sm = smId ? sessionManagerStore.getSessionManager(smId) : undefined;
    const source = sm && sm.connectionKind !== 'local' && sm.connectionUri
      ? { kind: sm.connectionKind, uri: sm.connectionUri }
      : undefined;
    const cwd = at || chatCwd(slot);
    if (slot.processId) desktopStore.foregroundProcess(stack.desktopId, slot.processId);
    desktopStore.createPtyProcess(stack.desktopId, undefined, undefined, undefined, {
      byUser: true,
      ...(source ? { source } : {}),
      ...(cwd ? { cwd } : {}),
      ...(slot.processId ? { beside: slot.processId } : {})
    });
  }

  /**
   * A code block's Insert: into the command line the chat steps aside for, where the user can see and edit it. Named, not "the one in front":
   * in front is the chat, which has no command line, and the text would be lost.
   */
  function insertCommand(slot: AgentChatSlot, command: string) {
    const target = [splitOther(slot), returnTarget(slot), slot.ownerProcessId]
      .find((id) => !!id && desktopStore.commandBoxOf(id) !== null);
    if (!stack.desktopId || !target) {
      notificationStore.showToast('Nowhere to insert', 'This desktop has no terminal with a command line. Copy the code instead.', 'info');
      return;
    }
    desktopStore.setInputOf(target, command);
    if (splitOther(slot) === target) desktopStore.focusSplitPane(stack.desktopId, target);
    else desktopStore.foregroundProcess(stack.desktopId, target);
    focusTerminalSoon();
  }

  return {
    get resuming() { return resuming; },
    openRequested, closeResumeList, attachClaudeChat, showConversation, showAcpChat,
    controlsFor, closeChatView, restart, askerOf, chatCwd, insertCommand
  };
}
