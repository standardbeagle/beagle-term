/**
 * Per-desktop overlay state.
 *
 * Each desktop owns one DesktopOverlayState instance containing all transient
 * UI overlay state: file editor, AI chat sessions, iframe.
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

import { tick } from 'svelte';
import { createAiChatSession, type AiChatInit, type AiChatSession } from './ai-chat.svelte';
import type { IframeRequestPayload } from '$lib/types';
import type { EditorFileIdentity } from '$lib/utils/editor-file';

export type PtyCommandType = 'shell' | 'claude' | 'pilot' | 'acp' | 'edit';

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
  // Input mode toggle (bash transpilation on/off)
  bashMode: boolean;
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
  // Viewer cached state (survives component remounts)
  viewerCache: ViewerCache | null;
  /**
   * Which opening of the viewer is current: bumped when it is opened on another file or owner,
   * or closed — never when the same file is merely pinned to its resolved path. A PLAIN field, not
   * state, because the question "is this save from the current opening?" is asked from a torn-down
   * viewer's cleanup, where state reads give the values from before the change.
   */
  viewerBinding: number;
  // Database browser overlay (/db command, a listing's "Database" action)
  database: DatabaseOverlayTarget | null;
  // Iframe overlay
  iframeState: IframeRequestPayload | null;
  // Terminal ref for focus management
  terminalRef: { focusInput: () => void; jumpToLive?: () => boolean } | undefined;
  /**
   * The ACTIVE chat of each kind — the one the overlay shows — or an idle placeholder session
   * when the desktop has none. Kept so the callers that only ever meant "the chat on screen"
   * (the background indicators, focus handling) did not have to learn about slots. Never
   * `open()` one of these: a chat is opened through {@link openChat}, which gives it a slot.
   */
  readonly claude: AiChatSession;
  readonly copilot: AiChatSession;
  readonly acp: AiChatSession;

  /** Every open chat of a kind, in the order they were opened. */
  chatsOf(kind: AgentChatKind): readonly AgentChatSlot[];
  /** The slot the overlay shows for a kind (the selected one, else the newest still open). */
  activeChat(kind: AgentChatKind): AgentChatSlot | null;
  activeChatId(kind: AgentChatKind): string | null;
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
    opts?: { ownerProcessId?: string | null; activate?: boolean }
  ): AgentChatSlot;
  /** Every open chat of every kind, kind by kind in {@link AGENT_CHAT_KINDS} order. */
  allChats(): readonly AgentChatSlot[];
  /**
   * Whether a kind's layer is on screen: it has an active chat and that chat is in the
   * foreground. The switcher lives inside the layer, so when this is false none of that kind's
   * chats is reachable from the overlay — {@link hiddenChats} lists them instead.
   */
  isKindShown(kind: AgentChatKind): boolean;
  /**
   * Every open chat the overlay cannot currently reach: all chats of a kind whose layer is hidden
   * (the active one was backgrounded, and its siblings went with the layer). Each needs a way
   * back — the background sidebar renders one card per entry. A backgrounded chat whose kind is
   * still shown is NOT listed: its tab in the switcher is the way back.
   */
  hiddenChats(): readonly AgentChatSlot[];
  /** True when any agent chat's layer is on screen (it owns the keyboard, not the terminal). */
  readonly anyChatShown: boolean;
  /**
   * Show this chat of its kind (brought to the foreground if it was backgrounded) and ask it to
   * take keyboard focus.
   */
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
   * retires them (by `restartOf`) once its own agent exists — `acp:created` / `copilot:created`,
   * or the CLI's init for /claude. A replacement that never starts (agent binary missing, bridge
   * down) therefore costs nothing; closing it is what finally discards the old conversation.
   */
  restartChat(kind: AgentChatKind, slotId: string, init: AiChatInit): Promise<void>;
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
  /** The desktop process the chat was opened from or restored against; null when unknown. */
  readonly ownerProcessId: string | null;
  /** True for the tick between a restart's close and its reopen. */
  readonly restarting: boolean;
}

export const AGENT_CHAT_KIND_NAME: Record<AgentChatKind, string> = {
  acp: 'ACP', copilot: 'Copilot', claude: 'Claude'
};

/**
 * A chat's short label: its position among its kind's chats plus its prompt, or failing that the
 * agent command (/acp) or model (/copilot), or the kind. Shared by the overlay's switcher tabs and
 * the background cards so a chat is called the same thing in both places.
 */
