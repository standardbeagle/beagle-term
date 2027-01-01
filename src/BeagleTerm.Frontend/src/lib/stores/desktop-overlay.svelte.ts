/**
 * Per-desktop overlay state.
 *
 * Each desktop owns one DesktopOverlayState instance containing all transient
 * UI overlay state: file editor, AI chat sessions.
 *
 * PTY sessions are now rendered inline in the execution list (InlinePtyTerminal),
 * so PTY overlay state has been removed.
 *
 * All mutable fields are backed by `$state` signals (getter/setter pattern, same
 * as AiChatSession) so that mutations are reactive regardless of how the Map
 * proxy handles nested object values.
 *
 * Managed by the OverlayManager (overlay-manager.svelte.ts) which owns the
 * Map<desktopId, DesktopOverlayState> and provides it via Svelte context.
 */

import { focusMovedSince } from '$lib/utils/center-focus';
import { tick } from 'svelte';
import { createAiChatSession, type AiChatInit, type AiChatSession } from './ai-chat.svelte';
import { agentProcesses } from './agent-processes.svelte';
import type { EditorFileIdentity } from '$lib/utils/editor-file';
import type { SourceKind } from '$lib/types/desktop';

export type PtyCommandType = 'shell' | 'claude' | 'acp' | 'edit';

/** Cached state for the file viewer overlay, keyed by filePath. */
export interface ViewerCache {
  /** Resolved viewer kind (e.g. 'tree', 'iframe'). */
  resolvedViewer: string | null;
  /** Iframe URL for iframe-type viewers. */
  iframeUrl: string;
  /** Raw file content (for tree viewer). */
  content: string;
  /** Search filter term. */
  searchTerm: string;
  /** Scroll position of the viewer content area. */
  scrollTop: number;
  /** Set of expanded tree node paths. */
  expandedPaths: Set<string>;
  /**
   * The backend's loopback URL for the file (`view:info`'s `fileUrl`), kept for viewers that load
   * the file's neighbours from the same server — a Markdown document's relative images.
   */
  fileUrl?: string;
  /** Markdown viewer: showing the raw source rather than the rendered document. */
  markdownRaw?: boolean;
  /** Whether `content` is a prefix of the file, and the file's real size in bytes. */
  truncated?: boolean;
  totalSize?: number;
  /** The host's MIME type for the file (`view:info`), shown by the no-preview panel. */
  mimeType?: string;
}

/**
 * What an open database browser is bound to: a file on the host of one session.
 *
 * The durable half of the binding is `ownerProcessId`, as for widget panels: a session-manager id
 * is minted per connect, while the desktop process's `sessionManagerId` is re-pointed when its
 * session reconnects. The browser resolves the current id through the owner at every request
 * (`databaseSessionResolver`); `sessionManagerId` is only the id captured at open, the fallback
 * when no owner process can be found.
 */
export interface DatabaseOverlayTarget {
  /** Absolute path on that session's host. */
  path: string;
  /** The session-manager id captured at open; null routes to the GUI's local session. */
  sessionManagerId: string | null;
  /** The desktop process whose session this browses; null when none could be identified. */
  ownerProcessId: string | null;
  /** The desktop the overlay belongs to, to find the owner process first where it lives. */
  desktopId: string | null;
}

