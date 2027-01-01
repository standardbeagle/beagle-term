<script lang="ts">
  import { claudeRests } from '$lib/stores/claude-rests.svelte';
  import { editRounds } from '$lib/stores/edit-rounds.svelte';
  import Terminal from '$lib/components/Terminal.svelte';
  // FileEditor (CodeMirror) is loaded the first time an editor opens, not at startup.
  import { loadFileEditor } from '$lib/components/lazy-components';
  import { whileVisible } from '$lib/stores/page-visibility.svelte';
  import { describeLoadError } from '$lib/utils/lazy-module';
  import { editedFile } from '$lib/utils/editor-file';
  import { viewerPanels } from '$lib/stores/viewer-panels';
  import { parentDirectory } from '$lib/utils/host-path';
  import { liveViewerHosts, viewerSourceOf } from '$lib/stores/viewer-host-lookup';
  import ViewerPanelBody from '$lib/components/viewers/ViewerPanelBody.svelte';
  import PaneControls from './PaneControls.svelte';
  import { paneTabs } from '$lib/stores/pane-tabs.svelte';
  import DatabaseBrowser from '$lib/components/database/DatabaseBrowser.svelte';
  import ClaudeChat from '$lib/components/ClaudeChat.svelte';
  import ClaudeResumeList from '$lib/components/ai/ClaudeResumeList.svelte';
  import type { AskingChat } from '$lib/stores/claude-conversations';
  import type { ResumeWanted } from '$lib/utils/claude-command';
  import { buildClaudeSpawnArgs } from '$lib/utils/claude-pty';
  import { goToTerminal } from '$lib/utils/post-owner';
  import { openNode } from '$lib/utils/rail-open';
  import LegacyCopilotChat from '$lib/components/LegacyCopilotChat.svelte';
  import AcpChat from '$lib/components/AcpChat.svelte';
  import ConnectionAutocomplete from '$lib/components/ConnectionAutocomplete.svelte';
  import WidgetPanelView from '$lib/components/widgets/WidgetPanelView.svelte';
  import { peeledKeys } from '$lib/stores/panel-views.svelte';
  import { widgetTabKey } from '$lib/utils/pane-tabs';
  import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
  import BrowserPanel from '$lib/components/BrowserPanel.svelte';
  import { browserPanelStore, type BrowserPanel as BrowserPanelState } from '$lib/stores/browser-panels.svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { untrack } from 'svelte';
  import { onMount } from 'svelte';
  import type { Attachment } from 'svelte/attachments';
  import { type AgentChatSlot } from '$lib/stores/desktop-overlay.svelte';
  import { agentProcesses } from '$lib/stores/agent-processes.svelte';
  import { successorForegroundProcessId } from '$lib/stores/desktop-shared';
  import ChatPaneSlot from './ChatPaneSlot.svelte';
  import type { ChatPaneControls } from './chat-pane-context';
  import { consoleStore } from '$lib/stores/console.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { connectedShellHosts } from '$lib/stores/windows-shells';
  import { dockStore } from '$lib/stores/dock.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { provideDesktopLifecycle } from '$lib/utils/desktop-lifecycle';
  import type { AiChatInit } from '$lib/stores/ai-chat.svelte';
  import { databaseSessionResolver, getOverlayManager, sessionToRestartOn, type PtyRequestEvent } from '$lib/stores/overlay-manager.svelte';
  import type { DesktopOverlayState } from '$lib/stores/desktop-overlay.svelte';
  import { on } from '$lib/stores/messages';
  import { remoteConnectionKey, connectionStore, formatFailureReason } from '$lib/stores/connection.svelte';
  import { uploadPercent } from '$lib/utils/connection-stages';
  import { hostLabelOf, hostPhrases, hostReconnect } from '$lib/utils/connection-summary';
  import ConnectionMark from './ConnectionMark.svelte';
  import ConnectionProgressDetail from '$lib/components/ConnectionProgressDetail.svelte';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import { servedHtml } from '$lib/stores/served-html-live';


  const activeSessionManagerId = $derived(desktopStore.activeForegroundProcess?.sessionManagerId);
  // NOTE: agents are deliberately passed NO cwd. The backend resolves it from the session named
  // by sessionManagerId, by asking the session server (sm.get-env) for that session manager's
  // live working directory — see SessionScope / SessionCwd. `cd` runs inside the session's
  // runspace like any other command and the server re-reads the runspace's location afterwards,
  // so the server already holds the only correct answer; a GUI copy could only go stale, and on
  // a remote host would name a directory on the wrong machine.
  //
  // The one exception is a cwd the HOST reported: a restarted /acp chat carries the directory its
  // agent actually ran in (`acp:attached`'s cwd, put on `init` by restartChat). It is a path on
  // that host, and without it a Resume started the agent wherever the session had since `cd`ed
  // to — `session/load` against the wrong project. Normal opens carry none, and pass none.

  interface ConnectionSelection {
    kind: string;
    name: string;
    uri?: string;
  }

  interface Props {
    overlay: DesktopOverlayState;
    isEmptyDesktop: boolean;
    isActive?: boolean;
    /** The desktop this stack renders — forwarded to Terminal so its execution
     * list is scoped to this desktop (stable across other desktops' switches). */
    desktopId?: string;
    onSelectConnection: (connection: ConnectionSelection) => void;
    onRunCommand: (command: string) => void;
  }

  let {
    overlay,
    isEmptyDesktop,
    isActive = true,
    desktopId,
    onSelectConnection,
    onRunCommand
  }: Props = $props();

  const overlayManager = getOverlayManager();


  // Panels are per desktop, so a panel spawned on one desktop does not follow the user to another.
  const widgetPanels = $derived(widgetPanelStore.panelsFor(desktopId ?? null));
  // A panel whose process is on any desktop is a tab of that process's pane (PaneTabs, model `pane-tabs`), or a
  // panel of its own once peeled out (PanelHost). Only one no pane here owns is drawn in the desktop's strip.
  const strayWidgetPanels = $derived.by(() => {
    const here = new Set(desktopStore.desktops.flatMap((d) => d.processes.map((p) => p.id)));
    const peeled = peeledKeys(desktopStore.desktops);
    return widgetPanels.filter((p) => !(p.ownerProcessId && here.has(p.ownerProcessId)) && !peeled.has(widgetTabKey(p.id)));
  });
  const browserPanels = $derived(browserPanelStore.panelsFor(desktopId ?? null));
  // Viewer panels: `viewer` desktop processes of this desktop, each mounted in the park below.
  const viewerProcesses = $derived(desktopStore.desktops.find((d) => d.id === desktopId)
    ?.processes.filter((p) => p.type === 'viewer') ?? []);
  /** Every desktop's processes: a viewer's owner terminal may have moved to another desktop. */
  const allProcesses = $derived(desktopStore.desktops.flatMap((d) => d.processes));
  // The editor answers a Program Edit round: its conflict choices then include ending the round.
  const editRoundBound = $derived(editRounds.answers(desktopId ?? null, editedFile(overlay)));
  const editorSessionId = $derived(desktopStore.desktops.find((d) => d.id === desktopId)
    ?.processes.find((p) => p.id === overlay.editorOwnerProcessId)?.sessionManagerId
    ?? consoleStore.shellRow(overlay.editorOwnerProcessId)?.sessionManagerId ?? null);


  // Doctor results by connectionKey — populated by workspace:doctor-result events
  let doctorResults = $state<Map<string, { stage: string; status: string; message: string; fix?: string; fixAction?: string }[]>>(new Map());
  let doctorExpanded = $state<Map<string, boolean>>(new Map());

  onMount(() => {
    const unsub = on<{ connectionKey: string; results: { stage: string; status: string; message: string; fix?: string; fixAction?: string }[] }>(
      'workspace:doctor-result',
      (payload) => {
        const next = new Map(doctorResults);
        next.set(payload.connectionKey, payload.results);
        doctorResults = next;
      }
    );
    return () => {
      unsub();
    };
  });

  // Derive connectionKey for the active foreground process
  const activeConnectionKey = $derived.by(() => {
    const proc = desktopStore.activeForegroundProcess;
    return remoteConnectionKey(proc?.sessionManagerId);
  });

  // Provide desktop lifecycle context so descendant components can register
  // onHide/onShow callbacks that fire on desktop visibility changes.
  const lifecycle = provideDesktopLifecycle(() => isActive);

  // Track previous isActive to detect transitions (hide/show).
  // Use untrack() around the fire calls so that any $state mutations
  // inside onShow/onHide callbacks don't create a dependency cycle
  // back to this effect (prevents effect_update_depth_exceeded).
  let lifecycleInitialized = false;
  $effect(() => {
    const active = isActive;
    if (!lifecycleInitialized) {
      lifecycleInitialized = true;
      return;
    }
    untrack(() => {
      if (active) {
        lifecycle.fireShow();
      } else {
        lifecycle.fireHide();
      }
    });
  });

  // Derive overlay visibility — use $derived instead of $effect + $state
  // to avoid effect_update_depth_exceeded on desktop switch.
  const hasOverlay = $derived(
    overlay.editingFilePath != null ||
    overlay.viewerFilePath != null ||
    overlay.database != null
  );

  // A layer opening hides the terminal layer (visibility: hidden), which blurs whatever the user
  // was typing in there — the command input, a terminal. Whoever opened it (an agent's
  // `bctl editor open` included), the keyboard must not fall to the body, where keys are lost,
  // nor into the editor, where they would edit the file: it goes to the covering layer's root,
  // which takes no text. Closing the layer returns focus to the input (focus-return.ts). A layer
  // the user opened then focuses its own content (claimOpen), from there.
  let terminalLayerEl = $state<HTMLElement | null>(null);
  let typingUnderCover = false;
  $effect.pre(() => {
    if (!hasOverlay) return;
    const active = untrack(() => document.activeElement);
    typingUnderCover = !!terminalLayerEl && !!active && terminalLayerEl.contains(active);
  });
  $effect(() => {
    if (!hasOverlay || !typingUnderCover) return;
    typingUnderCover = false;
    const active = document.activeElement;
    if (active && active !== document.body && !terminalLayerEl?.contains(active)) return;
    const host = terminalLayerEl?.parentElement;
    const layers = host ? Array.from(host.querySelectorAll<HTMLElement>(':scope > .overlay-layer:not(.terminal-layer)')) : [];
    layers[layers.length - 1]?.focus({ preventScroll: true });
  });

  // Connection state for the active foreground process
  const foregroundProcess = $derived(desktopStore.activeForegroundProcess);
  const activeSmState = $derived(
    foregroundProcess ? sessionManagerStore.getStateForProcess(foregroundProcess) : undefined
  );
  const showReconnectBanner = $derived(
    activeSmState === 'disconnected' ||
    activeSmState === 'failed' ||
    activeSmState === 'reconnecting'
  );

  // Stage progress from connection store — used to show upload progress in reconnect banner
  const activeConnectionState = $derived(
    activeConnectionKey ? connectionStore.getConnectionState(activeConnectionKey) : undefined
  );
  /** Long absent and probed quietly: said once, calmly, with nothing turning. */
  const hostAway = $derived(activeSmState === 'reconnecting' && activeConnectionState?.away === true);
  const activeStageMessage = $derived(
    activeConnectionState?.stageMessage ?? null
  );
  // Shared with the connection picker so the two cannot disagree about what upload progress is.
  const uploadPct = $derived(
    uploadPercent(activeConnectionState?.stage, activeStageMessage)
  );
  const isUploadStage = $derived(uploadPct !== null);

  // The banner and the rail press the same reconnect (connection-summary): one in flight per host,
  // shown here and on the rail alike, and pending until the session is usable — not until the
  // backend says it started. The banner's own manager goes first.
  const hostActs = hostReconnect();
  const reconnectInFlight = $derived(!!activeConnectionKey && hostActs.isReconnecting(activeConnectionKey));
  const reconnectRefusal = $derived.by(() => {
    const v = activeConnectionKey ? hostActs.view(activeConnectionKey) : undefined;
    return v?.phase === 'refused' ? v.message : null;
  });

  function reconnectFromBanner() {
    const smId = activeSessionManagerId;
    if (!smId) return;
    if (activeConnectionKey) void hostActs.reconnectHost(activeConnectionKey, smId);
    else void sessionManagerStore.reconnect(smId);
  }

  function cancelFromBanner() {
    const smId = activeSessionManagerId;
    if (!smId) return;
    if (activeConnectionKey) hostActs.cancelHost(activeConnectionKey, smId);
    else sessionManagerStore.cancelReconnect(smId);
  }

  // --- Agent chats ------------------------------------------------------------------------
  // Each chat is an `agent` desktop process (agent-processes.svelte.ts). Its component is mounted
  // HERE, keyed by slot, so it survives every pane change — a remount would re-attach the agent and
  // replay its transcript — and its body is moved into whichever pane hosts its process (Terminal's
  // main or split pane). With no host (another tab in front, or docked) it waits in the park,
  // mounted and listening, as a backgrounded chat always did.

  /**
   * Moves the chat's body into its process's host while there is one, and home again when there
   * is not. The attachment re-runs when the host changes, because `hostOf` reads the registry.
   */
  function hostedIn(slot: AgentChatSlot): Attachment<HTMLElement> {
    return hostedInProcess(slot.processId);
  }

  /** Moves the element into the pane that shows `processId` while one does (a chat). */
  function hostedInProcess(processId: string | null | undefined): Attachment<HTMLElement> {
    return (el) => {
      const home = el.parentElement;
      const host = agentProcesses.hostOf(processId);
      if (!host || !home) return;
      host.appendChild(el);
      return () => {
        if (home.isConnected) home.appendChild(el);
        else el.remove();
      };
    };
  }

  function desktopOf() {
    return desktopStore.desktops.find((d) => d.id === desktopId);
  }

  // --- Browser panels -----------------------------------------------------------------------
  // A panel's page is never reparented: moving an iframe in the DOM reloads it, and the pane that
  // shows a process is torn down and rebuilt by every split, unsplit and dock (its DOM is gone before
  // any teardown could carry the page out). So the page stays in the browser layer below, and is
  // laid over the box of the pane that hosts its process (BrowserHost, through the host registry),
  // over the desktop as a modal, or parked — hidden, still laid out at a real size, still running.
  let browserLayerEl: HTMLDivElement | undefined = $state();
  const modalPanels = $derived(browserPanels.filter((p) => p.modal));

  /** A pane that moves without changing size (a neighbour docked away) is caught up with this often. */
  const BROWSER_PLACE_POLL_MS = 250;

  type Placement = { kind: 'park' } | { kind: 'modal' } | { kind: 'pane'; x: number; y: number; w: number; h: number };

  /** Where a page is drawn this frame. A host that is not on screen (zoomed out, glanced) parks it. */
  function placementOf(modal: boolean, host: HTMLElement | undefined, covered: boolean): Placement {
    if (modal) return { kind: 'modal' };
    if (!host || covered || !browserLayerEl || !host.isConnected) return { kind: 'park' };
    if (typeof host.checkVisibility === 'function' && !host.checkVisibility({ visibilityProperty: true })) return { kind: 'park' };
    const r = host.getBoundingClientRect();
    if (r.width < 1 || r.height < 1) return { kind: 'park' };
    const base = browserLayerEl.getBoundingClientRect();
    return { kind: 'pane', x: r.left - base.left, y: r.top - base.top, w: r.width, h: r.height };
  }

  function applyPlacement(el: HTMLElement, p: Placement): void {
    el.dataset.placement = p.kind;
    if (p.kind === 'pane') {
      el.style.left = `${p.x}px`;
      el.style.top = `${p.y}px`;
      el.style.width = `${p.w}px`;
      el.style.height = `${p.h}px`;
    } else {
      el.style.left = el.style.top = el.style.width = el.style.height = '';
    }
  }

  /**
   * Keeps one page over its pane. The pane's box moves without telling anyone (a split, a border
   * drag, a sidebar opening), so while it is hosted the box is re-read and written only when it changed.
   * It is re-read when the pane or the layer is resized, when the window is, and on a slow poll for a
   * move that changes no size; parked behind an overlay or modal, nothing is polled. It used to be
   * re-read on every animation frame, which kept the page's frame loop running at 60 Hz for as long
   * as a browser panel was open: the renderer and the GPU process never went idle.
   */
  function browserPlaced(panel: BrowserPanelState): Attachment<HTMLElement> {
    return placedOver(panel.id, () => panel.modal);
  }

  /**
   * Lays `el` over the pane that hosts `processId` (or over the desktop as a modal, or parks it),
   * and keeps it there as the pane moves or resizes. Never reparents it: a browser panel's page and a
   * viewer panel's PDF are iframes, and moving an iframe in the DOM reloads it.
   */
  function placedOver(processId: string, modalOf: () => boolean = () => false): Attachment<HTMLElement> {
    return (el) => {
      const host = agentProcesses.hostOf(processId);
      const covered = hasOverlay;
      const modal = modalOf(); // read here, so a modal change re-places
      let last = '';
      const place = () => {
        const p = placementOf(modal, host, covered);
        const key = JSON.stringify(p);
        if (key !== last) {
          last = key;
          applyPlacement(el, p);
        }
      };
      place();
      if (modal || !host || covered) return;
      const resized = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(place);
      resized?.observe(host);
      if (browserLayerEl) resized?.observe(browserLayerEl);
      window.addEventListener('resize', place);
      const stopPoll = whileVisible(place, BROWSER_PLACE_POLL_MS);
      return () => {
        resized?.disconnect();
        window.removeEventListener('resize', place);
        stopPoll();
      };
    };
  }

  /** A press anywhere on a page's frame (or a viewer panel) focuses its pane, as a press on a terminal's pane does. */
  function focusBrowserPane(panelId: string): void {
    if (!desktopId) return;
    const d = desktopOf();
    if (d && d.foregroundProcessId !== panelId && agentProcesses.isHosted(panelId)) desktopStore.focusSplitPane(desktopId, panelId);
  }

  function dismissModals(): void {
    for (const p of modalPanels) browserPanelStore.setModal(p.id, false);
    if (desktopId) centerFocus.request(desktopId);
  }

  /**
   * The process a chat steps aside for: the one it was opened from, else the desktop's fallback. Not a
   * docked one: bringing it to the front would take it off the dock, and the user acted on the chat.
   */
  function returnTarget(slot: AgentChatSlot): string | null {
    const d = desktopOf();
    if (!d || !slot.processId) return null;
    if (slot.ownerProcessId && slot.ownerProcessId !== slot.processId
        && d.processes.some((p) => p.id === slot.ownerProcessId)
        && !dockStore.isDocked(d.id, slot.ownerProcessId)) return slot.ownerProcessId;
    const next = successorForegroundProcessId(d.processes, slot.processId, (id) => dockStore.isDocked(d.id, id));
    return next !== slot.processId ? next : null;
  }

  function splitOther(slot: AgentChatSlot): string | null {
    if (!desktopId || !slot.processId) return null;
    const pair = desktopStore.splitPairFor(desktopId);
    if (!pair) return null;
    if (pair.main === slot.processId) return pair.split;
    if (pair.split === slot.processId) return pair.main;
    return null;
  }

  /** The chat stepped aside (docked): whatever is now in front takes the keyboard. */
  function focusTerminalSoon() {
    if (desktopId) centerFocus.request(desktopId);
  }

  /** The controls a terminal process has, for a chat: split, dock, step aside. */
  /** The last segment of a folder path, for a Back button. */
  function folderName(path: string): string {
    const trimmed = path.replace(/[\\/]+$/, '');
    return trimmed.split(/[\\/]/).pop() || trimmed || path;
  }

  /**
   * A chat's ✕: the view closes and the agent keeps running, docked (panel-close.ts — closing a view onto
   * running work detaches it). A chat with no process of its own has no dock card to go to; it closes.
   */
  function closeChatView(kind: 'claude' | 'acp', slot: AgentChatSlot) {
    if (desktopId && slot.processId) controlsFor(slot).dock();
    else overlay.closeChat(kind, slot.id);
  }

  function controlsFor(slot: AgentChatSlot): ChatPaneControls {
    return {
      get split() { return splitOther(slot) !== null; },
      toggleSplit() {
        const pid = slot.processId;
        if (!desktopId || !pid) return;
        if (splitOther(slot)) {
          desktopStore.closeSplit(desktopId);
          desktopStore.foregroundProcess(desktopId, pid);
        } else {
          const partner = returnTarget(slot);
          desktopStore.foregroundProcess(desktopId, pid);
          if (partner) desktopStore.splitWith(desktopId, partner);
        }
        // The button was clicked from the chat, so the chat keeps the keyboard either way.
        slot.session.requestFocus();
      },
      get docked() {
        return !!desktopId && !!slot.processId && dockStore.isDocked(desktopId, slot.processId);
      },
      dock() {
        if (desktopId && slot.processId) desktopStore.dockProcess(desktopId, slot.processId);
        focusTerminalSoon();
      },
      undock() {
        const pid = slot.processId;
        if (!desktopId || !pid) return;
        // A dock card's click: off the dock and in front, since it is
        // being looked at — bringing it to the front is what undocks it.
        desktopStore.foregroundProcess(desktopId, pid);
        centerFocus.request(desktopId);
      },
      leave() {
        if (!desktopId) return;
        const other = splitOther(slot);
        if (other) desktopStore.focusSplitPane(desktopId, other);
        else {
          // Nothing else is on the desktop: stepping aside is then asking for the shell, docked or not.
          const target = returnTarget(slot) ?? slot.ownerProcessId;
          if (target) desktopStore.foregroundProcess(desktopId, target);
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
        if (where === 'editor') overlayManager.openEditor(overlay, path, { ownerProcessId: owner, ...at });
        else if (where === 'viewer') {
          overlayManager.openViewer(overlay, path, { ownerProcessId: owner, ...(host?.uri ? { host: { kind: host.kind, uri: host.uri } } : {}) });
        } else if (desktopId) {
          viewerPanels.open(desktopId, where === 'folder' ? parentDirectory(path) || path : path,
            { owner, host, ...(slot.processId ? { beside: slot.processId } : {}) });
        }
      },
      openTerminalBeside(cwd?: string) {
        openTerminalBeside(slot, cwd);
      },
      openGitPanel(root: string) {
        // Bound to the chat's host and owner process, like a panel a `git status` there spawns.
        const smId = chatSessionManagerId(slot);
        if (!desktopId || !smId) return;
        widgetPanelStore.open(desktopId, 'gitStatus', { sessionManagerId: smId, repoPath: root }, null, slot.ownerProcessId ?? null);
      }
    };
  }

  /** The chat's session manager: the one it was started on, else its owner process's. */
  function chatSessionManagerId(slot: AgentChatSlot): string | null {
    const fromInit = slot.session.init?.sessionManagerId as string | undefined;
    if (fromInit) return fromInit;
    const d = desktopStore.desktops.find((x) => x.id === desktopId);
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
      await overlay.restartChat(kind, slot.id, { ...init, sessionManagerId }, { ...how, from });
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
    if (!event.resume || event.type === 'acp') overlayManager.handlePtyRequest(overlay, event);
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
    overlayManager.handlePtyRequest(overlay, {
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
    const here = overlay.findChat('claude', holder.processId);
    if (here) { overlay.selectChat('claude', here.id); return null; }
    if (holder.state === 'terminal') return goToTerminal({ processId: holder.processId, name: holder.title });
    const there = desktopStore.locateClaudeChat(holder.processId);
    if (!there) { attachClaudeChat(asker, holder.processId, holder); return null; }
    const show = () => openNode({ to: 'process', desktopId: there.desktopId, processId: there.processId }, overlayManager);
    if (there.detached) desktopStore.reattachDesktop(there.desktopId, show); else show();
    return null;
  }

  /** Goes to an /acp chat on whatever desktop; one that no desktop shows is opened here. */
  function showAcpChat(asker: AgentChatSlot, sessionId: string): string | null {
    const here = overlay.findChat('acp', sessionId);
    if (here) { overlay.selectChat('acp', here.id); return null; }
    const there = desktopStore.locateAcpChat(sessionId);
    if (!there) {
      overlayManager.handlePtyRequest(overlay, {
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
    if (!desktopId) return;
    const smId = chatSessionManagerId(slot);
    const sm = smId ? sessionManagerStore.getSessionManager(smId) : undefined;
    const source = sm && sm.connectionKind !== 'local' && sm.connectionUri
      ? { kind: sm.connectionKind, uri: sm.connectionUri }
      : undefined;
    const cwd = at || chatCwd(slot);
    if (slot.processId) desktopStore.foregroundProcess(desktopId, slot.processId);
    desktopStore.createPtyProcess(desktopId, undefined, undefined, undefined, {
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
    if (!desktopId || !target) {
      notificationStore.showToast('Nowhere to insert', 'This desktop has no terminal with a command line. Copy the code instead.', 'info');
      return;
    }
    desktopStore.setInputOf(target, command);
    if (splitOther(slot) === target) desktopStore.focusSplitPane(desktopId, target);
    else desktopStore.foregroundProcess(desktopId, target);
    focusTerminalSoon();
  }
</script>

<!-- View switching: CSS-based hiding preserves state and avoids jarring transitions -->
{#if isEmptyDesktop && !hasOverlay}
  <ConnectionAutocomplete
    mode="empty-desktop"
    onSelectConnection={onSelectConnection}
    onRunCommand={onRunCommand}
    onClose={() => {}}
    shellHosts={connectedShellHosts()}
  />
{:else}
  <div class="overlay-layer terminal-layer" class:hidden={hasOverlay} bind:this={terminalLayerEl}>
    <!-- A host on an older session server is asked about once, app-wide, by the header line
         (ReplaceServersBar) — not here, where it showed only on the open tab, once per host. -->
    {#if showReconnectBanner && activeSessionManagerId}
      <div
        class="reconnect-banner"
        class:reconnecting={activeSmState === 'reconnecting'}
        class:away={hostAway}
        class:failed={activeSmState === 'failed'}
        class:disconnected={activeSmState === 'disconnected'}
      >
        <span class="reconnect-icon">
          {#if hostAway}
            <ConnectionMark kind="reconnecting" />
          {:else if activeSmState === 'reconnecting'}
            <span class="spinner"></span>
          {:else}
            !
          {/if}
        </span>
        <span class="reconnect-message">
          {#if hostAway && activeConnectionState}
            {hostPhrases(hostLabelOf(activeConnectionKey!, sessionManagerStore.getSessionManager(activeSessionManagerId)?.hostLabel), activeConnectionState).join(' · ')}
          {:else if activeSmState === 'reconnecting'}
            {#if activeStageMessage}
              {activeStageMessage}
            {:else}
              Reconnecting...
            {/if}
          {:else if activeSmState === 'failed'}
            {activeConnectionState ? formatFailureReason(activeConnectionState) : 'Connection failed'}
          {:else}
            Connection lost
          {/if}
          {#if reconnectRefusal}
            <span class="reconnect-refusal">· {reconnectRefusal}</span>
          {/if}
        </span>
        {#if isUploadStage && uploadPct !== null}
          <span class="upload-progress-bar">
            <span class="upload-progress-fill" style="width: {uploadPct}%"></span>
          </span>
        {/if}
        <div class="reconnect-actions">
          {#if hostAway && !reconnectInFlight}
            <button type="button" class="reconnect-btn primary" onclick={reconnectFromBanner}>
              Reconnect now
            </button>
          {/if}
          {#if activeSmState === 'reconnecting' || reconnectInFlight}
            {#if reconnectInFlight && activeSmState !== 'reconnecting'}
              <button type="button" class="reconnect-btn primary" disabled>Reconnecting…</button>
            {/if}
            <button type="button" class="reconnect-btn cancel" onclick={cancelFromBanner}>
              {hostAway && !reconnectInFlight ? 'Stop trying' : 'Cancel'}
            </button>
          {:else}
            <button type="button" class="reconnect-btn primary" onclick={reconnectFromBanner}>
              Reconnect
            </button>
          {/if}
        </div>
      </div>
      <!-- The banner's one line says what the connect is doing NOW; the trail says what it has
           already done and how long each step took. On a failure it is the last thing that
           worked, which is where diagnosis starts. -->
      {#if activeConnectionState?.stages?.length && !hostAway}
        <div class="reconnect-progress">
          <ConnectionProgressDetail
            stages={activeConnectionState.stages}
            live={activeSmState === 'reconnecting'}
            limit={5}
          />
        </div>
      {/if}
      {#if activeSmState === 'failed' && activeConnectionKey && doctorResults.has(activeConnectionKey)}
        {@const results = doctorResults.get(activeConnectionKey)!}
        {@const expanded = doctorExpanded.get(activeConnectionKey) ?? false}
        <div class="doctor-section">
          <button
            type="button"
            class="doctor-toggle"
            onclick={() => {
              const next = new Map(doctorExpanded);
              next.set(activeConnectionKey, !expanded);
              doctorExpanded = next;
            }}
          >
            <span class="doctor-toggle-icon">{expanded ? '▼' : '►'}</span>
            Diagnostics
          </button>
          {#if expanded}
            <ul class="doctor-results">
              {#each results as result (result.stage)}
                <li class="doctor-result doctor-result--{result.status}">
                  <span class="doctor-stage">{result.stage}</span>
                  <span class="doctor-message">{result.message}</span>
                  {#if result.fix}
                    <span class="doctor-fix">{result.fix}</span>
                  {/if}
                </li>
              {/each}
            </ul>
          {/if}
        </div>
      {/if}
    {/if}
    <Terminal
      bind:this={overlay.terminalRef}
      {desktopId}
      {overlay}
      layerHidden={hasOverlay}
      onPtyRequest={openRequested}
      onViewRequest={(filePath, ownerProcessId) => overlayManager.openViewer(overlay, filePath, { ownerProcessId })}
      onDatabaseRequest={(path, sessionManagerId, ownerProcessId) =>
        overlayManager.openDatabase(overlay, path, { sessionManagerId, ownerProcessId })}
    />

    <!--
      Widget panels sit beside the terminal rather than inside its output, because they outlive the
      execution that spawned them: a panel keeps reporting on its repository while further commands
      run. Keyed by id so Svelte never reuses one panel's DOM for another repository.
    -->
    {#if desktopId && strayWidgetPanels.length > 0}
      <div class="widget-panels">
        {#each strayWidgetPanels as panel (panel.id)}
          <WidgetPanelView {desktopId} {panel} />
        {/each}
      </div>
    {/if}

  </div>
{/if}

<!--
  Browser panels: each is a `browser` desktop process (types/desktop.ts), so it is a tile, a split
  partner and a dock card like a terminal. Its page is mounted HERE, keyed by panel id, and laid over
  the pane that hosts its process (browserPlaced), over the desktop as a modal, or parked: never
  remounted by a split, a dock or a modal, so the page keeps its state and stays drivable by agents
  wherever it is.
-->
<div class="browser-layer" class:has-modal={modalPanels.length > 0} bind:this={browserLayerEl}>
  {#if modalPanels.length > 0}
    <!-- svelte-ignore a11y_no_static_element_interactions, a11y_click_events_have_key_events -->
    <div class="browser-backdrop" data-testid="browser-modal" onclick={dismissModals}></div>
  {/if}
  <!--
    Viewer panels (`viewer` desktop processes): mounted here, keyed by process id, and laid over the
    pane that shows their process (ViewerHost) like a browser panel's page — never moved into it. A
    PDF is an iframe, and moving an iframe in the DOM reloads it: a PDF moved to another pane, split
    or unsplit, docked and brought back, used to start again at page one. A video keeps playing and
    a folder listing keeps its scroll for the same reason. ViewerPanelBody keys the viewer again by its
    binding as it resolves NOW (owner, live session, path): a folder panel pointing its file panel at
    another file is a new viewer, and so is the same file after its owner's session reconnects.
  -->
  {#if desktopId}
    {#each viewerProcesses as vp (vp.id)}
      <!-- svelte-ignore a11y_no_static_element_interactions -->
      <div class="browser-slot viewer-panel-slot" data-testid="viewer-panel-slot" data-process-id={vp.id}
        onpointerdown={() => focusBrowserPane(vp.id)}
        {@attach placedOver(vp.id)}>
        <div class="viewer-panel-bar">
          <span class="viewer-panel-name" title={vp.command}>{vp.name}</span>
          {#if !(desktopId && paneTabs.isFolded(desktopId, vp.id))}<PaneControls desktopId={desktopId} processId={vp.id} />{/if}
        </div>
        <ViewerPanelBody
          process={vp}
          processes={allProcesses}
          lookup={liveViewerHosts}
          onClose={() => desktopStore.killProcess(desktopId!, vp.id)}
          onResolvedPath={(path) => viewerPanels.pin(vp.id, path)}
          onOpenUrl={(url) => { void browserPanelStore.open(desktopId!, url).catch(() => {}); }}
          onOpenFile={(path) => viewerPanels.open(desktopId!, path, { owner: vp.viewerOwnerProcessId ?? null, host: vp.viewerHost ?? null, beside: vp.id })}
          onOpenFromFolder={(path) => viewerPanels.openFromFolder(desktopId!, vp.id, path)}
          onEdit={(path) => overlayManager.openEditor(overlay, path, { ownerProcessId: vp.viewerOwnerProcessId ?? null })}
          onServeHtml={(path, sessionManagerId) => servedHtml.open({
            desktopId: desktopId!, sessionManagerId, path, owner: vp.viewerOwnerProcessId ?? null, beside: vp.id
          })}
        />
      </div>
    {/each}
  {/if}
  {#each browserPanels as panel (panel.id)}
    <!-- svelte-ignore a11y_no_static_element_interactions -->
    <div class="browser-slot" data-testid="browser-slot" data-panel-id={panel.id}
      role={panel.modal ? 'dialog' : undefined} aria-modal={panel.modal ? 'true' : undefined}
      aria-label={panel.modal ? `Browser: ${panel.title || panel.url}` : undefined}
      onpointerdown={() => focusBrowserPane(panel.id)}
      onkeydown={(e) => { if (panel.modal && e.key === 'Escape') { e.stopPropagation(); dismissModals(); } }}
      {@attach browserPlaced(panel)}>
      <BrowserPanel {panel} {desktopId}
        onClose={(id) => { browserPanelStore.close(id); if (desktopId) centerFocus.request(desktopId); }} />
    </div>
  {/each}
</div>

<!-- File Editor overlay (for /edit command) -->
{#if overlay.editingFilePath}
  <div class="overlay-layer editor-layer" tabindex="-1">
    {#if overlayManager.editorBackTo(overlay)}
      <!-- Back is its own control: the editor's Close closes it outright (panel-close.ts). -->
      <button type="button" class="layer-back" data-testid="editor-back" title={`Back to ${overlayManager.editorBackTo(overlay)}`}
        onclick={() => overlayManager.closeEditor(overlay, { back: true })}>&#x2039; {folderName(overlayManager.editorBackTo(overlay) ?? '')}</button>
    {/if}
    <!-- The draft lives on the overlay (editorContent/editorDirty), not in the component, so the
         editor mounting a moment later on its first open loses nothing. Once loaded the module
         is cached and the await resolves before a pending state is ever shown. -->
    {#await loadFileEditor()}
      <div class="lazy-state" role="status">Loading editor…</div>
    {:then { default: FileEditor }}
      {#key `${overlay.editorOwnerProcessId}:${overlay.editingFilePath}:${overlay.editorGeneration}`}
      <FileEditor
        filePath={overlay.editingFilePath}
        sessionId={editorSessionId}
        savedContent={overlay.editorContent}
        savedDirty={overlay.editorDirty}
        identity={overlay.editorIdentity}
        jump={overlay.editorJump}
        onClose={() => overlayManager.closeEditor(overlay)}
        onSave={() => editRounds.saved(desktopId ?? null, editedFile(overlay) ?? '')}
        answersRound={editRoundBound}
        onConflict={(standing) => editRounds.conflict(desktopId ?? null, editedFile(overlay) ?? '', standing)}
        onEndRound={() => editRounds.endInConflict(desktopId ?? null, overlay.editingFilePath ?? '')}
        onBufferChange={(content, dirty) => overlayManager.updateEditorBuffer(overlay, content, dirty)}
        onIdentity={(identity) => overlayManager.updateEditorIdentity(overlay, identity)}
        controller={(c) => overlayManager.registerEditorController(overlay, c)}
      />
      {/key}
    {:catch error}
      <div class="lazy-state lazy-error" role="alert">
        <span>Could not load the editor: {describeLoadError(error)}</span>
        <button data-panel-close type="button" class="reconnect-btn cancel" onclick={() => overlayManager.closeEditor(overlay)}>Close</button>
      </div>
    {/await}
  </div>
{/if}

<!-- File Viewer overlay (for /view command) -->
{#if overlay.viewerFilePath}
  <div class="overlay-layer viewer-layer" tabindex="-1">
    {#if overlayManager.viewerBackTo(overlay)}
      <!-- Back is its own control: the viewer's Close closes it outright (panel-close.ts). -->
      <button type="button" class="layer-back" data-testid="viewer-back" title={`Back to ${overlayManager.viewerBackTo(overlay)}`}
        onclick={() => overlayManager.closeViewer(overlay, { back: true })}>&#x2039; {folderName(overlayManager.viewerBackTo(overlay) ?? '')}</button>
    {/if}
    <!-- Drawn through ViewerPanelBody, as a panel is: keyed by its DURABLE binding (owner, path) and
         by the session that binding resolves to NOW, so a new file or owner is a new request (the
         old instance's destroy aborts its in-flight load), and so is the same file once its owner's
         session reconnects under a new id or its host comes back while the overlay is open. -->
    <ViewerPanelBody
      overlay
      process={{ id: `viewer:${desktopId ?? ''}`, command: overlay.viewerFilePath, viewerOwnerProcessId: overlay.viewerOwnerProcessId ?? undefined, viewerHost: overlay.viewerHost ?? undefined }}
      processes={allProcesses}
      lookup={liveViewerHosts}
      binding={overlay.viewerBinding}
      cache={overlay.viewerCache}
      onCacheChange={(cache, binding) => { if (binding === overlay.viewerBinding) overlay.viewerCache = cache; }}
      topmost={!overlay.database}
      onClose={() => overlayManager.closeViewer(overlay)}
      onResolvedPath={(path) => overlayManager.pinViewerPath(overlay, path)}
      onOpenUrl={(url) => { if (desktopId) void browserPanelStore.open(desktopId, url).catch(() => {}); }}
      onOpenFile={(path) => overlayManager.openViewer(overlay, path, { ownerProcessId: overlay.viewerOwnerProcessId, host: overlay.viewerHost, fromViewer: true })}
      onOpenFromFolder={(path) => overlayManager.openViewer(overlay, path, { ownerProcessId: overlay.viewerOwnerProcessId, host: overlay.viewerHost, fromViewer: true })}
      onEdit={(path) => overlayManager.switchViewerToEditor(overlay, path)}
      onServeHtml={desktopId ? (path, sessionManagerId) => servedHtml.open({
        desktopId: desktopId!, sessionManagerId, path, owner: overlay.viewerOwnerProcessId ?? null,
        beside: overlay.viewerOwnerProcessId ?? null
      }) : undefined}
      onPanel={(path) => {
        // The same file as a pane beside the terminal it came from, bound as the overlay was (owner
        // and host); the overlay goes.
        if (!desktopId) return;
        const owner = overlay.viewerOwnerProcessId ?? null;
        viewerPanels.open(desktopId, path, { owner, host: overlay.viewerHost, ...(owner ? { beside: owner } : {}) });
        overlayManager.closeViewer(overlay, { all: true });
      }}
    />
  </div>
{/if}

{#if resuming}
  {@const at = resuming}
  <ClaudeResumeList from={at.from} {...at.what} onClose={closeResumeList}
    onResumed={(chat) => { at.went = true; attachClaudeChat(at.asker, chat.chatProcessId, chat); }}
    onShow={async (holder) => { const why = await showConversation(at.asker, holder); at.went = why === null; return why; }} />
{/if}

<!-- Database browser overlay (for /db, or a listing's "Database" action) -->
{#if overlay.database}
  <div class="overlay-layer database-layer" tabindex="-1">
    <!-- Keyed by its DURABLE binding: a different file or owner is a new connection, not a prop
         change. Not by session-manager id — a reconnect re-mints that, and remounting would throw
         away the user's SQL and result; the browser re-resolves the session per request instead. -->
    {#key `${overlay.database.ownerProcessId ?? overlay.database.sessionManagerId ?? 'local'}:${overlay.database.path}`}
    <DatabaseBrowser
      path={overlay.database.path}
      sessionManagerId={databaseSessionResolver(overlay.database)}
      onClose={() => overlayManager.closeDatabase(overlay)}
    />
    {/key}
  </div>
{/if}

<!--
  Agent chats (/claude, /acp, and a legacy read-only Copilot transcript): the park. Every open chat is mounted here, keyed by its slot
  id (which never changes, so binding its session does not remount it), and its body is moved into
  its process's pane while one hosts it (hostedIn). Each chat mounts only while its session is
  active: a restart closes, ticks, and reopens, and the unmount between is what re-runs setup.
-->
<div class="chat-park" aria-hidden="true">
  {#each overlay.chatsOf('claude') as slot (slot.id)}
    <div class="chat-home">
      <div class="chat-slot claude-layer" data-testid="chat-slot" {@attach hostedIn(slot)}>
        {#if slot.session.active}
          <ChatPaneSlot controls={controlsFor(slot)}>
          <ClaudeChat
            session={slot.session}
            args={slot.session.init?.args as string[] ?? []}
            initialPrompt={slot.session.init?.initialPrompt}
            cwd={slot.session.init?.cwd as string | undefined}
            terminalSessionId={desktopStore.activeSessionId}
            sessionManagerId={slot.session.init?.sessionManagerId as string | undefined}
            {desktopId}
            ownerProcessId={slot.ownerProcessId ?? undefined}
            attachProcessId={slot.session.init?.attachProcessId as string | undefined}
            recovered={slot.session.init?.recovered as boolean | undefined}
            resumeArgv={slot.session.init?.resumeArgv as string[] | undefined}
            onRestart={(init, how) => void restart('claude', slot, init, how)}
            onClose={() => closeChatView('claude', slot)}
            onEnd={() => overlay.closeChat('claude', slot.id)}
            onBackground={() => controlsFor(slot).dock()}
            onInsertCommand={(command) => insertCommand(slot, command)}
            onOpenTerminal={(terminalProcessId, info) => {
              // D8: the terminal the daemon started for this chat, as an inline block in the chat's owner's transcript —
              // same desktop, same owner — shown beside the chat (a split with the owner), so both stay in view.
              if (!slot.ownerProcessId) return;
              desktopStore.attachInlineTerminal(slot.ownerProcessId, 'claude (continued from chat)', {
                attachSessionId: terminalProcessId,
                ...(info.sessionManagerId ? { sessionManagerId: info.sessionManagerId } : {}),
                ...(info.cwd ? { cwd: info.cwd } : {})
              });
              const controls = controlsFor(slot);
              if (!controls.split) controls.toggleSplit();
              // Pinned half and half. Left to follow focus, the owner's pane (unfocused, and ready while claude waits
              // at its prompt) was drawn as a 200px strip — no terminal at all, so the conversation the user was
              // sent to continue was nowhere on screen.
              if (desktopId && controls.split) desktopStore.setSplitRatio(desktopId, 0.5);
            }}
            onOpenThread={(thread, args) => overlayManager.handlePtyRequest(overlay, {
              type: 'claude',
              args,
              thread,
              sessionManagerId: slot.session.init?.sessionManagerId as string | undefined,
              ownerProcessId: slot.ownerProcessId
            })}
            onShowThread={(chatProcessId) => {
              const open = overlay.findChat('claude', chatProcessId);
              if (open) { overlay.selectChat('claude', open.id); return; }
              // Its chat is not open here (closed, or on another desktop): attach to it, as restore does.
              attachClaudeChat(askerOf(slot), chatProcessId);
            }}
            folder={chatCwd(slot)}
            onResumed={(chat) => attachClaudeChat(askerOf(slot), chat.chatProcessId, chat)}
            onShowConversation={(holder) => showConversation(askerOf(slot), holder)}
          />
          </ChatPaneSlot>
        {/if}
      </div>
    </div>
  {/each}

  {#each overlay.chatsOf('copilot') as slot (slot.id)}
    <div class="chat-home">
      <div class="chat-slot copilot-layer" data-testid="chat-slot" {@attach hostedIn(slot)}>
        {#if slot.session.active}
          <ChatPaneSlot controls={controlsFor(slot)}>
          <LegacyCopilotChat
            session={slot.session}
            sessionId={slot.session.init?.attachSessionId as string | undefined}
            sessionManagerId={slot.session.init?.sessionManagerId as string | undefined}
            {desktopId}
            onStartAcp={() => overlayManager.handlePtyRequest(overlay, {
              type: 'acp',
              command: 'copilot',
              args: [],
              sessionManagerId: slot.session.init?.sessionManagerId as string | undefined,
              ownerProcessId: slot.ownerProcessId
            })}
            onClose={() => overlay.closeChat('copilot', slot.id)}
            onBackground={() => controlsFor(slot).dock()}
            onInsertCommand={(command) => insertCommand(slot, command)}
          />
          </ChatPaneSlot>
        {/if}
      </div>
    </div>
  {/each}

  {#each overlay.chatsOf('acp') as slot (slot.id)}
    <div class="chat-home">
      <div class="chat-slot acp-layer" data-testid="chat-slot" {@attach hostedIn(slot)}>
        {#if slot.session.active}
          <ChatPaneSlot controls={controlsFor(slot)}>
          <AcpChat
            session={slot.session}
            folder={chatCwd(slot)}
            command={slot.session.init?.command as string | undefined}
            initialPrompt={slot.session.init?.initialPrompt}
            sessionManagerId={slot.session.init?.sessionManagerId as string | undefined}
            {desktopId}
            ownerProcessId={slot.ownerProcessId ?? undefined}
            attachSessionId={slot.session.init?.attachSessionId as string | undefined}
            resumeAgentSessionId={slot.session.init?.resumeAgentSessionId as string | undefined}
            cwd={slot.session.init?.cwd as string | undefined}
            permission={slot.session.init?.permission as string | undefined}
            openedByCaller={slot.session.init?.openedByCaller as boolean | undefined}
            resume={slot.session.init?.resume === true}
            onOpenBeside={(init) => overlayManager.handlePtyRequest(overlay, { type: 'acp', args: [], ...init, ...askerOf(slot) })}
            onShowChat={(sessionId) => showAcpChat(slot, sessionId)}
            onRestart={(init) => void restart('acp', slot, init)}
            onContinueInClaude={(init) => overlayManager.handlePtyRequest(overlay, {
              type: 'claude',
              args: [],
              ...(typeof init.cwd === 'string' ? { cwd: init.cwd } : {}),
              ...(Array.isArray(init.resumeArgv) ? { resumeArgv: init.resumeArgv as string[] } : {}),
              sessionManagerId: slot.session.init?.sessionManagerId as string | undefined,
              ownerProcessId: slot.ownerProcessId
            })}
            onClose={() => closeChatView('acp', slot)}
            onEnd={() => overlay.closeChat('acp', slot.id)}
            onBackground={() => controlsFor(slot).dock()}
            onInsertCommand={(command) => insertCommand(slot, command)}
          />
          </ChatPaneSlot>
        {/if}
      </div>
    </div>
  {/each}
</div>

<style>
  .overlay-layer {
    flex: 1;
    overflow: hidden;
    display: flex;
    flex-direction: column;
    transition: opacity 0.15s ease-in-out;
    position: absolute;
    inset: 0;
  }

  .overlay-layer:focus { outline: none; }

  .overlay-layer.hidden {
    opacity: 0;
    visibility: hidden;
    pointer-events: none;
    z-index: 0;
  }

  .overlay-layer:not(.hidden) {
    opacity: 1;
    pointer-events: auto;
    z-index: 1;
  }

  /* Where every chat waits while no pane hosts its process: mounted, listening, out of layout. */
  .chat-park {
    display: none;
  }

  .chat-home {
    display: contents;
  }

  /* A viewer panel's own bar: its name and the placement controls every panel process carries. */
  .viewer-panel-bar {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 2px 6px;
    border-bottom: 1px solid var(--border-color);
    background: var(--bg-secondary);
    font-size: calc(12 * var(--px));
    flex-shrink: 0;
  }
  .viewer-panel-name {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--fg-secondary);
  }

  /* One chat's body. In a pane it fills the host; the class names its kind for tests and themes. */
  .chat-slot {
    flex: 1;
    min-height: 0;
    width: 100%;
    height: 100%;
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }

  .editor-layer {
    z-index: 2;
  }

  /* Stand-in while a lazily loaded overlay's module arrives, or the reason it did not. */
  /* Back to the folder a file was opened from: above the overlay's own header, at its middle. The viewer's own
     overlay is z-index 10 (ViewerOverlay.svelte); below it, Back was painted over and could not be pressed. */
  .layer-back {
    position: absolute;
    top: 6px;
    left: 50%;
    transform: translateX(-50%);
    z-index: 11;
    border: 1px solid var(--border-color, var(--border));
    border-radius: 4px;
    background: var(--bg-secondary);
    color: var(--fg-primary, var(--text-primary));
    font: inherit;
    font-size: var(--fs-meta, 12px);
    padding: 1px 8px;
    cursor: pointer;
  }
  .lazy-state {
    flex: 1;
    display: flex;
    align-items: center;
    justify-content: center;
    gap: var(--spacing-sm, 8px);
    background-color: var(--bg-primary);
    color: var(--fg-secondary);
    font-family: var(--font-mono);
    font-size: 0.9em;
  }

  .lazy-error {
    color: var(--intent-error);
  }

  .viewer-layer {
    z-index: 2;
  }

  .database-layer {
    z-index: 2;
  }

  /* Reconnect banner */
  .reconnect-banner {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm, 8px);
    padding: var(--spacing-xs, 4px) var(--spacing-md, 12px);
    flex-shrink: 0;
    font-size: 0.85em;
    border-bottom: 1px solid var(--border-color);
  }

  .reconnect-banner.disconnected,
  .reconnect-banner.failed {
    background-color: color-mix(in srgb, var(--intent-error) 12%, var(--bg-primary));
    color: var(--intent-error);
  }

  .reconnect-banner.reconnecting {
    background-color: color-mix(in srgb, var(--intent-warning) 12%, var(--bg-primary));
    color: var(--intent-warning);
  }

  /* A state that can last all night: stated, not alarmed. */
  .reconnect-banner.away {
    background-color: var(--bg-secondary);
    color: var(--text-muted);
  }

  .reconnect-icon {
    font-weight: bold;
    font-size: 1.1em;
    flex-shrink: 0;
    width: 16px;
    height: 16px;
    display: flex;
    align-items: center;
    justify-content: center;
  }

  .reconnect-message {
    flex: 1;
  }

  .upload-progress-bar {
    flex-shrink: 0;
    width: 80px;
    height: 6px;
    border-radius: 3px;
    background-color: color-mix(in srgb, currentColor 20%, transparent);
    overflow: hidden;
    display: inline-block;
    vertical-align: middle;
  }

  .upload-progress-fill {
    display: block;
    height: 100%;
    background-color: currentColor;
    border-radius: 3px;
    transition: width 0.3s ease;
  }

  .reconnect-actions {
    display: flex;
    gap: var(--spacing-xs, 4px);
    flex-shrink: 0;
  }

  .reconnect-btn {
    padding: 3px 12px;
    border: none;
    border-radius: 4px;
    font-size: 0.85em;
    font-weight: 500;
    cursor: pointer;
    transition: all 0.15s;
  }

  .reconnect-btn.primary {
    background-color: var(--accent);
    color: var(--text-on-accent);
  }

  .reconnect-btn.primary:hover {
    background-color: color-mix(in srgb, var(--accent) 85%, white);
  }

  .reconnect-btn:disabled {
    opacity: 0.6;
    cursor: default;
  }

  .reconnect-refusal {
    margin-left: 4px;
    opacity: 0.85;
  }

  .reconnect-btn.cancel {
    background-color: var(--bg-tertiary);
    color: var(--fg-secondary);
  }

  .reconnect-btn.cancel:hover {
    background-color: var(--bg-secondary);
  }

  .spinner {
    display: inline-block;
    width: 12px;
    height: 12px;
    border: 2px solid currentColor;
    border-top-color: transparent;
    border-radius: 50%;
    animation: spin 0.8s linear infinite;
  }

  @keyframes spin {
    to { transform: rotate(360deg); }
  }

  .reconnect-progress {
    flex-shrink: 0;
    padding: 4px 12px 6px;
    border-bottom: 1px solid var(--border-color);
    background-color: var(--bg-secondary);
  }

  .doctor-section {
    flex-shrink: 0;
    border-top: 1px solid var(--border-color);
    background-color: color-mix(in srgb, var(--intent-error) 8%, var(--bg-primary));
    font-size: 0.8em;
  }

  .doctor-toggle {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
    padding: 4px var(--spacing-md, 12px);
    background: none;
    border: none;
    cursor: pointer;
    color: var(--fg-secondary);
    font-size: inherit;
    text-align: left;
  }

  .doctor-toggle:hover {
    background-color: color-mix(in srgb, var(--intent-error) 12%, var(--bg-primary));
  }

  .doctor-toggle-icon {
    font-size: 0.75em;
    flex-shrink: 0;
  }

  .doctor-results {
    list-style: none;
    margin: 0;
    padding: 0 var(--spacing-md, 12px) var(--spacing-xs, 4px);
  }

  .doctor-result {
    display: grid;
    grid-template-columns: 80px 1fr;
    gap: 4px 8px;
    padding: 2px 0;
    align-items: baseline;
  }

  .doctor-result--error .doctor-stage {
    color: var(--intent-error);
  }

  .doctor-result--warning .doctor-stage {
    color: var(--intent-warning);
  }

  .doctor-result--ok .doctor-stage {
    color: var(--intent-success);
  }

  .doctor-stage {
    font-weight: 600;
    font-size: 0.9em;
    font-family: monospace;
  }

  .doctor-message {
    color: var(--fg-primary);
  }

  .doctor-fix {
    grid-column: 2;
    color: var(--fg-secondary);
    font-style: italic;
  }

  /* Panels flow beside the terminal and wrap; each keeps a workable minimum width so two
     repositories side by side stay readable rather than squeezing each other out. */
  .widget-panels {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
    padding: 8px;
    align-content: flex-start;
    overflow: auto;
    max-height: 45%;
    flex-shrink: 0;
  }

  .widget-panels > :global(*) {
    flex: 1 1 320px;
    min-width: 280px;
    max-height: 100%;
  }

  /* The pages of this desktop's browser panels, over the terminal layer and under every other
     layer (an editor covers them as it covers the terminal). Takes no pointer itself. */
  .browser-layer {
    position: absolute;
    inset: 0;
    overflow: hidden;
    pointer-events: none;
    z-index: 1;
  }

  .browser-layer.has-modal {
    z-index: 6;
  }

  /* Parked: hidden, out of the way, but laid out at a real size, so a docked page still renders
     and answers an agent's snapshot or click. */
  .browser-slot {
    position: absolute;
    left: -10000px;
    top: 0;
    width: 1024px;
    height: 768px;
    display: flex;
    flex-direction: column;
    visibility: hidden;
    pointer-events: none;
  }

  .browser-slot:global([data-placement='pane']) {
    visibility: visible;
    pointer-events: auto;
  }

  .browser-slot:global([data-placement='modal']) {
    left: 4%;
    top: 6%;
    width: 92%;
    height: 88%;
    visibility: visible;
    pointer-events: auto;
    z-index: 1;
    box-shadow: 0 12px 48px rgba(0, 0, 0, 0.5);
    border-radius: 6px;
  }

  .browser-backdrop {
    position: absolute;
    inset: 0;
    background: rgba(0, 0, 0, 0.45);
    pointer-events: auto;
  }

</style>
