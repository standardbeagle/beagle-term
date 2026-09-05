/**
 * Overlay manager — owns per-desktop overlay state and provides it via Svelte context.
 *
 * Replaces the inline overlayStates Map + prop-drilling in App.svelte.
 * OverlayStack and its children read overlay state from context instead of props.
 */

import { getContext, setContext, tick } from 'svelte';
import { createDesktopOverlayState, type DesktopOverlayState } from './desktop-overlay.svelte';
import { desktopStore } from './desktop.svelte';
import { send } from './messages';
import type { AiChatSession } from './ai-chat.svelte';

/**
 * Drafts above this size are not persisted — the layout database is for bindings, not bulk
 * content, and a runaway buffer must not turn every keystroke's debounce into a MB-scale write.
 * The overlay itself still restores; only the oversized draft is lost, as it was before.
 */
const MAX_PERSISTED_DRAFT_CHARS = 1_000_000;

/** How long the editor buffer stays only in memory before the draft is persisted. */
const DRAFT_PERSIST_DEBOUNCE_MS = 1000;

const OVERLAY_MANAGER_KEY = 'overlay-manager';

type PtyCommandType = 'shell' | 'claude' | 'pilot' | 'acp' | 'edit';

export interface PtyRequestEvent {
  type: PtyCommandType;
  command?: string;
  args: string[];
  initialPrompt?: string;
  label?: string;
  host?: string;
  psSessionId?: string;
  sessionManagerId?: string;
}

/** Null session used when no desktop is active (brief initialization window). */
const nullAiChatSession: AiChatSession = {
  active: false, backgrounded: false, status: '', lastResponse: '',
  init: null, isForeground: false,
  messages: [], sessionId: null, correlationId: '', inputValue: '',
  isConnected: false, isProcessing: false, initialPromptSent: false,
  scrollTop: 0, totalCost: 0,
  pendingPermission: null, pendingQuestion: null, pendingInputRequest: null,
  bridgeFailure: null,
  open: () => {}, close: () => {}, background: () => {}, foreground: () => {},
  // Epoch 0, not "now": this stand-in exists only while no desktop is active, and dating it to
  // the present would claim an agent had just produced something. Nothing reads it before a real
  // session replaces it, and a stale-looking clock is the safer of the two lies.
  lastActivityAt: 0,
  updateStatus: () => {}, noteActivity: () => {}, sessionCreated: () => {}, isOurReply: () => false,
  renewCorrelationId: () => '', closing: false
};

export interface OverlayManager {
  /** Get overlay state for a desktop, creating if needed. */
  getOrCreateOverlay(desktopId: string): DesktopOverlayState;

  /** The active desktop's overlay state (reactive). */
  readonly activeOverlay: DesktopOverlayState | null;

  /** Access the null AI session placeholder. */
  readonly nullAiChatSession: AiChatSession;

  /** Direct access to the overlayStates map (for iframe routing). */
  readonly overlayStates: Map<string, DesktopOverlayState>;

  /** Handle a PTY request event from the terminal. */
  handlePtyRequest(overlay: DesktopOverlayState, event: PtyRequestEvent): void;

  /** Close the editor overlay. */
  closeEditor(overlay: DesktopOverlayState): void;

  /** Close the viewer overlay. */
  closeViewer(overlay: DesktopOverlayState): void;

  /** Open the file editor for a file path; a restored draft becomes the unsaved buffer. */
  openEditor(overlay: DesktopOverlayState, filePath: string, opts?: { draft?: string }): void;

  /** Open a viewer for a file path. */
  openViewer(overlay: DesktopOverlayState, filePath: string): void;

  /** Release an iframe overlay. */
  releaseIframe(overlay: DesktopOverlayState): void;

  /** Handle editor buffer changes. */
  updateEditorBuffer(overlay: DesktopOverlayState, content: string, dirty: boolean): void;
}

/**
 * Which overlay states belong to a desktop that no longer exists in any form.
 *
 * A desktop id disappears from the attached list for two opposite reasons: it was shut down
 * (forget it, and end its chats) or it was detached (keep everything — it is on the reconnect
 * list and its agents are still running). Only an id in neither list is gone.
 */