export interface DesktopOverlayState {
  // File editor overlay
  editingFilePath: string | null;
  editorOwnerProcessId: string | null;
  // File editor unsaved buffer (survives desktop switches)
  editorContent: string | null;
  editorDirty: boolean;
  // The file the editor is bound to (absolute path, host, baseline version, encoding), pinned on
  // first read so a later cwd change, reconnect or restart cannot retarget the save.
  editorIdentity: EditorFileIdentity | null;
  // Bumped to remount the editor on the same (owner, path) key — a clean relative reopen.
  editorGeneration: number;
  /**
   * Where the editor should put the cursor: set by an open that names a line (a code search hit,
   * a summary's entry point), consumed by the editor. `seq` makes a second jump to the same line
   * a new request. Not persisted — a reload reopens the file, not the jump.
   */
  editorJump: { line: number; column?: number; seq: number } | null;
  // File viewer overlay (/view command)
  viewerFilePath: string | null;
  // The desktop process the viewer was opened from: its durable owner, resolved to a session at use
  viewerOwnerProcessId: string | null;
  /**
   * The host the viewer's file is on (the owner's host when it opened, or the folder's it was opened
   * from). What it reads through when the owner is gone — never this machine for a remote file.
   * Null: this machine, or not known. In memory: a reload re-derives it from the owner.
   */
  viewerHost: ViewerHost | null;
  // Viewer cached state (survives component remounts)
  viewerCache: ViewerCache | null;
  /**
   * Which opening of the viewer is current: bumped when it is opened on another file or owner,
   * or closed — never when the same file is merely pinned to its resolved path. A PLAIN field, not
   * state, because the question "is this save from the current opening?" is asked from a torn-down
   * viewer's cleanup, where state reads give the values from before the change.
   */
  viewerBinding: number;
  /**
   * Where closing the viewer goes back to: the folders (or documents) a file was opened FROM inside
   * the viewer, most recent last. A file opened from a viewer's folder view replaces the folder in
   * the same viewer, so without this closing the file closed the folder too. A plain field: nothing
   * renders from it, and it is not persisted (a reload restores the viewer's current file).
   */
  viewerBack: ViewerReturn[];
  /**
   * The viewer to reopen when the editor closes: set when the editor was opened from inside the
   * viewer (a folder view's Edit, or the viewer's own Edit button on a file opened from a folder),
   * so closing the editor goes back to that folder instead of to the terminal. Null otherwise.
   */
  editorReturnsTo: ViewerReturn[] | null;
  // Database browser overlay (/db command, a listing's "Database" action)
  database: DatabaseOverlayTarget | null;
  // Terminal ref for focus management
  terminalRef: { focusInput: () => void; goToCommandInput?: () => void; jumpToLive?: () => boolean; openLiveList?: () => boolean; movePaneFocusToward?: (arrowKey: string) => boolean; toggleZoom?: () => boolean; frontTerminal?: () => string | null; openMoveMenu?: (executionId?: string) => boolean } | undefined;
  /** Every open chat of a kind, in the order they were opened. */
  chatsOf(kind: AgentChatKind): readonly AgentChatSlot[];
  /**
   * The open chat of a kind bound to — or being reattached to — `sessionId` (the session id for
   * /acp and /copilot, the process id for /claude).
   */
  findChat(kind: AgentChatKind, sessionId: string): AgentChatSlot | undefined;
  /**
   * Open a chat in a NEW slot. An existing chat of the same kind is never replaced: `open()` on
   * a live session resets it, which orphaned its agent — still running, nothing bound to it.
   * `activate: false` adds it behind the current one (restore does this for every survivor but
   * the first).
   */
  openChat(
    kind: AgentChatKind, init: AiChatInit,
    opts?: { ownerProcessId?: string | null; processId?: string | null }
  ): AgentChatSlot;
  /** The open chat an `agent` desktop process presents. */
  chatForProcess(processId: string): AgentChatSlot | undefined;
  /** Links a slot to the `agent` process that presents it (the overlay manager does this). */
  setChatProcess(slotId: string, processId: string): void;
  /**
   * What the store tells the desktop about its chats' processes. Set once by the overlay manager,
   * which knows the desktop: `select` brings a chat's process to the front, `closed` removes the
   * process of a chat that ended.
   */
  processHooks: { select(processId: string): void; closed(processId: string): void } | null;
  /** Every open chat of every kind, kind by kind in {@link AGENT_CHAT_KINDS} order. */
  allChats(): readonly AgentChatSlot[];
  /** Whether a chat is on screen: some pane hosts its process (agent-processes). */
  isChatShown(slotId: string): boolean;
  /** True when any agent chat is on screen (it owns the keyboard, not the terminal). */
  readonly anyChatShown: boolean;
  /** Bring this chat's process to the front of its desktop and ask the chat to take focus. */
  selectChat(kind: AgentChatKind, slotId: string): void;
  /**
   * End one chat — its session's `close()` is what makes its component send `*:close` on
   * teardown — and drop its slot. Siblings are untouched.
   */
  closeChat(kind: AgentChatKind, slotId: string): void;
  /**
   * Restart a chat in place: close it, let the component unmount, then open the same slot with
   * `init` plus `restartOf` — the session id the closed chat was bound to, when it had one. The
   * tick between is load-bearing — close and open in one turn would leave the same component
   * mounted with a session it never set up.
   *
   * The closing teardown discards nothing, for all three providers: the stored transcript and
   * the desktop record of the chat being replaced survive the restart, and the reopened chat
   * retires them (by `restartOf`) once its own agent exists — `acp:created`, or the CLI's init
   * for /claude. An agent that refused to go on with the old conversation retires nothing: that
   * chat stays the only copy until the user closes it. A replacement that never starts (agent binary missing, bridge
   * down) therefore costs nothing; closing it is what finally discards the old conversation.
   *
   * What the user has typed stays. `quiet`: nobody pressed Restart. The same chat is only read again from its host, so the
   * keyboard stays where it is. `from`: where the keyboard was when the user asked; if they have gone elsewhere since, it
   * stays there too.
   */
  restartChat(kind: AgentChatKind, slotId: string, init: AiChatInit, how?: { quiet?: boolean; from?: Element | null }): Promise<void>;
  /** Close every chat of every kind (the desktop is gone). */
  closeAllChats(): void;
  /**
   * Drop every chat slot WITHOUT closing its session (the desktop was detached). The chats'
   * components are unmounted with the tab and their agents keep running in the daemon; what the
   * slots hold is a listener-less copy that missed everything since. Reattach reopens each chat
   * through restore, which re-attaches and replays the journal, so nothing is lost. Calling
   * `close()` here would be the kill detach exists to avoid.
   */
  releaseChats(): void;
}

