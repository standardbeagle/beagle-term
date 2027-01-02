import { telemetryStore } from './telemetry.svelte';
import { tick } from 'svelte';
import type { DesktopOverlayState, ViewerHost } from './desktop-overlay.svelte';
import type { PendingOverlayRestore } from './desktop-shared';
import { desktopStore } from './desktop.svelte';
import { viewerSourceOf } from './viewer-host-lookup';
import { consoleStore } from './console.svelte';
import { centerFocus } from './center-focus.svelte';
import { send } from './messages';
import { sendLayoutCommand } from './layout-commands';
import { editRounds } from './edit-rounds.svelte';
import { isAbsoluteHostPath } from '$lib/utils/host-path';
import { editedFile, identityPayload, type EditorController, type EditorFileIdentity } from '$lib/utils/editor-file';
import { captureFocusReturn, restoreFocusReturn, type FocusReturn } from '$lib/utils/focus-return';
import { focusIsLost } from '$lib/utils/center-focus';

/**
 * Drafts above this size are not persisted — the layout database is for bindings, not bulk
 * content, and a runaway buffer must not turn every keystroke's debounce into a MB-scale write.
 * The overlay itself still restores; only the oversized draft is lost, as it was before.
 */
const MAX_PERSISTED_DRAFT_CHARS = 1_000_000;

/** How long the editor buffer stays only in memory before the draft is persisted. */
const DRAFT_PERSIST_DEBOUNCE_MS = 1000;

/**
 * The files a desktop has open over its terminals: one editor, one viewer and one database browser. What each shows, the
 * record a reload brings it back from, the drafts a closed editor keeps, and where focus goes when one closes.
 */
export function createOverlayFiles(
  overlayStates: ReadonlyMap<string, DesktopOverlayState>,
  desktopIdFor: (overlay: DesktopOverlayState) => string | undefined
) {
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
   * The host a desktop process's paths belong to. The same path string on another host is a
   * different file, so neither a buffer nor a pinned identity may travel between hosts.
   */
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

  /**
   * A pending draft debounce (updateEditorBuffer) outlives the overlay it was scheduled against: nothing else clears it,
   * so it fires after the desktop is gone and sends desktop:recordAttachment for an id the layout no longer has.
   */
  function desktopGone(desktopId: string): void {
    const draftTimerId = `editor:${desktopId}`;
    const timer = draftTimers.get(draftTimerId);
    if (timer !== undefined) {
      clearTimeout(timer);
      draftTimers.delete(draftTimerId);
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

  return {
    closeEditor, editorBackTo, closeViewer, viewerBackTo, restoreKeptDraft, switchViewerToEditor, openEditor,
    openViewer, pinViewerPath, openDatabase, closeDatabase, updateEditorBuffer, updateEditorIdentity, registerEditorController,
    editorController: (overlay: DesktopOverlayState) => editorControllers.get(overlay),
    desktopGone
  };
}
