/**
 * Overlay manager — owns per-desktop overlay state and provides it via Svelte context.
 *
 * Replaces the inline overlayStates Map + prop-drilling in App.svelte.
 * OverlayStack and its children read overlay state from context instead of props.
 */

import type { ResumeWanted } from '$lib/utils/claude-command';
import { HERE } from './chat-record';
import { ChatAttachments } from './chat-attachments.svelte';
import { telemetryStore } from './telemetry.svelte';
import { userOpened } from './user-open';
import { getContext, setContext, tick } from 'svelte';
import {
  AGENT_CHAT_KINDS, agentChatLabel, createDesktopOverlayState,
  type AgentChatKind, type AgentChatSlot, type DatabaseOverlayTarget, type DesktopOverlayState,
  type ViewerHost
} from './desktop-overlay.svelte';
import type { PendingAgentRestore, PendingOverlayRestore } from './desktop-shared';
import { desktopStore } from './desktop.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { viewerSourceOf } from './viewer-host-lookup';
import { consoleStore } from './console.svelte';
import { centerFocus } from './center-focus.svelte';
import { on, send } from './messages';
import { tryRequest } from './rpc';
import { hostKeyOfSessionManager } from './host-recovery.svelte';
import { sendLayoutCommand } from './layout-commands';
import { editRounds } from './edit-rounds.svelte';
import { railSources } from './rail-sources';
import { agentProcesses } from './agent-processes.svelte';
import { interruptions } from './interruptions.svelte';
import type { AiChatInit, AiChatSession } from './ai-chat.svelte';
import { AgentStats } from './agent-stats.svelte';
import { isAbsoluteHostPath } from '$lib/utils/host-path';
import { managerConnectionKey } from '$lib/utils/connection';
import { editedFile, identityPayload, type EditorController, type EditorFileIdentity } from '$lib/utils/editor-file';
import { captureFocusReturn, restoreFocusReturn, type FocusReturn } from '$lib/utils/focus-return';
import { focusIsLost } from '$lib/utils/center-focus';
import { OVERLAY_MANAGER_KEY } from './overlay-manager-key';

/**
 * Drafts above this size are not persisted — the layout database is for bindings, not bulk
 * content, and a runaway buffer must not turn every keystroke's debounce into a MB-scale write.
 * The overlay itself still restores; only the oversized draft is lost, as it was before.
 */
const MAX_PERSISTED_DRAFT_CHARS = 1_000_000;

/** How long the editor buffer stays only in memory before the draft is persisted. */
const DRAFT_PERSIST_DEBOUNCE_MS = 1000;


type PtyCommandType = 'shell' | 'claude' | 'acp' | 'edit';

export interface PtyRequestEvent {
  type: PtyCommandType;
  command?: string;
  args: string[];
  initialPrompt?: string;
  label?: string;
  host?: string;
  psSessionId?: string;
  sessionManagerId?: string;
  /** A directory on the session's host the agent starts in (`/acp --cwd`, `/claude --cwd`), resolved by that host. */
  cwd?: string;
  /**
   * An `/acp` chat's requested permission level (`chat open --permission`), and whether `chat open` opened it
   * with no Allow from the user (`openedByCaller`: never started at Allow all). The host decides.
   */
  permission?: string;
  /** The model and effort an `/acp` agent is put on before its first prompt (a talk about a project). */
  model?: string;
  effort?: string;
  openedByCaller?: boolean;
  /**
   * The desktop process the new chat belongs to, when the caller knows it (a legacy Copilot chat's
   * "Start an ACP chat" opens beside itself, under its own owner). Otherwise it is resolved from
   * `sessionManagerId`, then the desktop's foreground process.
   */
  ownerProcessId?: string | null;
  /**
   * A `/claude` chat's thread: the chat (its process id) and the waiting message it is for (docs/design/chat-threads.md).
   * It opens behind what the user is looking at.
   */
  thread?: { threadOf: string; threadItem: string; title: string };
  /** A `/claude` chat that runs already: attached to, not started. */
  attachProcessId?: string;
  /** An `/acp` chat that goes on with one of its agent's earlier conversations (the agent's own id). */
  resumeAgentSessionId?: string;
  /** With it: chosen from a list, which can be old, so the host refuses it when a chat has it open by now. */
  fromList?: boolean;
  /** An `/acp` chat that runs already: attached to, not started. */
  attachSessionId?: string;
  /** `/claude`, with `attachProcessId`: no process to attach to, its kept conversation is read back instead. */
  recovered?: boolean;
  /**
   * A `/claude` chat that resumes a conversation: the whole command line the daemon built for it (stream-json flags,
   * `--resume <id>`), run as given. A recovered Claude-through-ACP chat's "Continue in /claude".
   */
  resumeArgv?: string[];
  /**
   * `/claude --resume` and `--continue`: opens the resume list on the project of `cwd`, not a chat. `/acp --resume`: a new chat,
   * which opens the list itself, for only its running agent knows its conversations.
   */
  resume?: ResumeWanted;
}

/** Null session used when no desktop is active (brief initialization window). */
const nullAiChatSession: AiChatSession = {
  active: false, backgrounded: false, status: '', lastResponse: '', attachments: new ChatAttachments(tryRequest),
  init: null, isForeground: false,
  messages: [], sessionId: null, correlationId: '', inputValue: '',
  isConnected: false, isProcessing: false, backgroundWork: 0, initialPromptSent: false, pendingStart: null, replacedAttempts: new Set(), resumeRefused: false, startingCli: null, daemonRestarted: null, agentExit: null,
  providerState: null, scrollTop: 0, agentCwd: null, totalCost: 0, stats: new AgentStats(),
  pendingPermission: null, pendingQuestion: null, settleAsk: () => {}, pendingInputRequest: null,
  providerNeedsInput: false, providerAskId: null, blockedOnUser: false, askKey: null, asksUser: false, focusRequest: 0, requestFocus: () => {}, takeFocusRequest: () => null,
  recheckRequest: 0, recheckManager: undefined, recheckPending: false, requestRecheck: () => {}, moveTo: () => {}, takeRecheck: () => false,
  bridgeFailure: null,
  turnFolds: {}, applyTurnFold: () => {}, openFolds: {}, toggleFold: () => {}, isFoldOpen: () => false, toggleAllFolds: () => {},
  open: () => {}, close: () => {}, background: () => {}, foreground: () => {},
  // Epoch 0, not "now": this stand-in exists only while no desktop is active, and dating it to
  // the present would claim an agent had just produced something. Nothing reads it before a real
  // session replaces it, and a stale-looking clock is the safer of the two lies.
  lastActivityAt: 0,
  updateStatus: () => {}, noteActivity: () => {}, sessionCreated: () => {}, isOurReply: () => false,
  renewCorrelationId: () => '', closing: false, keepOnHost: false, agentMayRun: false, isStarting: false,
  settleTurnLocally: () => {}, turnAbandoned: false, beginTurn: () => {}, endAbandonedTurn: () => {},
  point: HERE, reading: (_point, show) => show(), olderBefore: null, readingOlder: false, addOlder: () => {}
};

export interface OverlayManager {
  /** Get overlay state for a desktop, creating if needed. */
  getOrCreateOverlay(desktopId: string): DesktopOverlayState;

  /** The active desktop's overlay state (reactive). */
  readonly activeOverlay: DesktopOverlayState | null;

  /** Access the null AI session placeholder. */
  readonly nullAiChatSession: AiChatSession;

  /** Direct access to the overlayStates map. */
  readonly overlayStates: Map<string, DesktopOverlayState>;

  /**
   * Handle a PTY request event from the terminal. `focus: false` when nobody at the keyboard asked
   * (an agent's `bctl chat open`): the chat opens without taking the keyboard.
   */
  handlePtyRequest(overlay: DesktopOverlayState, event: PtyRequestEvent, opts?: { focus?: boolean }): void;