export function agentChatLabel(slot: AgentChatSlot, index: number): string {
  const init: Record<string, unknown> = slot.session.init ?? {};
  const prompt = typeof init.initialPrompt === 'string' ? init.initialPrompt.trim() : '';
  const named = slot.kind === 'acp' ? init.command : slot.kind === 'copilot' ? init.model : undefined;
  const base = prompt
    ? (prompt.length > 24 ? prompt.slice(0, 24) + '…' : prompt)
    : typeof named === 'string' && named ? named : AGENT_CHAT_KIND_NAME[slot.kind];
  return `${index + 1} · ${base}`;
}

/** The store's own view of a slot: `restarting` is writable here only. */
interface InternalSlot extends AgentChatSlot {
  restarting: boolean;
}

/**
 * Create a fresh per-desktop overlay state.
 *
 * Each mutable field is backed by a `$state` signal exposed via getter/setter,
 * ensuring reactivity without depending on Svelte's Map proxy deep-wrapping behaviour.
 *
 * @param onBackground - Called when an AI session is backgrounded (e.g. to show the BG sidebar).
 */
export function createDesktopOverlayState(onBackground?: () => void): DesktopOverlayState {
  let _bashMode = $state(true);
  let _editingFilePath = $state<string | null>(null);
  let _editorOwnerProcessId = $state<string | null>(null);
  let _editorContent = $state<string | null>(null);
  let _editorDirty = $state(false);
  let _editorIdentity = $state<EditorFileIdentity | null>(null);
  let _editorGeneration = $state(0);
  let _editorJump = $state<{ line: number; column?: number; seq: number } | null>(null);
  let _viewerFilePath = $state<string | null>(null);
  let _viewerOwnerProcessId = $state<string | null>(null);
  let _viewerCache = $state<ViewerCache | null>(null);
  let viewerBinding = 0;
  let _database = $state<DatabaseOverlayTarget | null>(null);
  let _iframeState = $state<IframeRequestPayload | null>(null);
  let _terminalRef = $state<{ focusInput: () => void; jumpToLive?: () => boolean } | undefined>(undefined);

  // Idle stand-ins for "the active chat of this kind" when there is none. Never opened.
  const placeholders: Record<AgentChatKind, AiChatSession> = {
    acp: createAiChatSession('Starting...', onBackground),
    copilot: createAiChatSession('Starting...', onBackground),
    claude: createAiChatSession('Starting...', onBackground)
  };

  // `$state.raw`, replaced rather than mutated: a deep `$state` proxy would wrap each session
  // object, whose fields are accessors over their own signals.
  let _slots = $state.raw<Record<AgentChatKind, InternalSlot[]>>({ acp: [], copilot: [], claude: [] });
  let _activeIds = $state.raw<Record<AgentChatKind, string | null>>({ acp: null, copilot: null, claude: null });

  function createSlot(kind: AgentChatKind, ownerProcessId: string | null): InternalSlot {
    const session = createAiChatSession('Starting...', onBackground);
    let restarting = $state(false);
    return {
      id: crypto.randomUUID(),
      kind,
      session,
      ownerProcessId,
      get restarting() { return restarting; },
      set restarting(v) { restarting = v; }
    };
  }

  /** A slot is open while its session is, or while it is between a restart's close and open. */
  function isOpen(slot: InternalSlot): boolean {
    return slot.session.active || slot.restarting;
  }

  function setSlots(kind: AgentChatKind, next: InternalSlot[]) {
    _slots = { ..._slots, [kind]: next };
  }

  function setActiveId(kind: AgentChatKind, id: string | null) {
    _activeIds = { ..._activeIds, [kind]: id };
  }

  function chatsOf(kind: AgentChatKind): readonly AgentChatSlot[] {
    // A session closed directly (the background indicators' ×) leaves its slot behind until the
    // next open prunes it; it is not a chat any more, so it is not listed.
    return _slots[kind].filter(isOpen);
  }

  function activeChat(kind: AgentChatKind): AgentChatSlot | null {
    const open = _slots[kind].filter(isOpen);
    return open.find((s) => s.id === _activeIds[kind]) ?? open.at(-1) ?? null;
  }

  function findSlot(kind: AgentChatKind, slotId: string): InternalSlot | undefined {
    return _slots[kind].find((s) => s.id === slotId);
  }

  function findChat(kind: AgentChatKind, sessionId: string): AgentChatSlot | undefined {
    return _slots[kind].filter(isOpen).find((s) =>
      s.session.sessionId === sessionId ||
      s.session.init?.attachSessionId === sessionId ||
      s.session.init?.attachProcessId === sessionId);
  }

  function openChat(
    kind: AgentChatKind, init: AiChatInit,
    opts: { ownerProcessId?: string | null; activate?: boolean } = {}
  ): AgentChatSlot {
    const slot = createSlot(kind, opts.ownerProcessId ?? null);
    slot.session.open(init);
    setSlots(kind, [..._slots[kind].filter(isOpen), slot]);
    if (opts.activate !== false || activeChat(kind) === slot) setActiveId(kind, slot.id);
    return slot;
  }

  function allChats(): readonly AgentChatSlot[] {
    return AGENT_CHAT_KINDS.flatMap((kind) => chatsOf(kind));
  }

  function isKindShown(kind: AgentChatKind): boolean {
    return activeChat(kind)?.session.isForeground ?? false;
  }

  function hiddenChats(): readonly AgentChatSlot[] {
    return AGENT_CHAT_KINDS.flatMap((kind) => (isKindShown(kind) ? [] : chatsOf(kind)));
  }

  function selectChat(kind: AgentChatKind, slotId: string): void {
    const slot = findSlot(kind, slotId);
    if (!slot || !isOpen(slot)) return;
    setActiveId(kind, slotId);
    if (slot.session.backgrounded) slot.session.foreground();
    slot.session.requestFocus();
  }

  function closeChat(kind: AgentChatKind, slotId: string): void {
    const slot = findSlot(kind, slotId);
    if (!slot) return;
    slot.restarting = false;
    slot.session.close();
    setSlots(kind, _slots[kind].filter((s) => s !== slot && isOpen(s)));
    if (_activeIds[kind] === slotId) setActiveId(kind, _slots[kind].at(-1)?.id ?? null);
  }

  async function restartChat(kind: AgentChatKind, slotId: string, init: AiChatInit): Promise<void> {
    const slot = findSlot(kind, slotId);
    if (!slot) return;
    // Read before close() clears it: the session this restart replaces. The reopened chat is
    // told (`restartOf`) so it can retire the old conversation once the new one is running,
    // instead of the old chat's teardown discarding it up front — the stored transcript is the
    // only copy until the replacement is known to have started.
    const replaced = slot.session.sessionId;
    slot.restarting = true;
    slot.session.close();
    await tick();
    // Closed for good while the restart waited: leave it closed.
    if (!slot.restarting || !_slots[kind].includes(slot)) return;
    slot.session.open(replaced ? { ...init, restartOf: replaced } : init);
    slot.restarting = false;
  }

  function closeAllChats(): void {
    for (const kind of AGENT_CHAT_KINDS) {
      for (const slot of _slots[kind]) {
        slot.restarting = false;
        if (slot.session.active) slot.session.close();
      }
      setSlots(kind, []);
      setActiveId(kind, null);
    }
  }

  function releaseChats(): void {
    for (const kind of AGENT_CHAT_KINDS) {
      for (const slot of _slots[kind]) slot.restarting = false;
      if (_slots[kind].length > 0) setSlots(kind, []);
      if (_activeIds[kind] !== null) setActiveId(kind, null);
    }
  }

  return {
    get bashMode() { return _bashMode; },
    set bashMode(v) { _bashMode = v; },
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
    get viewerCache() { return _viewerCache; },
    set viewerCache(v) { _viewerCache = v; },
    get viewerBinding() { return viewerBinding; },
    set viewerBinding(v) { viewerBinding = v; },
    get database() { return _database; },
    set database(v) { _database = v; },
    get iframeState() { return _iframeState; },
    set iframeState(v) { _iframeState = v; },
    get terminalRef() { return _terminalRef; },
    set terminalRef(v) { _terminalRef = v; },
    get claude() { return activeChat('claude')?.session ?? placeholders.claude; },
    get copilot() { return activeChat('copilot')?.session ?? placeholders.copilot; },
    get acp() { return activeChat('acp')?.session ?? placeholders.acp; },
    chatsOf,
    allChats,
    isKindShown,
    hiddenChats,
    get anyChatShown() { return AGENT_CHAT_KINDS.some(isKindShown); },
    activeChat,
    activeChatId: (kind) => activeChat(kind)?.id ?? null,
    findChat,
    openChat,
    selectChat,
    closeChat,
    restartChat,
    closeAllChats,
    releaseChats
  };
}