export function overlaysToClose(
  overlayIds: Iterable<string>,
  attached: readonly { id: string }[],
  detached: readonly { id: string }[]
): string[] {
  const kept = new Set<string>();
  for (const d of attached) kept.add(d.id);
  for (const d of detached) kept.add(d.id);
  const gone: string[] = [];
  for (const id of overlayIds) if (!kept.has(id)) gone.push(id);
  return gone;
}

/**
 * Create and provide the overlay manager context.
 * Call from App.svelte during component initialization.
 *
 * @param onBackground - Called when an AI session is backgrounded (e.g. to show sidebar).
 */
export function createOverlayManager(onBackground: () => void): OverlayManager {
  const overlayStates = new Map<string, DesktopOverlayState>();

  let _activeOverlay = $state<DesktopOverlayState | null>(null);

  function getOrCreateOverlay(desktopId: string): DesktopOverlayState {
    let overlay = overlayStates.get(desktopId);
    if (!overlay) {
      overlay = createDesktopOverlayState(onBackground);
      overlayStates.set(desktopId, overlay);
    }
    return overlay;
  }

  /**
   * The desktop an overlay-state instance belongs to. The overlay methods take the state object
   * (that is the shape every caller already has); recording the desktop linkage needs the id, so
   * it is recovered here rather than threaded through every call site.
   */
  function desktopIdFor(overlay: DesktopOverlayState): string | undefined {
    for (const [id, o] of overlayStates) {
      if (o === overlay) return id;
    }
    return undefined;
  }

  // --- Editor/viewer persistence -------------------------------------------------------------
  //
  // An open editor or viewer is "something a desktop displays that is not one of its
  // processes" — exactly what desktop_attachments exists for. The binding is the path; an
  // editor's unsaved draft rides in the payload so a reload stops being silent data loss.
  // One row per (desktop, kind): opening a different file replaces it (the ids below are
  // stable), and closing forgets it.

  /** Draft-persist debounce timers, keyed by attachment id. */
  const draftTimers = new Map<string, ReturnType<typeof setTimeout>>();

  function recordOverlay(
    desktopId: string, kind: 'editor' | 'viewer', path: string, draft?: string
  ): void {
    send('desktop:recordAttachment', {
      desktopId,
      id: `${kind}:${desktopId}`,
      kind,
      command: null,
      ownerProcessId: null,
      sourceKind: null,
      sourceUri: null,
      payload: draft !== undefined ? { path, draft } : { path }
    });
  }

  function forgetOverlay(desktopId: string, kind: 'editor' | 'viewer'): void {
    const id = `${kind}:${desktopId}`;
    const timer = draftTimers.get(id);
    if (timer !== undefined) {
      clearTimeout(timer);
      draftTimers.delete(id);
    }
    send('desktop:forgetAttachment', { id });
  }

  $effect(() => {
    const currentDesktops = desktopStore.desktops;
    const did = desktopStore.activeDesktopId;

    for (const desktop of currentDesktops) {
      if (!overlayStates.has(desktop.id)) {
        overlayStates.set(desktop.id, createDesktopOverlayState(onBackground));
      }

      // Reopen agent chats that outlived the GUI. The store publishes these during restore
      // (it cannot reach overlay state, which lives in this context) and `take` clears the
      // entries, so each chat is reopened once even though this effect reruns on every desktop
      // change. One restore per kind at most — the overlay holds one chat of each kind.
      //
      // Opened in the FOREGROUND, deliberately. Backgrounding them would be the quieter choice,
      // but nothing renders a backgrounded ACP or Copilot chat — BackgroundChatIndicators covers
      // Claude only — so a backgrounded restore is a running agent with no way back to it.
      // Visible and dismissible beats invisible.
      for (const restore of desktopStore.takePendingAgentRestores(desktop.id)) {
        const overlay = overlayStates.get(desktop.id)!;
        // A chat the user opened while restore was still verifying is not clobbered by it:
        // `open()` resets the session, which orphaned the in-flight create (its created reply
        // no longer matched) and left that agent running with nothing bound to it. The recorded
        // session stays recorded and comes back on the next reload.
        if (restore.kind === 'acp' && overlay.acp.active) continue;
        if (restore.kind === 'copilot' && overlay.copilot.active) continue;
        if (restore.kind === 'claude' && overlay.claude.active) continue;
        if (restore.kind === 'acp') {
          overlay.acp.open({
            command: restore.command,
            attachSessionId: restore.sessionId,
            sessionManagerId: restore.sessionManagerId,
            recovered: restore.recovered
          });
        } else if (restore.kind === 'copilot') {
          // `command` carries the model for a Copilot record — informational here, since a
          // reattach resumes the session with whatever model it is already running.
          overlay.copilot.open({
            model: restore.command,
            attachSessionId: restore.sessionId,
            sessionManagerId: restore.sessionManagerId,
            recovered: restore.recovered
          });
        } else if (restore.kind === 'claude') {
          // A /claude chat rides a pipes process, so the id is a process id and the daemon's
          // ring replay — the JSONL stream itself — rebuilds the conversation.
          // `recovered`: the process died with a previous daemon and only its persisted stream
          // remains, so the chat reads it back via process:transcript instead of attaching.
          overlay.claude.open({
            attachProcessId: restore.sessionId,
            sessionManagerId: restore.sessionManagerId,
            recovered: restore.recovered
          });
        }
      }

      // Reopen recorded editor/viewer overlays. Bindings, so there was nothing to verify —
      // the file is re-read on open, and a restored draft comes back as the unsaved buffer.
      for (const restore of desktopStore.takePendingOverlayRestores(desktop.id)) {
        const overlay = overlayStates.get(desktop.id)!;
        if (restore.kind === 'editor') {
          openEditor(overlay, restore.path, { draft: restore.draft });
        } else {
          openViewer(overlay, restore.path);
        }
      }
    }

    _activeOverlay = did ? overlayStates.get(did) ?? null : null;

    // The desktop is gone, so its chats are too. `close()` is the deliberate kill here — unlike
    // an incidental unmount, there is no desktop left to reattach them to, and an agent recorded
    // against a deleted desktop is one nothing can ever reach again. (The backend drops the
    // linkage rows on its own: desktop_pty_sessions cascades on desktop delete.)
    //
    // "Gone" means shut down, NOT detached. A detached desktop leaves `desktops` too, but it is
    // still there — its sessions keep running in the daemon and it can be reattached whole — so
    // killing its chats here turned "close the tab" into "end the agent", which is the exact
    // thing detach exists to prevent. Only an id absent from BOTH lists has been forgotten.
    for (const id of overlaysToClose(
      overlayStates.keys(), currentDesktops, desktopStore.detachedDesktops
    )) {
      const overlay = overlayStates.get(id)!;
      overlay.claude.close();
      overlay.copilot.close();
      overlay.acp.close();
      overlayStates.delete(id);
    }
  });

  function handlePtyRequest(overlay: DesktopOverlayState, event: PtyRequestEvent): void {
    if (event.type === 'edit') {
      if (event.args.length > 0) {
        openEditor(overlay, event.args[0]);
      }
    } else if (event.type === 'claude') {
      overlay.claude.open({ args: event.args, initialPrompt: event.initialPrompt, sessionManagerId: event.sessionManagerId });
    } else if (event.type === 'pilot') {
      overlay.copilot.open({ initialPrompt: event.initialPrompt, sessionManagerId: event.sessionManagerId });
    } else if (event.type === 'acp') {
      // `command` is the CLI the ACP pipe attaches to (`/acp opencode`). Dropping it here
      // silently ran the default agent no matter which one the user named.
      overlay.acp.open({
        command: event.command,
        initialPrompt: event.initialPrompt,
        sessionManagerId: event.sessionManagerId
      });
    }
  }

  function closeEditor(overlay: DesktopOverlayState): void {
    overlay.editingFilePath = null;
    overlay.editorContent = null;
    overlay.editorDirty = false;
    const desktopId = desktopIdFor(overlay);
    if (desktopId) forgetOverlay(desktopId, 'editor');
    tick().then(() => overlay.terminalRef?.focusInput());
  }

  function closeViewer(overlay: DesktopOverlayState): void {
    overlay.viewerFilePath = null;
    overlay.viewerCache = null;
    const desktopId = desktopIdFor(overlay);
    if (desktopId) forgetOverlay(desktopId, 'viewer');
    tick().then(() => overlay.terminalRef?.focusInput());
  }

  /**
   * Open the file editor on `filePath`, discarding a stale buffer if it belongs to another file.
   *
   * The counterpart to openViewer, and the entry point `/edit` already reaches through
   * handlePtyRequest. It exists because ObjectTable's "Edit" action had no way in: it sent a
   * `file:edit` message that no handler has ever registered, so the action silently did nothing.
   */
  function openEditor(
    overlay: DesktopOverlayState, filePath: string, opts: { draft?: string } = {}
  ): void {
    if (overlay.editingFilePath !== filePath) {
      overlay.editorContent = null;
      overlay.editorDirty = false;
    }
    overlay.editingFilePath = filePath;
    // A restored draft becomes the buffer, not the file: FileEditor prefers savedContent when
    // savedDirty, so the user's unsaved edits reappear exactly where the reload cut them off.
    if (opts.draft !== undefined) {
      overlay.editorContent = opts.draft;
      overlay.editorDirty = true;
    }
    const desktopId = desktopIdFor(overlay);
    if (desktopId) recordOverlay(desktopId, 'editor', filePath, opts.draft);
  }

  function openViewer(overlay: DesktopOverlayState, filePath: string): void {
    if (overlay.viewerFilePath !== filePath) {
      overlay.viewerCache = null;
    }
    overlay.viewerFilePath = filePath;
    const desktopId = desktopIdFor(overlay);
    if (desktopId) recordOverlay(desktopId, 'viewer', filePath);
  }

  function releaseIframe(overlay: DesktopOverlayState): void {
    overlay.iframeState = null;
  }

  function updateEditorBuffer(overlay: DesktopOverlayState, content: string, dirty: boolean): void {
    overlay.editorContent = content;
    overlay.editorDirty = dirty;

    // Persist the draft (debounced) so a reload hands back unsaved work instead of discarding
    // it — the one silent data loss a reload used to cause. A save (dirty=false) re-records the
    // bare path, which drops the now-stale draft from the row.
    const desktopId = desktopIdFor(overlay);
    const path = overlay.editingFilePath;
    if (!desktopId || !path) return;

    const id = `editor:${desktopId}`;
    const prior = draftTimers.get(id);
    if (prior !== undefined) clearTimeout(prior);

    if (!dirty) {
      draftTimers.delete(id);
      recordOverlay(desktopId, 'editor', path);
      return;
    }
    if (content.length > MAX_PERSISTED_DRAFT_CHARS) return;

    draftTimers.set(id, setTimeout(() => {
      draftTimers.delete(id);
      // Re-check against live state: the editor may have closed or switched files while the
      // debounce was pending, and a stale write would resurrect a buffer the user abandoned.
      if (overlay.editingFilePath === path && overlay.editorDirty) {
        recordOverlay(desktopId, 'editor', path, overlay.editorContent ?? content);
      }
    }, DRAFT_PERSIST_DEBOUNCE_MS));
  }

  const manager: OverlayManager = {
    getOrCreateOverlay,
    get activeOverlay() { return _activeOverlay; },
    get nullAiChatSession() { return nullAiChatSession; },
    get overlayStates() { return overlayStates; },
    handlePtyRequest,
    closeEditor,
    closeViewer,
    openEditor,
    openViewer,
    releaseIframe,
    updateEditorBuffer
  };

  setContext(OVERLAY_MANAGER_KEY, manager);
  return manager;
}

/**
 * Retrieve the overlay manager from a descendant component.
 */
export function getOverlayManager(): OverlayManager {
  return getContext<OverlayManager>(OVERLAY_MANAGER_KEY);
}