/**
 * `copilot` is LEGACY and read-only: a Copilot SDK chat recorded before BeagleTerm dropped the SDK,
 * reopened over the transcript its host kept (LegacyCopilotChat). Nothing opens a new one — Copilot
 * CLI runs as the ACP agent `copilot` (`/acp copilot`).
 */
export type AgentChatKind = 'acp' | 'copilot' | 'claude';
export const AGENT_CHAT_KINDS: readonly AgentChatKind[] = ['acp', 'copilot', 'claude'];

/**
 * One agent chat on a desktop. `id` is minted when the slot is created and never changes — it is
 * what the view keys on, so binding the session (`*:created`) does not remount the chat. The
 * session id lives on `session.sessionId` once bound; {@link DesktopOverlayState.findChat} looks
 * a chat up by it.
 */
export interface AgentChatSlot {
  readonly id: string;
  readonly kind: AgentChatKind;
  readonly session: AiChatSession;
  /**
   * The desktop process the chat was opened from or restored against; null when unknown. Its
   * session is what the chat's agent runs on, and restore's attribution is by it.
   */
  readonly ownerProcessId: string | null;
  /** The `agent` desktop process that presents this chat; null until the manager links one. */
  readonly processId: string | null;
  /** True for the tick between a restart's close and its reopen. */
  readonly restarting: boolean;
}

export const AGENT_CHAT_KIND_NAME: Record<AgentChatKind, string> = {
  acp: 'ACP', copilot: 'Copilot', claude: 'Claude'
};

/**
 * A chat's short label: its position among its kind's chats plus its prompt, or failing that the
 * agent command (/acp), or the kind. It names the chat's agent process (its
 * tab and dock card) and the live shelf's stub, so a chat is called the same thing everywhere.
 */