  /**
   * Close the editor overlay, in one press (panel-close.ts). Unsaved edits are not lost: the draft is
   * kept on the desktop and handed back when the same file is opened again. `back` is the Back
   * control instead: it shows the folder the editor was opened from (`editorBackTo`).
   */
  closeEditor(overlay: DesktopOverlayState, opts?: { back?: boolean }): void;

  /** The folder the editor's Back returns to, or null when it was not opened from a viewer's folder. */
  editorBackTo(overlay: DesktopOverlayState): string | null;

  /**
   * Close the viewer outright, in one press (panel-close.ts). `back` is the Back control instead:
   * a file opened from the viewer's folder view goes back to that folder (`viewerBackTo`). `all`
   * is accepted for the callers that said it; closing is always all.
   */
  closeViewer(overlay: DesktopOverlayState, opts?: { all?: boolean; back?: boolean }): void;

  /** The folder the viewer's Back returns to, or null when there is none. */
  viewerBackTo(overlay: DesktopOverlayState): string | null;

  /** A draft kept by a closed editor, read back from the desktop's record after a reload: not opened, only kept. */
  restoreKeptDraft(desktopId: string, restore: PendingOverlayRestore): void;

  /**
   * Open the file editor for a file path; a restored draft becomes the unsaved buffer.
   * `returnFocus` is what keyboard focus goes back to when it closes (default: whatever has focus
   * as it opens — see `focus-return.ts`).
   */
  openEditor(
    overlay: DesktopOverlayState, filePath: string,
    opts?: {
      draft?: string; ownerProcessId?: string | null; identity?: EditorFileIdentity; returnFocus?: Element | null;
      /** 1-based line to put the cursor on once the file is open. */
      line?: number; column?: number;
      /** Opened from inside the viewer (its folder view): closing the editor goes back to that viewer. */
      fromViewer?: boolean;
      /** False when nobody at the keyboard asked (a restore, an agent): the editor does not take focus. */
      focus?: boolean;
      /** For a Program Edit round that is linked to the desktop already (edit-rounds `open`): it is not the one that ends here. */
      forRound?: boolean;
    }
  ): void;

  /** Open a viewer for a file path. `returnFocus` as for openEditor. */
  openViewer(
    overlay: DesktopOverlayState, filePath: string,
    opts?: {
      ownerProcessId?: string | null; returnFocus?: Element | null;
      /**
       * The host the file is on, when the caller knows it (the viewer it was opened from, the host
       * an agent's call came from). Absent: the owner's host. Null for a remote file is never "this
       * machine" while either is known.
       */
      host?: ViewerHost | null;
      /** Opened from inside the viewer (its folder view, a document's link): closing goes back to what it showed. */
      fromViewer?: boolean;
      /** False when nobody at the keyboard asked (a restore, an agent): the viewer does not take focus. */
      focus?: boolean;
    }
  ): void;

  /**
   * The viewer's Edit button: close the viewer and open the editor on the same file and owner,
   * handing over where focus returns — closing the editor goes back to the row the viewer was
   * opened from, not to the viewer that no longer exists.
   */
  switchViewerToEditor(overlay: DesktopOverlayState, filePath: string): void;

  /**
   * The host resolved the open viewer's path to `resolvedPath`: pin the viewer, and its persisted
   * record, to it — keeping the cache, which already describes that very file.
   */
  pinViewerPath(overlay: DesktopOverlayState, resolvedPath: string): void;

  /**
   * Open the read-only SQLite browser on `path` (absolute on the owning session's host).
   * `sessionManagerId` names that session; omitted, the desktop's foreground process's.
   * `ownerProcessId` names the desktop process that holds it; omitted, it is derived.
   */
  openDatabase(
    overlay: DesktopOverlayState,
    path: string,
    opts?: { sessionManagerId?: string | null; ownerProcessId?: string | null; returnFocus?: Element | null }
  ): void;

  /** Close the database browser (its component closes the daemon connection on unmount). */
  closeDatabase(overlay: DesktopOverlayState): void;

  /** Handle editor buffer changes. */
  updateEditorBuffer(overlay: DesktopOverlayState, content: string, dirty: boolean): void;

  /**
   * Pin (or re-pin, after a save or save-as) the file the editor is bound to, and persist it with
   * the attachment so a reload saves to the same absolute path against the same baseline.
   */
  updateEditorIdentity(overlay: DesktopOverlayState, identity: EditorFileIdentity): void;

  /**
   * A mounted editor hands over its controller (FileEditor's `controller` prop); returns the
   * unregister. A live handle, not state: nothing renders from it.
   */
  registerEditorController(overlay: DesktopOverlayState, controller: EditorController): () => void;

