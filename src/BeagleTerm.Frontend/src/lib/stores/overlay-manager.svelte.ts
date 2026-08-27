/**
 * Overlay manager — owns per-desktop overlay state and provides it via Svelte context.
 *
 * Replaces the inline overlayStates Map + prop-drilling in App.svelte.
 * OverlayStack and its children read overlay state from context instead of props.
 */

import { getContext, setContext, tick } from 'svelte';
import { createDesktopOverlayState, type DesktopOverlayState } from './desktop-overlay.svelte';
import { desktopStore } from './desktop.svelte';
import type { AiChatSession } from './ai-chat.svelte';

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
  updateStatus: () => {}, noteActivity: () => {}, sessionCreated: () => {}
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

  /** Open the file editor for a file path. */
  openEditor(overlay: DesktopOverlayState, filePath: string): void;

  /** Open a viewer for a file path. */
  openViewer(overlay: DesktopOverlayState, filePath: string): void;

  /** Release an iframe overlay. */
  releaseIframe(overlay: DesktopOverlayState): void;

  /** Handle editor buffer changes. */
  updateEditorBuffer(overlay: DesktopOverlayState, content: string, dirty: boolean): void;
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
        if (restore.kind === 'acp') {
          overlay.acp.open({
            command: restore.command,
            attachSessionId: restore.sessionId,
            sessionManagerId: restore.sessionManagerId
          });
        } else if (restore.kind === 'copilot') {
          // `command` carries the model for a Copilot record — informational here, since a
          // reattach resumes the session with whatever model it is already running.
          overlay.copilot.open({
            model: restore.command,
            attachSessionId: restore.sessionId,
            sessionManagerId: restore.sessionManagerId
          });
        } else if (restore.kind === 'claude') {
          // A /claude chat rides a pipes process, so the id is a process id and the daemon's
          // ring replay — the JSONL stream itself — rebuilds the conversation.
          overlay.claude.open({
            attachProcessId: restore.sessionId,
            sessionManagerId: restore.sessionManagerId
          });
        }
      }
    }

    _activeOverlay = did ? overlayStates.get(did) ?? null : null;

    // The desktop is gone, so its chats are too. `close()` is the deliberate kill here — unlike
    // an incidental unmount, there is no desktop left to reattach them to, and an agent recorded
    // against a deleted desktop is one nothing can ever reach again. (The backend drops the
    // linkage rows on its own: desktop_pty_sessions cascades on desktop delete.)
    const desktopIds = new Set(currentDesktops.map(d => d.id));
    for (const [id, overlay] of overlayStates) {
      if (!desktopIds.has(id)) {
        overlay.claude.close();
        overlay.copilot.close();
        overlay.acp.close();
        overlayStates.delete(id);
      }
    }
  });

  function handlePtyRequest(overlay: DesktopOverlayState, event: PtyRequestEvent): void {
    if (event.type === 'edit') {
      if (event.args.length > 0) {
        if (overlay.editingFilePath !== event.args[0]) {
          overlay.editorContent = null;
          overlay.editorDirty = false;
        }
        overlay.editingFilePath = event.args[0];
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
    tick().then(() => overlay.terminalRef?.focusInput());
  }

  function closeViewer(overlay: DesktopOverlayState): void {
    overlay.viewerFilePath = null;
    overlay.viewerCache = null;
    tick().then(() => overlay.terminalRef?.focusInput());
  }

  /**
   * Open the file editor on `filePath`, discarding a stale buffer if it belongs to another file.
   *
   * The counterpart to openViewer, and the entry point `/edit` already reaches through
   * handlePtyRequest. It exists because ObjectTable's "Edit" action had no way in: it sent a
   * `file:edit` message that no handler has ever registered, so the action silently did nothing.
   */
  function openEditor(overlay: DesktopOverlayState, filePath: string): void {
    if (overlay.editingFilePath !== filePath) {
      overlay.editorContent = null;
      overlay.editorDirty = false;
    }
    overlay.editingFilePath = filePath;
  }

  function openViewer(overlay: DesktopOverlayState, filePath: string): void {
    if (overlay.viewerFilePath !== filePath) {
      overlay.viewerCache = null;
    }
    overlay.viewerFilePath = filePath;
  }

  function releaseIframe(overlay: DesktopOverlayState): void {
    overlay.iframeState = null;
  }

  function updateEditorBuffer(overlay: DesktopOverlayState, content: string, dirty: boolean): void {
    overlay.editorContent = content;
    overlay.editorDirty = dirty;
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