export function agentChatLabel(slot: AgentChatSlot, index: number): string {
  const init: Record<string, unknown> = slot.session.init ?? {};
  const prompt = typeof init.initialPrompt === 'string' ? init.initialPrompt.trim() : '';
  const named = slot.kind === 'acp' ? init.command : undefined;
  const base = prompt
    ? (prompt.length > 24 ? prompt.slice(0, 24) + '…' : prompt)
    : typeof named === 'string' && named ? named : AGENT_CHAT_KIND_NAME[slot.kind];
  return `${index + 1} · ${base}`;
}

/** The store's own view of a slot: `restarting` is writable here only. */
interface InternalSlot extends AgentChatSlot {
  restarting: boolean;
  processId: string | null;
}

/**
 * Create a fresh per-desktop overlay state.
 *
 * Each mutable field is backed by a `$state` signal exposed via getter/setter,
 * ensuring reactivity without depending on Svelte's Map proxy deep-wrapping behaviour.
 *
 * @param onBackground - Called when an AI session is backgrounded (e.g. to show the BG sidebar).
 */
/** A viewer to go back to: the file or folder it showed, and through which process. */
export interface ViewerReturn { path: string; ownerProcessId: string | null; host?: ViewerHost | null }

/** A viewer's host: a recorded process source (`DesktopProcess.viewerHost`). */
export type ViewerHost = { kind: SourceKind; uri: string };