  /** The mounted editor's controller on this desktop, or undefined while none is mounted. */
  editorController(overlay: DesktopOverlayState): EditorController | undefined;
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
 * Which overlay states belong to a desktop that is DETACHED: off the tab strip, but on the
 * reconnect list. Its chat components were unmounted with the tab, so whatever its slots hold has
 * stopped listening and will miss output, completion and permission prompts until the desktop is
 * reattached. The slots are released (not closed) and reopened from the daemon's journal then.
 */
export function overlaysToRelease(
  overlayIds: Iterable<string>,
  attached: readonly { id: string }[],
  detached: readonly { id: string }[]
): string[] {
  const attachedIds = new Set(attached.map((d) => d.id));
  const detachedIds = new Set(detached.map((d) => d.id));
  const out: string[] = [];
  for (const id of overlayIds) if (detachedIds.has(id) && !attachedIds.has(id)) out.push(id);
  return out;
}

/** The open chats on a host that show a live agent no other path re-verifies: ACP ones (see the caller). */
export function chatsToRecheck(
  open: readonly AgentChatSlot[], connectionKey: string, hostOf: (sessionManagerId: string | undefined) => string | undefined
): AgentChatSlot[] {
  return open.filter((slot) => {
    if (slot.kind !== 'acp' || !slot.session.isConnected) return false;
    const sm = slot.session.init?.sessionManagerId;
    // A manager the page no longer knows was retired with the daemon that had it: this computer's unless named.
    return (hostOf(typeof sm === 'string' ? sm : undefined) ?? 'local') === connectionKey;
  });
}

/**
 * Reopen one surviving agent chat in its own slot. Returns the slot, or null when the restore
 * was not applied.
 *
 * Restore publishes EVERY survivor of a kind, newest live first, and each gets a slot: a desktop
 * holds as many chats of a kind as were running on it. A chat the user opened while restore was
 * still verifying is left alone — restore adds beside it and never calls `open()` on it (that reset
 * the session, orphaning its in-flight create and leaving the agent running with nothing bound to
 * it). A session already open in a slot (a reattach re-publishing it) is not opened twice.
 *
 * The slot comes back unlinked; the overlay manager links it to its `agent` process
 * (`linkRestoredChat`), which is where it is shown — as a tab, a pane or a dock card, wherever the
 * user left it.
 */
export function applyAgentRestore(
  overlay: DesktopOverlayState, restore: PendingAgentRestore
): AgentChatSlot | null {
  const kind = restore.kind as AgentChatKind;
  if (!AGENT_CHAT_KINDS.includes(kind)) return null;
  const open = overlay.findChat(kind, restore.sessionId);
  if (open) {
    // Already open, and nothing else tells it how its agent stands after a reconnect. An /acp chat that still claims a
    // live agent attaches again. Its agent may run on: what it said while the link was down, and until something is asked
    // of it, reached no window. It may have ended meanwhile, or with the daemon that had it (a live upgrade hands over
    // terminals, never an ACP agent): the chat kept a dead agent's permission prompt up, and every click answered into
    // nothing (the hub, 2026-12-13).
    if (kind === 'acp') open.session.requestRecheck();
    // A /claude chat whose CLI runs on: the connection that carried its output is gone (a live upgrade, a server that
    // crashed, a dropped link), and a pipe delivers nothing until it is attached again. The chat stood still over a
    // working CLI, looking ready.
    if (!restore.recovered && kind === 'claude') open.session.requestRecheck(restore.sessionManagerId);
    return null;
  }

  const opts = { ownerProcessId: restore.ownerProcessId ?? null };
  if (kind === 'acp') {
    return overlay.openChat('acp', {
      command: restore.command,
      attachSessionId: restore.sessionId,
      sessionManagerId: restore.sessionManagerId,
      recovered: restore.recovered
    }, opts);
  }
  if (kind === 'copilot') {
    // A LEGACY Copilot SDK chat: read-only over the transcript its host kept (LegacyCopilotChat).
    // Restore publishes one only after `copilot:transcript` found it; nothing runs behind it.
    return overlay.openChat('copilot', {
      attachSessionId: restore.sessionId,
      sessionManagerId: restore.sessionManagerId,
      recovered: true
    }, opts);
  }
  // A /claude chat rides a pipes process, so the id is a process id and the daemon's ring
  // replay — the JSONL stream itself — rebuilds the conversation. `recovered`: the process died
  // with a previous daemon and only its persisted stream remains, so the chat reads it back via
  // process:transcript instead of attaching.
  return overlay.openChat('claude', {
    attachProcessId: restore.sessionId,
    sessionManagerId: restore.sessionManagerId,
    recovered: restore.recovered
  }, opts);
}

/**
 * Create and provide the overlay manager context.
 * Call from App.svelte during component initialization.
 *
 * @param onBackground - Called when an AI session is backgrounded (e.g. to show sidebar).
 */
/**
 * A server that took over after a crash holds processes it could not reach at first. A /claude chat among them that is
 * open here attaches again: it stood still, or was already shown as lost. One reported as unverified is verified again
 * by its reporter (desktop.svelte.ts), which comes back here through restore.
 */
export function recheckTakenOver(overlays: Iterable<DesktopOverlayState>, processIds: string[]) {
  const all = [...overlays];
  for (const id of processIds) {
    if (interruptions.entryFor(id)?.retry) continue;
    for (const overlay of all) overlay.findChat('claude', id)?.session.requestRecheck();
  }
}

/** Attaches the open chat of an /acp agent again: the daemon says how the agent stands, and the chat with it. */
export function recheckAcp(overlays: Iterable<DesktopOverlayState>, sessionId: string) {
  for (const overlay of overlays) overlay.findChat('acp', sessionId)?.session.requestRecheck();
}

/**
 * A process has its session again after its link was lost. What its agents did meanwhile reached no window, and nothing
 * they do now does before a chat attaches again, over that session: the old one may be gone. A /claude CLI that outlived
 * a crashed server is among them: the server that took it over at its start tells no window.
 */
export function recheckOwned(overlays: Iterable<DesktopOverlayState>, processId: string, sessionManagerId: string) {
  for (const overlay of overlays) {
    for (const { kind, ownerProcessId, session } of overlay.allChats()) {
      if (ownerProcessId !== processId || !session.isConnected) continue;
      if (kind === 'acp') session.moveTo(sessionManagerId);
      // A /claude chat moves by itself, to the session its request names.
      if (kind === 'acp' || kind === 'claude') session.requestRecheck(kind === 'claude' ? sessionManagerId : undefined);
    }
  }
}

/** The one App made: component context can only be read while a component is being created. */
let windowManager: OverlayManager | undefined;

export function createOverlayManager(onBackground: () => void): OverlayManager {
  const overlayStates = new Map<string, DesktopOverlayState>();

  // Raw: this is a REFERENCE to one of `overlayStates`' objects and must stay that object. A deep
  // `$state` wrapped it in a proxy, so `activeOverlay !== overlayStates.get(id)` — and everything
  // keyed by the overlay object (focus returns) missed when opened through one and closed through
  // the other: a View/Edit opened from a listing row never gave focus back. The object's own
  // fields are runes already; the proxy added nothing but the second identity.
  let _activeOverlay = $state.raw<DesktopOverlayState | null>(null);

  /** Per desktop: the disposer of its chat-slot registration with the rail (spec §2.5). */
  const railChatRegistrations = new Map<string, () => void>();

  /**
   * Creates a desktop's overlay state and registers its chat slots with the rail. The slot list
   * is the overlay state's own per-desktop `$state.raw`, so a rail reader of one desktop's chats
   * wakes for that desktop's slots only.
   */
  function addOverlay(desktopId: string): DesktopOverlayState {
    const overlay = createDesktopOverlayState(onBackground);
    overlay.processHooks = {
      select: (processId) => desktopStore.foregroundProcess(desktopId, processId),
      // killProcess of an agent process asks the overlay to close its chat first; by the time
      // this runs that chat is gone, so the kill just removes the process.
      closed: (processId) => desktopStore.killProcess(desktopId, processId)
    };
    overlayStates.set(desktopId, overlay);
    railChatRegistrations.get(desktopId)?.();
    railChatRegistrations.set(desktopId, railSources.registerChats(desktopId, () => overlay.allChats()));
    return overlay;
  }

  function removeOverlay(desktopId: string): void {
    overlayStates.delete(desktopId);
    railChatRegistrations.get(desktopId)?.();
    railChatRegistrations.delete(desktopId);
  }

  function getOrCreateOverlay(desktopId: string): DesktopOverlayState {
    return overlayStates.get(desktopId) ?? addOverlay(desktopId);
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
    // An editor's pinned identity rides with the draft: the draft is only meaningful against the
    // file (absolute path, host) and the version it was based on, and a reload that knew the
    // text but not the file is exactly how a relative path came to be saved somewhere else.
    const identity = kind === 'editor' ? identityPayload(overlayStates.get(desktopId)?.editorIdentity) : {};
    // The Program Edit round the editor answers rides with it, so a reload reopens the editor still answering it.
    const round = kind === 'editor' ? editRounds.linkFor(desktopId, path) : undefined;
    if (round) Object.assign(identity, { round });
    sendLayoutCommand('desktop:recordAttachment', {
      desktopId,
      id: `${kind}:${desktopId}`,
      kind,
      command: null,
      ownerProcessId: kind === 'editor'
        ? overlayStates.get(desktopId)?.editorOwnerProcessId ?? null
        : overlayStates.get(desktopId)?.viewerOwnerProcessId ?? null,
      sourceKind: null,
      sourceUri: null,
      payload: draft !== undefined ? { path, ...identity, draft } : { path, ...identity }
    });
  }

  /**
   * The host a desktop process's paths belong to. The same path string on another host is a
   * different file, so neither a buffer nor a pinned identity may travel between hosts.
   */
  // An editor's round link changed (saved, a conflict raised or settled, ended from a conflict): re-record its row,
  // draft included, so a reload comes back knowing it.
  $effect(() => editRounds.onChange((desktopId) => {
    const overlay = overlayStates.get(desktopId);
    const path = overlay?.editingFilePath;
    if (!overlay || !path) return;
    const draft = overlay.editorDirty && overlay.editorContent !== null && overlay.editorContent.length <= MAX_PERSISTED_DRAFT_CHARS
      ? overlay.editorContent : undefined;
    recordOverlay(desktopId, 'editor', path, draft);
  }));

  /**
   * A host's daemon was replaced while this page stayed up (a crash, a restart, a live upgrade). Its agents went with it
   * (an upgrade hands over terminals, never an ACP agent), and an open chat has no other way to hear of it: it kept
   * showing "Ready" over nothing. Each chat on that host asks the new daemon; one whose agent is there after all only
   * re-attaches. A /claude chat whose CLI went gets its verdict from the process store's reconcile; one whose CLI runs on
   * attaches again with its owner (recheckOwned).
   */
  $effect(() => {
    const unsubs = ['connection:daemonRestarted', 'connection:daemonUpgraded'].map((event) =>
      on<{ connectionKey?: string }>(event, (payload) => {
        if (!payload?.connectionKey) return;
        const open = [...overlayStates.values()].flatMap((o) => [...o.allChats()]);
        for (const slot of chatsToRecheck(open, payload.connectionKey, hostKeyOfSessionManager)) slot.session.requestRecheck();
      }));
    return () => unsubs.forEach((u) => u());
  });

  $effect(() => on<{ processIds?: string[] }>('process:recovered',
    (payload) => recheckTakenOver(overlayStates.values(), payload?.processIds ?? [])));

  function hostKeyFor(desktopId: string | undefined, pid: string | null): string | null {
    if (pid == null) return null;
    const desktop = desktopStore.desktops.find((d) => d.id === desktopId);
    const proc = desktop?.processes.find((p) => p.id === pid) ?? consoleStore.shellRow(pid);
    const src = proc?.source;
    if (src?.kind) return src.kind === 'local' ? 'local' : `${src.kind}:${src.uri ?? ''}`;
    // A process with no recorded source (tests, legacy rows) is named by its session.
    return proc?.sessionManagerId ?? null;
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

    for (const id of desktopStore.takeEndedAgents()) recheckAcp(overlayStates.values(), id);
    for (const back of desktopStore.takeOwnersBack()) recheckOwned(overlayStates.values(), back.processId, back.sessionManagerId);
    for (const desktop of currentDesktops) {
      if (!overlayStates.has(desktop.id)) {
        addOverlay(desktop.id);
      }

      // Reopen agent chats that outlived the GUI. The store publishes these during restore
      // (it cannot reach overlay state, which lives in this context) and `take` clears the
      // entries, so each chat is reopened once even though this effect reruns on every desktop
      // change. Every survivor gets its own slot — see applyAgentRestore.
      for (const restore of desktopStore.takePendingAgentRestores(desktop.id)) {
        const overlay = overlayStates.get(desktop.id)!;
        const slot = applyAgentRestore(overlay, restore);
        if (slot) linkRestoredChat(desktop.id, overlay, slot, restore.sessionId);
      }

      // Reopen recorded editor/viewer overlays. Bindings, so there was nothing to verify —
      // the file is re-read on open, and a restored draft comes back as the unsaved buffer.
      for (const restore of desktopStore.takePendingOverlayRestores(desktop.id)) {
        const overlay = overlayStates.get(desktop.id)!;
        if (restore.kept) {
          restoreKeptDraft(desktop.id, restore);
        } else if (restore.kind === 'editor') {
          // The round it answered, linked again before it opens (so its re-recorded row keeps it).
          if (restore.round) editRounds.restore(desktop.id, restore.path, restore.round);
          // Restored, not opened: the startup focus is the desktop's one target, not each layer.
          openEditor(overlay, restore.path, {
            draft: restore.draft, ownerProcessId: restore.ownerProcessId ?? null, identity: restore.identity, focus: false
          });
        } else {
          openViewer(overlay, restore.path, { ownerProcessId: restore.ownerProcessId ?? null, focus: false });
        }
      }
    }

    _activeOverlay = did ? overlayStates.get(did) ?? null : null;

    // A detached desktop's chats stopped listening when its tab unmounted. Drop the slots (never
    // `close()` — the agents keep running) so reattach reopens them through restore, which
    // re-attaches and replays what they missed.
    for (const id of overlaysToRelease(overlayStates.keys(), currentDesktops, desktopStore.detachedDesktops)) {
      overlayStates.get(id)!.releaseChats();
    }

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
      overlay.closeAllChats();
      removeOverlay(id);
      // A pending draft debounce (updateEditorBuffer) outlives the overlay it was scheduled
      // against: nothing else clears it, so it fires after the desktop is gone and sends
      // desktop:recordAttachment for an id the layout no longer has.
      const draftTimerId = `editor:${id}`;
      const timer = draftTimers.get(draftTimerId);
      if (timer !== undefined) {
        clearTimeout(timer);
        draftTimers.delete(draftTimerId);
      }
    }
  });

  /**
   * Gives a chat the `agent` process that presents it. A new chat gets a new process in front, as
   * a new terminal does. A thread (`threadTitle`) goes behind: the user is still in the chat it came from.
   */
  function linkNewChat(desktopId: string | undefined, overlay: DesktopOverlayState, slot: AgentChatSlot, threadTitle?: string): void {
    telemetryStore.note(`agent.${slot.kind}`);
    if (!desktopId) return;
    const index = Math.max(0, overlay.chatsOf(slot.kind).findIndex((s) => s.id === slot.id));
    const processId = desktopStore.addAgentProcess(desktopId, {
      kind: slot.kind, name: threadTitle ?? agentChatLabel(slot, index), foreground: threadTitle === undefined
    });
    if (processId) overlay.setChatProcess(slot.id, processId);
  }

  /**
   * A restored chat goes back INTO the agent process that presented it — the row restore brought
   * back, found by the chat id it recorded — so its tab position, foreground, split and dock state
   * are what the user left. A chat with no such row (recorded before chats were processes, or its
   * row was lost) gets a new process behind the current foreground.
   */
  function linkRestoredChat(
    desktopId: string, overlay: DesktopOverlayState, slot: AgentChatSlot, chatId: string
  ): void {
    const desktop = desktopStore.desktops.find((d) => d.id === desktopId);
    const unclaimed = (desktop?.processes ?? []).filter((p) =>
      p.type === 'agent' && !overlay.chatForProcess(p.id));
    // Its own row by chat id; else a row of its kind that never learned its chat id (the GUI went
    // away before the bind was recorded) — reusing that beats a second tab for the same chat.
    const row = unclaimed.find((p) => p.agentChatId === chatId)
      ?? unclaimed.find((p) => !p.agentChatId && p.agentKind === slot.kind);
    if (row) {
      overlay.setChatProcess(slot.id, row.id);
      if (agentProcesses.takeRestoredFront(desktopId, row.id, desktop?.foregroundProcessId ?? null)) {
        desktopStore.foregroundProcess(desktopId, row.id);
      }
      return;
    }
    const index = Math.max(0, overlay.chatsOf(slot.kind).findIndex((s) => s.id === slot.id));
    const processId = desktopStore.addAgentProcess(desktopId, {
      kind: slot.kind, name: agentChatLabel(slot, index), chatId, foreground: false
    });
    if (processId) overlay.setChatProcess(slot.id, processId);
  }

  // Ending an agent process (its tab's ×, a kill) ends its chat.
  $effect(() => agentProcesses.registerCloser((desktopId, processId) => {
    const overlay = overlayStates.get(desktopId);
    const slot = overlay?.chatForProcess(processId);
    if (overlay && slot) overlay.closeChat(slot.kind, slot.id);
  }));

  // A chat with nothing behind it goes with one press, and its host keeps the conversation: closing it is not ending it.
  $effect(() => {
    const slotOf = (desktopId: string, processId: string) => overlayStates.get(desktopId)?.chatForProcess(processId);
    const recordOf = (desktopId: string, processId: string) => slotOf(desktopId, processId)?.session.sessionId
      ?? desktopStore.desktops.find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId)?.agentChatId;
    return agentProcesses.registerDeadChats({
      has(desktopId, processId) {
        const session = slotOf(desktopId, processId)?.session;
        if (!session || session.isConnected || session.isStarting || session.agentMayRun) return false;
        // Not reached since a reload: its agent may well run.
        const recordId = recordOf(desktopId, processId);
        if (recordId && interruptions.reasonFor(recordId) === 'unverified') return false;
        const host = typeof session.init?.sessionManagerId === 'string'
          ? sessionManagerStore.getSessionManager(session.init.sessionManagerId)?.state : undefined;
        return host === 'connected' || host === 'retired';
      },
      dismiss(desktopId, processId) {
        const slot = slotOf(desktopId, processId);
        if (!slot) return;
        const recordId = recordOf(desktopId, processId);
        slot.session.keepOnHost = true;
        overlayStates.get(desktopId)?.closeChat(slot.kind, slot.id);
        if (recordId) send('desktop:forgetAttachment', { id: recordId });
      }
    });
  });

  // A chat's id is known once it binds (`*:created`, or the /claude spawn); its process records it
  // so a reload reopens the chat into the same process. Driven by the (reactive) desktop list, not
  // by `overlayStates`: that is a plain Map, so an effect whose first run found it empty tracked
  // nothing and never ran again — no chat id was ever recorded, and every reload duplicated the
  // agent processes. bindAgentChat is idempotent, so re-running on a process change is harmless.
  $effect(() => {
    for (const desktop of desktopStore.desktops) {
      const overlay = overlayStates.get(desktop.id);
      if (!overlay) continue;
      for (const slot of overlay.allChats()) {
        const chatId = slot.session.sessionId;
        if (slot.processId && chatId) desktopStore.bindAgentChat(desktop.id, slot.processId, chatId);
      }
    }
  });

  function handlePtyRequest(overlay: DesktopOverlayState, event: PtyRequestEvent, opts: { focus?: boolean } = {}): void {
    if (event.type === 'edit') {
      if (event.args.length > 0) {
        const desktop = desktopStore.desktops.find((d) => d.id === desktopIdFor(overlay));
        const owner = desktop?.processes.find((p) =>
          event.sessionManagerId ? p.sessionManagerId === event.sessionManagerId
            : event.psSessionId ? p.sessionId === event.psSessionId : p.id === desktop.foregroundProcessId);
        openEditor(overlay, event.args[0], { ownerProcessId: event.ownerProcessId ?? owner?.id ?? null, focus: opts.focus });
      }
    } else if (event.type === 'claude' || event.type === 'acp') {
      // Always a NEW chat beside any already open of the kind — never `open()` on the one on
      // screen, which reset it and orphaned its running agent.
      const desktop = desktopStore.desktops.find((d) => d.id === desktopIdFor(overlay));
      const ownerProcessId = event.ownerProcessId ?? (event.sessionManagerId
        ? desktop?.processes.find((p) => p.sessionManagerId === event.sessionManagerId)?.id
        : desktop?.foregroundProcessId) ?? null;
      // Read at the press: the chat sends it with its create (user-open.ts). A chat an agent opened (no focus) carries none.
      const asked = opts.focus === false && !event.thread ? {} : userOpened();
      let slot: AgentChatSlot;
      if (event.type === 'claude') {
        slot = overlay.openChat('claude',
          { args: event.args, initialPrompt: event.initialPrompt, sessionManagerId: event.sessionManagerId, ...asked,
            ...(event.cwd ? { cwd: event.cwd } : {}),
            ...(event.resumeArgv?.length ? { resumeArgv: event.resumeArgv } : {}),
            ...(event.attachProcessId ? { attachProcessId: event.attachProcessId } : {}),
            ...(event.recovered ? { recovered: true } : {}),
            ...(event.thread ? { thread: event.thread } : {}) },
          { ownerProcessId });
      } else {
        // `command` is the CLI the ACP pipe attaches to (`/acp opencode`). Dropping it here
        // silently ran the default agent no matter which one the user named.
        slot = overlay.openChat('acp', {
          command: event.command,
          initialPrompt: event.initialPrompt,
          sessionManagerId: event.sessionManagerId,
          ...asked,
          ...(event.cwd ? { cwd: event.cwd } : {}),
          ...(event.permission ? { permission: event.permission } : {}),
          ...(event.model ? { model: event.model } : {}),
          ...(event.effort ? { effort: event.effort } : {}),
          ...(event.openedByCaller ? { openedByCaller: true } : {}),
          ...(event.resume ? { resume: true } : {}),
          ...(event.resumeAgentSessionId ? { resumeAgentSessionId: event.resumeAgentSessionId } : {}),
          ...(event.fromList ? { fromList: true } : {}),
          ...(event.attachSessionId ? { attachSessionId: event.attachSessionId } : {})
        }, { ownerProcessId });
      }
      linkNewChat(desktop?.id, overlay, slot, event.thread?.title);
      // Typed `/claude` (or opened from a button): the new chat takes the keyboard when it mounts.
      // A chat an agent opened does not — it shows, rings and waits.
      if (opts.focus !== false && !event.thread) slot.session.requestFocus();
    }
  }

  /**
   * Where focus returns when each layer of a desktop closes. Plain data (element refs plus a
   * description that survives a re-render), never reactive state. Weak: an overlay state that is
   * dropped takes its entries with it.
   */
  type FocusLayer = 'editor' | 'viewer' | 'database';
  const focusReturns = new WeakMap<DesktopOverlayState, Partial<Record<FocusLayer, FocusReturn | null>>>();

  /**
   * Record where focus goes back to when `layer` closes. A layer that is already open keeps its
   * first record: opening the viewer on another file from inside the viewer (a document's link)
   * must still return to the row the viewer was first opened from.
   */
  function noteFocusReturn(overlay: DesktopOverlayState, layer: FocusLayer, alreadyOpen: boolean, explicit?: Element | null): void {
    const entries = focusReturns.get(overlay) ?? {};
    if (alreadyOpen && entries[layer] !== undefined && explicit === undefined) return;
    entries[layer] = captureFocusReturn(explicit);
    focusReturns.set(overlay, entries);
  }

  function takeFocusReturn(overlay: DesktopOverlayState, layer: FocusLayer): FocusReturn | null {
    const entries = focusReturns.get(overlay);
    const target = entries?.[layer] ?? null;
    if (entries) delete entries[layer];
    return target;
  }

  /**
   * Focus back to what opened the layer — the row, the button, the menu's opener — or, when that
   * is gone or was nothing, the desktop's foreground process (its command input, terminal or chat;
   * center-focus.svelte.ts). This is the one place every overlay close returns focus, so a widget
   * gets it back without doing anything itself.
   */
  function returnFocus(overlay: DesktopOverlayState, layer: FocusLayer): void {
    const target = takeFocusReturn(overlay, layer);
    // Only when the keyboard was in a layer (the one closing, or the root of one that covered the
    // input) or nowhere. An agent's `editor close` while the user types elsewhere must not pull the
    // keyboard to the input (docs/features/focus.md §c).
    const active = typeof document === 'undefined' ? null : document.activeElement;
    if (active && !focusIsLost(active) && !active.closest('.overlay-layer:not(.terminal-layer)')) return;
    tick().then(() => {
      if (restoreFocusReturn(target)) return;
      const desktopId = desktopIdFor(overlay);
      if (desktopId) centerFocus.request(desktopId);
      else overlay.terminalRef?.focusInput();
    });
  }

  /** The host the edited file is on: its owner's, or the one it was read from once the owner is gone. */
  function editedHost(desktopId: string | undefined, overlay: DesktopOverlayState): string | null {
    return hostKeyFor(desktopId, overlay.editorOwnerProcessId) ?? overlay.editorIdentity?.hostKey ?? null;
  }

  /**
   * The editor's file goes, by a close or by another file taking its place. A Program Edit round it was answering ends
   * (edit-rounds), unless the file that comes is the next round's: that one has ended it, and is linked already.
   */
  function leaveEditedFile(desktopId: string | undefined, overlay: DesktopOverlayState, forRound = false): void {
    if (!overlay.editingFilePath) return;
    if (!forRound) editRounds.closed(desktopId, overlay.editingFilePath);
    // Unsaved edits are kept, never dropped and never asked about (panel-close.ts).
    if (desktopId && overlay.editorDirty && overlay.editorContent !== null) {
      keepDraft({
        desktopId,
        path: editedFile(overlay) ?? overlay.editingFilePath,
        host: editedHost(desktopId, overlay),
        draft: overlay.editorContent,
        identity: overlay.editorIdentity && { ...overlay.editorIdentity, savedAs: undefined },
        ownerProcessId: overlay.editorOwnerProcessId
      });
    }
  }

  function closeEditor(overlay: DesktopOverlayState, opts: { back?: boolean } = {}): void {
    leaveEditedFile(desktopIdFor(overlay), overlay);
    const returnsTo = opts.back ? overlay.editorReturnsTo : null;
    overlay.editorReturnsTo = null;
    overlay.editingFilePath = null;
    overlay.editorOwnerProcessId = null;
    overlay.editorContent = null;
    overlay.editorDirty = false;
    overlay.editorIdentity = null;
    const desktopId = desktopIdFor(overlay);
    if (desktopId) forgetOverlay(desktopId, 'editor');
    // Opened from a viewer's folder view: show that folder again, as closing a file the viewer
    // itself opened would. Focus stays with the viewer, so the editor's own return is dropped.
    const back = returnsTo?.at(-1);
    if (returnsTo && back) {
      takeFocusReturn(overlay, 'editor');
      if (overlay.viewerFilePath === null) {
        // showViewer, not openViewer: the viewer's own focus return (the row it was first opened
        // from) was kept while the editor was up, and must not be overwritten now
        overlay.viewerBack = returnsTo.slice(0, -1);
        showViewer(overlay, back.path, back.ownerProcessId, back.host);
      }
      return;
    }
    returnFocus(overlay, 'editor');
  }

  function closeViewer(overlay: DesktopOverlayState, opts: { all?: boolean; back?: boolean } = {}): void {
    // Back: a file opened from inside the viewer goes back to the folder it was opened from. Close
    // closes outright, whatever it was opened from.
    if (!opts.back) overlay.viewerBack = [];
    const back = overlay.viewerBack.at(-1);
    if (back) {
      overlay.viewerBack = overlay.viewerBack.slice(0, -1);
      showViewer(overlay, back.path, back.ownerProcessId, back.host);
      return;
    }
    overlay.viewerFilePath = null;
    overlay.viewerOwnerProcessId = null;
    overlay.viewerHost = null;
    overlay.viewerCache = null;
    overlay.viewerBinding += 1;
    const desktopId = desktopIdFor(overlay);
    if (desktopId) forgetOverlay(desktopId, 'viewer');
    returnFocus(overlay, 'viewer');
  }

  function viewerBackTo(overlay: DesktopOverlayState): string | null {
    return overlay.viewerFilePath !== null ? overlay.viewerBack.at(-1)?.path ?? null : null;
  }

  function editorBackTo(overlay: DesktopOverlayState): string | null {
    return overlay.editingFilePath !== null ? overlay.editorReturnsTo?.at(-1)?.path ?? null : null;
  }

  // --- Drafts kept by a closed editor ----------------------------------------------------------
  //
  // Closing an editor over unsaved edits used to ask "Close anyway?" and then drop them. They are
  // kept instead (panel-close.ts): one record per (desktop, host, path) on the desktop, kind
  // `editor` with `payload.kept` — the user's unsaved text, as the open editor's own row is — handed
  // back as the buffer when that file is opened again, and its record forgotten then. A draft too
  // large to record (MAX_PERSISTED_DRAFT_CHARS) is kept for this page's life, as an open one is.

  interface KeptDraft {
    desktopId: string;
    path: string;
    host: string | null;
    draft: string;
    identity: EditorFileIdentity | null;
    ownerProcessId: string | null;
  }

  const keptDrafts = new Map<string, KeptDraft>();

  /** A short stable hash (FNV-1a), so the record id never carries a path. */
  function hashOf(text: string): string {
    let h = 0x811c9dc5;
    for (let i = 0; i < text.length; i++) {
      h ^= text.charCodeAt(i);
      h = Math.imul(h, 0x01000193);
    }
    return (h >>> 0).toString(16).padStart(8, '0');
  }

  /** One record a file: the same path on two hosts is two. */
  function keptDraftId(kept: Pick<KeptDraft, 'desktopId' | 'path' | 'host'>): string {
    return `editor-kept:${kept.desktopId}:${hashOf(kept.path)}${kept.host ? `:${hashOf(kept.host)}` : ''}`;
  }

  function keepDraft(kept: KeptDraft): void {
    const { desktopId } = kept;
    const id = keptDraftId(kept);
    keptDrafts.set(id, kept);
    if (kept.draft.length > MAX_PERSISTED_DRAFT_CHARS) return;
    sendLayoutCommand('desktop:recordAttachment', {
      desktopId,
      id,
      kind: 'editor',
      command: null,
      ownerProcessId: kept.ownerProcessId,
      sourceKind: null,
      sourceUri: null,
      payload: { path: kept.path, ...identityPayload(kept.identity), draft: kept.draft, kept: true }
    });
  }

  /**
   * The draft of this file: the one kept for this host, else one whose own host is not known (kept before its file had
   * loaded). Never one known to be another host's. Asked without a host, as after a reload that has not met the owner
   * yet: the file's only draft; of several, none that names a host.
   */
  function takeKeptDraft(desktopId: string, host: string | null, path: string): KeptDraft | undefined {
    const ofFile = [...keptDrafts].filter(([, k]) => k.desktopId === desktopId && k.path === path);
    const [id, kept] = ofFile.find(([, k]) => k.host === host) ?? ofFile.find(([, k]) => !k.host)
      ?? (!host && ofFile.length === 1 ? ofFile[0] : []);
    if (!id || !kept) return undefined;
    keptDrafts.delete(id);
    send('desktop:forgetAttachment', { id });
    return kept;
  }

  function restoreKeptDraft(desktopId: string, restore: PendingOverlayRestore): void {
    if (restore.kind !== 'editor' || typeof restore.draft !== 'string') return;
    const host = restore.identity?.hostKey ?? null;
    // Under the id it was recorded as, so that opening the file forgets that record.
    keptDrafts.set(restore.attachmentId ?? keptDraftId({ desktopId, path: restore.path, host }), {
      desktopId, path: restore.path, host, draft: restore.draft, identity: restore.identity ?? null,
      ownerProcessId: restore.ownerProcessId ?? null
    });
  }

  function switchViewerToEditor(overlay: DesktopOverlayState, filePath: string): void {
    const ownerProcessId = overlay.viewerOwnerProcessId;
    const handed = takeFocusReturn(overlay, 'viewer');
    // A file the viewer opened from a folder: the editor goes back to that folder when it closes.
    const back = overlay.viewerBack;
    overlay.viewerBack = [];
    overlay.viewerFilePath = null;
    overlay.viewerOwnerProcessId = null;
    overlay.viewerHost = null;
    overlay.viewerCache = null;
    overlay.viewerBinding += 1;
    const desktopId = desktopIdFor(overlay);
    if (desktopId) forgetOverlay(desktopId, 'viewer');
    openEditor(overlay, filePath, { ownerProcessId });
    overlay.editorReturnsTo = back.length > 0 ? back : null;
    // Focus goes back to the row the viewer was opened from: through the viewer when the editor
    // returns to it, else straight from the editor.
    const entries = focusReturns.get(overlay) ?? {};
    if (back.length > 0) entries.viewer = handed;
    else entries.editor = handed;
    focusReturns.set(overlay, entries);
  }

  /**
   * Open the file editor on `filePath`. A buffer that belongs to another file is left as closing it would.
   *
   * The counterpart to openViewer, and the entry point `/edit` already reaches through
   * handlePtyRequest. It exists because ObjectTable's "Edit" action had no way in: it sent a
   * `file:edit` message that no handler has ever registered, so the action silently did nothing.
   */
  function openEditor(
    overlay: DesktopOverlayState, filePath: string,
    opts: {
      draft?: string; ownerProcessId?: string | null; identity?: EditorFileIdentity; returnFocus?: Element | null;
      line?: number; column?: number; fromViewer?: boolean; focus?: boolean; forRound?: boolean;
    } = {}
  ): void {
    noteFocusReturn(overlay, 'editor', overlay.editingFilePath !== null, opts.returnFocus);
    centerFocus.noteOpen(desktopIdFor(overlay), 'editor', opts.focus !== false);
    telemetryStore.note('panel.editor');
    // From a viewer's folder view: the viewer gives way to the editor and comes back when it closes.
    if (opts.fromViewer && overlay.viewerFilePath !== null) {
      // the viewer's focus return is KEPT: the viewer comes back when the editor closes
      const back = [...overlay.viewerBack, { path: overlay.viewerFilePath, ownerProcessId: overlay.viewerOwnerProcessId, host: overlay.viewerHost }];
      overlay.viewerBack = [];
      overlay.viewerFilePath = null;
      overlay.viewerOwnerProcessId = null;
      overlay.viewerHost = null;
      overlay.viewerCache = null;
      overlay.viewerBinding += 1;
      const vd = desktopIdFor(overlay);
      if (vd) forgetOverlay(vd, 'viewer');
      overlay.editorReturnsTo = back;
    } else if (overlay.editingFilePath === null) {
      overlay.editorReturnsTo = null;
    }
    const desktopId = desktopIdFor(overlay);
    const desktop = desktopStore.desktops.find((d) => d.id === desktopId);
    const ownerProcessId = opts.ownerProcessId !== undefined
      ? opts.ownerProcessId : desktop?.foregroundProcessId ?? null;
    // The buffer belongs to the FILE, identified by (host, path): reopening the same path
    // through another process on the SAME host (the file tree with another tab in front)
    // rebinds the owner and keeps the dirty edits — resetting them silently discarded the
    // user's work. The same path string on a DIFFERENT host is a different file, and the
    // buffer does not travel there.
    const host = hostKeyFor(desktopId, ownerProcessId);
    // The owner is gone and the same one is named again: which host that was is not known any more, but it is the same.
    const sameOwnerGone = host === null && ownerProcessId === overlay.editorOwnerProcessId;
    const sameHost = editedHost(desktopId, overlay) === host || sameOwnerGone;
    // Saved as another file since: the name it was opened under is a file of its own again.
    const backToFirst = sameHost && overlay.editingFilePath === filePath && editedFile(overlay) !== filePath;
    if (editedFile(overlay) !== filePath || !sameHost) {
      // Back to the first file: the program that waits for it goes on waiting.
      leaveEditedFile(desktopId, overlay, opts.forRound || backToFirst);
      // The name on the editor does not change, so it would not start afresh by itself.
      if (backToFirst) overlay.editorGeneration += 1;
      overlay.editorContent = null;
      overlay.editorDirty = false;
      overlay.editorIdentity = null;
    } else if (!overlay.editorDirty && overlay.editorIdentity && opts.identity === undefined
        && !isAbsoluteHostPath(filePath)) {
      // The same RELATIVE path again, nothing unsaved: the user is naming a file from wherever
      // the session is now, so resolve it afresh rather than keep showing what the path meant
      // when it was first opened. A dirty buffer keeps its pin — its edits belong to the file
      // they were made against, never to whatever the path names after a `cd`.
      overlay.editorContent = null;
      overlay.editorIdentity = null;
      overlay.editorGeneration += 1;
    }
    // The new file, opened by its own name: the program waiting for the first one hears that the editor left it.
    else if (overlay.editingFilePath !== filePath && !opts.forRound) editRounds.closed(desktopId, overlay.editingFilePath);
    overlay.editorOwnerProcessId = ownerProcessId;
    overlay.editingFilePath = filePath;
    overlay.editorJump = opts.line && opts.line > 0
      ? { line: opts.line, column: opts.column, seq: (overlay.editorJump?.seq ?? 0) + 1 }
      : null;
    // A draft this file's editor kept when it closed comes back as the buffer (panel-close.ts).
    if (desktopId && opts.draft === undefined && !overlay.editorDirty) {
      const kept = takeKeptDraft(desktopId, host, filePath);
      if (kept) opts = { ...opts, draft: kept.draft, ...(opts.identity === undefined && kept.identity ? { identity: kept.identity } : {}) };
    }
    if (opts.identity !== undefined) {
      // A restored pin is only good on the host it was made on. One recorded for another host
      // is dropped, which leaves any draft unverified: the editor then asks before saving.
      const recorded = opts.identity.hostKey ?? null;
      overlay.editorIdentity = recorded && host && recorded !== host
        ? null
        : { ...opts.identity, hostKey: recorded ?? host };
    }
    // A restored draft becomes the buffer, not the file: FileEditor prefers savedContent when
    // savedDirty, so the user's unsaved edits reappear exactly where the reload cut them off.
    if (opts.draft !== undefined) {
      overlay.editorContent = opts.draft;
      overlay.editorDirty = true;
    }
    // The recorded attachment must carry the kept buffer too — `{path}` alone would make the
    // next reload come back without the edits we just chose to keep.
    const draftForRecord = opts.draft
      ?? (overlay.editorDirty ? overlay.editorContent ?? undefined : undefined);
    if (desktopId) recordOverlay(desktopId, 'editor', filePath, draftForRecord);
  }

  /**
   * Open the viewer on `filePath`, bound to the process it was opened from (default: the
   * desktop's foreground process) — never to whichever tab is active when it later loads. A
   * different file OR owner is a different resource, so the resolved-viewer cache is dropped.
   */
  function openViewer(
    overlay: DesktopOverlayState, filePath: string,
    opts: { ownerProcessId?: string | null; returnFocus?: Element | null; host?: ViewerHost | null; fromViewer?: boolean; focus?: boolean } = {}
  ): void {
    noteFocusReturn(overlay, 'viewer', overlay.viewerFilePath !== null, opts.returnFocus);
    centerFocus.noteOpen(desktopIdFor(overlay), 'viewer', opts.focus !== false);
    telemetryStore.note('panel.viewer');
    const desktopId = desktopIdFor(overlay);
    const desktop = desktopStore.desktops.find((d) => d.id === desktopId);
    const ownerProcessId = opts.ownerProcessId !== undefined
      ? opts.ownerProcessId : desktop?.foregroundProcessId ?? null;
    if (overlay.viewerFilePath === null) overlay.viewerBack = [];
    else if (opts.fromViewer && (overlay.viewerFilePath !== filePath || overlay.viewerOwnerProcessId !== ownerProcessId)) {
      overlay.viewerBack = [...overlay.viewerBack, { path: overlay.viewerFilePath, ownerProcessId: overlay.viewerOwnerProcessId, host: overlay.viewerHost }];
    } else if (!opts.fromViewer) overlay.viewerBack = [];
    showViewer(overlay, filePath, ownerProcessId, opts.host);
  }

  /** Point the open viewer at a file, keeping its focus return and back stack as they are. */
  function showViewer(
    overlay: DesktopOverlayState, filePath: string, ownerProcessId: string | null, host?: ViewerHost | null
  ): void {
    const desktopId = desktopIdFor(overlay);
    // The file's host: the one the caller named, else the owner's (on any desktop: a terminal moves),
    // else — the same owner as now — the host already known. What the viewer reads through when its
    // owner is gone or has not connected (viewer-owner.ts), never this machine for a remote file.
    const owner = ownerProcessId
      ? desktopStore.desktops.flatMap((d) => d.processes).find((p) => p.id === ownerProcessId) ?? consoleStore.shellRow(ownerProcessId)
      : undefined;
    const named = host?.uri && host.kind !== 'local' ? { kind: host.kind, uri: host.uri } : undefined;
    const fromOwner = viewerSourceOf(owner);
    const nextHost = named ?? (fromOwner?.uri ? { kind: fromOwner.kind, uri: fromOwner.uri } : undefined)
      ?? (ownerProcessId && ownerProcessId === overlay.viewerOwnerProcessId ? overlay.viewerHost : null);
    if (overlay.viewerFilePath !== filePath || overlay.viewerOwnerProcessId !== ownerProcessId) {
      overlay.viewerCache = null;
      // A save from the viewer being torn down for this is about the previous file.
      overlay.viewerBinding += 1;
    }
    overlay.viewerHost = nextHost ?? null;
    overlay.viewerOwnerProcessId = ownerProcessId;
    overlay.viewerFilePath = filePath;
    if (desktopId) recordOverlay(desktopId, 'viewer', filePath);
  }

  /**
   * `/view README.md` names a file relative to where the session WAS. The host answers with the
   * absolute path it opened, and from then on that is the viewer's identity: a reload restores
   * that file, not whatever `README.md` means in the directory the session has moved to since.
   * Same file, same owner — so unlike openViewer this keeps the cache (the keyed remount it
   * causes then renders from the cache instead of asking again).
   */
  function pinViewerPath(overlay: DesktopOverlayState, resolvedPath: string): void {
    if (!overlay.viewerFilePath || !resolvedPath || overlay.viewerFilePath === resolvedPath) return;
    overlay.viewerFilePath = resolvedPath;
    const desktopId = desktopIdFor(overlay);
    if (desktopId) recordOverlay(desktopId, 'viewer', resolvedPath);
  }

  /**
   * The database browser mirrors openEditor: one per desktop, bound to (session, path).
   *
   * NOT persisted across a reload, unlike the editor and viewer: nothing is recorded in
   * desktop_attachments for it. Its whole state is a daemon connection that dies with the page
   * anyway (closed on unmount, or reclaimed by the daemon's idle sweep when a reload could not
   * send db:close), and a restored browser would only re-run connect → schema, which one `/db`
   * does too. Revisit if a browser grows state worth keeping (query history, a draft).
   *
   * The session is the owning SESSION-MANAGER id — `db:*` routes on
   * `RequestIds.RoutingSessionId` — never the PTY-space sessionId; null means local. It is bound
   * through the owning desktop PROCESS (`ownerProcessId`), which survives a reconnect that mints
   * a new session-manager id; see `databaseSessionResolver`. The owner is the one given, else the
   * process holding the given session-manager id (this desktop first), else — when no session was
   * named at all — the foreground process. An explicit null (local) session has no owner.
   */
  function openDatabase(
    overlay: DesktopOverlayState,
    path: string,
    opts: { sessionManagerId?: string | null; ownerProcessId?: string | null; returnFocus?: Element | null } = {}
  ): void {
    noteFocusReturn(overlay, 'database', overlay.database !== null, opts.returnFocus);
    centerFocus.noteOpen(desktopIdFor(overlay), 'database');
    telemetryStore.note('panel.database');
    const desktopId = desktopIdFor(overlay) ?? null;
    const desktop = desktopStore.desktops.find((d) => d.id === desktopId);
    const foreground = desktop?.processes.find((p) => p.id === desktop.foregroundProcessId);
    const sessionManagerId = opts.sessionManagerId !== undefined
      ? opts.sessionManagerId : foreground?.sessionManagerId ?? null;
    let ownerProcessId = opts.ownerProcessId ?? null;
    if (!ownerProcessId && sessionManagerId) {
      const holds = (p: { sessionManagerId?: string }) => p.sessionManagerId === sessionManagerId;
      ownerProcessId = desktop?.processes.find(holds)?.id
        ?? desktopStore.desktops.flatMap((d) => d.processes).find(holds)?.id
        ?? null;
    } else if (!ownerProcessId && opts.sessionManagerId === undefined) {
      ownerProcessId = foreground?.id ?? null;
    }
    overlay.database = { path, sessionManagerId, ownerProcessId, desktopId };
  }

  function closeDatabase(overlay: DesktopOverlayState): void {
    overlay.database = null;
    returnFocus(overlay, 'database');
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
      // The desktop may also have been shut down, leaving an attachment with no desktop row.
      const desktopLive = desktopStore.desktops.some((d) => d.id === desktopId)
        || desktopStore.detachedDesktops.some((d) => d.id === desktopId);
      if (desktopLive && overlay.editingFilePath === path && overlay.editorDirty) {
        recordOverlay(desktopId, 'editor', path, overlay.editorContent ?? content);
      }
    }, DRAFT_PERSIST_DEBOUNCE_MS));
  }

  function updateEditorIdentity(overlay: DesktopOverlayState, identity: EditorFileIdentity): void {
    const desktopId = desktopIdFor(overlay);
    overlay.editorIdentity = {
      ...identity,
      hostKey: identity.hostKey ?? hostKeyFor(desktopId, overlay.editorOwnerProcessId)
    };
    const path = overlay.editingFilePath;
    if (!desktopId || !path) return;
    // Re-record now, not on the next debounce: a baseline that moved (a save) or a path that
    // moved (save as) must be what a reload in the next second finds.
    const draft = overlay.editorDirty && overlay.editorContent !== null
      && overlay.editorContent.length <= MAX_PERSISTED_DRAFT_CHARS
      ? overlay.editorContent : undefined;
    recordOverlay(desktopId, 'editor', path, draft);
  }

  const editorControllers = new WeakMap<DesktopOverlayState, EditorController>();

  function registerEditorController(overlay: DesktopOverlayState, controller: EditorController): () => void {
    editorControllers.set(overlay, controller);
    return () => {
      if (editorControllers.get(overlay) === controller) editorControllers.delete(overlay);
    };
  }

  const manager: OverlayManager = {
    getOrCreateOverlay,
    get activeOverlay() { return _activeOverlay; },
    get nullAiChatSession() { return nullAiChatSession; },
    get overlayStates() { return overlayStates; },
    handlePtyRequest,
    closeEditor,
    editorBackTo,
    closeViewer,
    viewerBackTo,
    restoreKeptDraft,
    switchViewerToEditor,
    openEditor,
    openViewer,
    pinViewerPath,
    openDatabase,
    closeDatabase,
    updateEditorBuffer,
    updateEditorIdentity,
    registerEditorController,
    editorController: (overlay) => editorControllers.get(overlay)
  };

  setContext(OVERLAY_MANAGER_KEY, manager);
  windowManager = manager;
  return manager;
}

