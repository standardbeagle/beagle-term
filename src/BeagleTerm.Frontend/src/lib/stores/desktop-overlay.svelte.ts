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

import { createAiChatSession, type AiChatSession } from './ai-chat.svelte';
import type { IframeRequestPayload } from '$lib/types';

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
}

export interface DesktopOverlayState {
  // Input mode toggle (bash transpilation on/off)
  bashMode: boolean;
  // File editor overlay
  editingFilePath: string | null;
  // File editor unsaved buffer (survives desktop switches)
  editorContent: string | null;
  editorDirty: boolean;
  // File viewer overlay (/view command)
  viewerFilePath: string | null;
  // Viewer cached state (survives component remounts)
  viewerCache: ViewerCache | null;
  // Iframe overlay
  iframeState: IframeRequestPayload | null;
  // Terminal ref for focus management
  terminalRef: { focusInput: () => void } | undefined;
  // AI chat overlays (read-only: mutated via their own methods)
  readonly claude: AiChatSession;
  readonly copilot: AiChatSession;
  readonly acp: AiChatSession;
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
  let _editorContent = $state<string | null>(null);
  let _editorDirty = $state(false);
  let _viewerFilePath = $state<string | null>(null);
  let _viewerCache = $state<ViewerCache | null>(null);
  let _iframeState = $state<IframeRequestPayload | null>(null);
  let _terminalRef = $state<{ focusInput: () => void } | undefined>(undefined);

  const claude = createAiChatSession('Starting...', onBackground);
  const copilot = createAiChatSession('Starting...', onBackground);
  const acp = createAiChatSession('Starting...', onBackground);

  return {
    get bashMode() { return _bashMode; },
    set bashMode(v) { _bashMode = v; },
    get editingFilePath() { return _editingFilePath; },
    set editingFilePath(v) { _editingFilePath = v; },
    get editorContent() { return _editorContent; },
    set editorContent(v) { _editorContent = v; },
    get editorDirty() { return _editorDirty; },
    set editorDirty(v) { _editorDirty = v; },
    get viewerFilePath() { return _viewerFilePath; },
    set viewerFilePath(v) { _viewerFilePath = v; },
    get viewerCache() { return _viewerCache; },
    set viewerCache(v) { _viewerCache = v; },
    get iframeState() { return _iframeState; },
    set iframeState(v) { _iframeState = v; },
    get terminalRef() { return _terminalRef; },
    set terminalRef(v) { _terminalRef = v; },
    get claude() { return claude; },
    get copilot() { return copilot; },
    get acp() { return acp; },
  };
}