export function createDesktopOverlayState(onBackground?: () => void): DesktopOverlayState {
  let _editingFilePath = $state<string | null>(null);
  let _editorOwnerProcessId = $state<string | null>(null);
  let _editorContent = $state<string | null>(null);
  let _editorDirty = $state(false);
  let _editorIdentity = $state<EditorFileIdentity | null>(null);
  let _editorGeneration = $state(0);
  let _editorJump = $state<{ line: number; column?: number; seq: number } | null>(null);
  let _viewerFilePath = $state<string | null>(null);
  let _viewerOwnerProcessId = $state<string | null>(null);
  let _viewerHost = $state<ViewerHost | null>(null);
  let _viewerCache = $state<ViewerCache | null>(null);
  let viewerBinding = 0;
  let viewerBack: ViewerReturn[] = [];
  let editorReturnsTo: ViewerReturn[] | null = null;
  let _database = $state<DatabaseOverlayTarget | null>(null);
  let _terminalRef = $state<{ focusInput: () => void; goToCommandInput?: () => void; jumpToLive?: () => boolean; openLiveList?: () => boolean; movePaneFocusToward?: (arrowKey: string) => boolean; toggleZoom?: () => boolean; frontTerminal?: () => string | null; openMoveMenu?: (executionId?: string) => boolean } | undefined>(undefined);

  // `$state.raw`, replaced rather than mutated: a deep `$state` proxy would wrap each session
  // object, whose fields are accessors over their own signals.
  let _slots = $state.raw<Record<AgentChatKind, InternalSlot[]>>({ acp: [], copilot: [], claude: [] });
  let processHooks: DesktopOverlayState['processHooks'] = null;

  function createSlot(kind: AgentChatKind, ownerProcessId: string | null, processId: string | null): InternalSlot {
    const session = createAiChatSession('Starting...', onBackground);
    let restarting = $state(false);
    let _processId = $state<string | null>(processId);
    return {
      id: crypto.randomUUID(),
      kind,
      session,
      ownerProcessId,
      get restarting() { return restarting; },
      set restarting(v) { restarting = v; },
      get processId() { return _processId; },
      set processId(v) { _processId = v; }
    };
  }

  /** A slot is open while its session is, or while it is between a restart's close and open. */
  function isOpen(slot: InternalSlot): boolean {
    return slot.session.active || slot.restarting;
  }

  function setSlots(kind: AgentChatKind, next: InternalSlot[]) {
    _slots = { ..._slots, [kind]: next };
  }

  function chatsOf(kind: AgentChatKind): readonly AgentChatSlot[] {
    // A session closed directly (the background indicators' ×) leaves its slot behind until the
    // next open prunes it; it is not a chat any more, so it is not listed.
    return _slots[kind].filter(isOpen);
  }

  function findSlot(kind: AgentChatKind, slotId: string): InternalSlot | undefined {
    return _slots[kind].find((s) => s.id === slotId);
  }

  function findAnySlot(slotId: string): InternalSlot | undefined {
    for (const kind of AGENT_CHAT_KINDS) {
      const slot = findSlot(kind, slotId);
      if (slot) return slot;
    }
    return undefined;
  }

  function findChat(kind: AgentChatKind, sessionId: string): AgentChatSlot | undefined {
    return _slots[kind].filter(isOpen).find((s) =>
      s.session.sessionId === sessionId ||
      s.session.init?.attachSessionId === sessionId ||
      s.session.init?.attachProcessId === sessionId);
  }

  function openChat(
    kind: AgentChatKind, init: AiChatInit,
    opts: { ownerProcessId?: string | null; processId?: string | null } = {}
  ): AgentChatSlot {
    const slot = createSlot(kind, opts.ownerProcessId ?? null, opts.processId ?? null);
    slot.session.open(init);
    setSlots(kind, [..._slots[kind].filter(isOpen), slot]);
    return slot;
  }

  function chatForProcess(processId: string): AgentChatSlot | undefined {
    return allChats().find((s) => s.processId === processId);
  }

  function setChatProcess(slotId: string, processId: string): void {
    const slot = findAnySlot(slotId);
    if (slot) slot.processId = processId;
  }

  function isChatShown(slotId: string): boolean {
    const slot = findAnySlot(slotId);
    return !!slot && isOpen(slot) && agentProcesses.isHosted(slot.processId);
  }

  function allChats(): readonly AgentChatSlot[] {
    return AGENT_CHAT_KINDS.flatMap((kind) => chatsOf(kind));
  }

  function selectChat(kind: AgentChatKind, slotId: string): void {
    const slot = findSlot(kind, slotId);
    if (!slot || !isOpen(slot)) return;
    if (slot.processId) processHooks?.select(slot.processId);
    slot.session.requestFocus();
  }

  function closeChat(kind: AgentChatKind, slotId: string): void {
    const slot = findSlot(kind, slotId);
    if (!slot) return;
    slot.restarting = false;
    slot.session.close();
    setSlots(kind, _slots[kind].filter((s) => s !== slot && isOpen(s)));
    // The chat was what its process showed; the process goes with it.
    const processId = slot.processId;
    slot.processId = null;
    if (processId) processHooks?.closed(processId);
  }

  /** What a chat was opened with that says what it is, without how its process was once started or found. */
  function withoutItsStart(init: AiChatInit | null): AiChatInit {
    const {
      initialPrompt: _prompt, restartOf: _restartOf, continueOf: _continueOf, resumeArgv: _argv, resumeSessionId: _resume,
      fromList: _fromList, replacesUnused: _replacesUnused,
      recovered: _recovered, attachProcessId: _attach, ...about
    } = init ?? {};
    return about;
  }

  async function restartChat(kind: AgentChatKind, slotId: string, init: AiChatInit, how: { quiet?: boolean; from?: Element | null } = {}): Promise<void> {
    const slot = findSlot(kind, slotId);
    if (!slot) return;
    // Read before close() clears it: the session this restart replaces. The reopened chat is
    // told (`restartOf`) so it can retire the old conversation once the new one is running,
    // instead of the old chat's teardown discarding it up front — the stored transcript is the
    // only copy until the replacement is known to have started.
    const replaced = slot.session.sessionId;
    const typed = slot.session.inputValue;
    const opened = how.quiet ? Object.entries(slot.session.openFolds).filter(([, open]) => open).map(([turn]) => turn) : [];
    const about = how.quiet ? withoutItsStart(slot.session.init) : {};
    const { attachments } = slot.session;
    // Asked now: closing the chat takes away what the keyboard was on.
    const went = how.from != null && focusMovedSince(how.from, document.activeElement, how.from.closest('.chat-slot'));
    slot.restarting = true;
    // Not only a quiet one: an agent cut off by an upgrade, or a resting thread, restarts without the user asking for it.
    attachments.kept = true;
    slot.session.close();
    await tick();
    // Closed for good while the restart waited: leave it closed.
    if (!slot.restarting || !_slots[kind].includes(slot)) {
      attachments.kept = false;
      attachments.clear();
      return;
    }
    slot.session.open({ ...about, ...init, ...(replaced ? { restartOf: replaced } : {}) });
    attachments.kept = false;
    slot.restarting = false;
    if (typed) slot.session.inputValue = typed;
    for (const turn of opened) slot.session.toggleFold(turn);
    // The user pressed Restart in this chat: the restarted one has the keyboard.
    if (!how.quiet && !went) slot.session.requestFocus();
  }

  function closeAllChats(): void {
    for (const kind of AGENT_CHAT_KINDS) {
      for (const slot of _slots[kind]) {
        slot.restarting = false;
        if (slot.session.active) slot.session.close();
      }
      setSlots(kind, []);
    }
  }

  function releaseChats(): void {
    for (const kind of AGENT_CHAT_KINDS) {
      for (const slot of _slots[kind]) slot.restarting = false;
      if (_slots[kind].length > 0) setSlots(kind, []);
    }
  }

  return {
    get editingFilePath() { return _editingFilePath; },
    set editingFilePath(v) { _editingFilePath = v; },
    get editorOwnerProcessId() { return _editorOwnerProcessId; },
    set editorOwnerProcessId(v) { _editorOwnerProcessId = v; },
    get editorContent() { return _editorContent; },
    set editorContent(v) { _editorContent = v; },
    get editorDirty() { return _editorDirty; },
    set editorDirty(v) { _editorDirty = v; },
    get editorIdentity() { return _editorIdentity; },
    set editorIdentity(v) { _editorIdentity = v; },
    get editorGeneration() { return _editorGeneration; },
    set editorGeneration(v) { _editorGeneration = v; },
    get editorJump() { return _editorJump; },
    set editorJump(v) { _editorJump = v; },
    get viewerFilePath() { return _viewerFilePath; },
    set viewerFilePath(v) { _viewerFilePath = v; },
    get viewerOwnerProcessId() { return _viewerOwnerProcessId; },
    set viewerOwnerProcessId(v) { _viewerOwnerProcessId = v; },
    get viewerHost() { return _viewerHost; },
    set viewerHost(v) { _viewerHost = v; },
    get viewerCache() { return _viewerCache; },
    set viewerCache(v) { _viewerCache = v; },
    get viewerBinding() { return viewerBinding; },
    set viewerBinding(v) { viewerBinding = v; },
    get viewerBack() { return viewerBack; },
    set viewerBack(v) { viewerBack = v; },
    get editorReturnsTo() { return editorReturnsTo; },
    set editorReturnsTo(v) { editorReturnsTo = v; },
    get database() { return _database; },
    set database(v) { _database = v; },
    get terminalRef() { return _terminalRef; },
    set terminalRef(v) { _terminalRef = v; },
    chatsOf,
    allChats,
    isChatShown,
    get anyChatShown() { return allChats().some((s) => agentProcesses.isHosted(s.processId)); },
    get processHooks() { return processHooks; },
    set processHooks(v) { processHooks = v; },
    findChat,
    openChat,
    chatForProcess,
    setChatProcess,
    selectChat,
    closeChat,
    restartChat,
    closeAllChats,
    releaseChats
  };
}