/**
 * The current session-manager id of a database browser's binding, read at call time: the owner
 * process's `sessionManagerId` (re-pointed by a reconnect), looked up on its own desktop first,
 * else the id captured at open. Capture the TARGET, not the overlay — the browser's `db:close`
 * runs on unmount, after `overlay.database` has already been cleared.
 */
export function databaseSessionResolver(target: DatabaseOverlayTarget): () => string | null {
  return () => {
    const owner = target.ownerProcessId;
    if (owner) {
      const own = desktopStore.desktops.find((d) => d.id === target.desktopId);
      const process = own?.processes.find((p) => p.id === owner)
        ?? desktopStore.desktops.flatMap((d) => d.processes).find((p) => p.id === owner);
      if (process?.sessionManagerId) return process.sessionManagerId;
    }
    return target.sessionManagerId;
  };
}

/**
 * The session a chat is started again on. The one it was started on, unless that went with its session server: its id
 * reaches nothing any more, and Resume in a window left open was refused with it. Then it is its owner process's, on the
 * same host, once that is connected to the new server.
 */
export async function sessionToRestartOn(chat: { init: AiChatInit | null; ownerProcessId: string | null }): Promise<string | undefined> {
  const started = chat.init?.sessionManagerId as string | undefined;
  const manager = (id: string | undefined) => id ? sessionManagerStore.getSessionManager(id) : undefined;
  const host = (id: string) => { const sm = manager(id); return sm && managerConnectionKey(sm); };
  if (!started || manager(started)?.state !== 'retired' || !chat.ownerProcessId) return started;
  const now = desktopStore.desktops.flatMap((d) => d.processes).find((p) => p.id === chat.ownerProcessId)?.sessionManagerId;
  if (now && host(now) !== host(started)) return started;
  if (now && manager(now)?.state !== 'retired') return now;
  return await desktopStore.rebindProcess(chat.ownerProcessId) ?? started;
}

/** The window's overlay manager for code outside a component, such as a store answering a click. */
export function windowOverlayManager(): OverlayManager | undefined {
  return windowManager;
}

/**
 * Retrieve the overlay manager from a descendant component.
 */
export function getOverlayManager(): OverlayManager {
  return getContext<OverlayManager>(OVERLAY_MANAGER_KEY);
}
