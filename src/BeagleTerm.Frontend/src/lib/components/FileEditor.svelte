<script lang="ts">
  import { closePanel } from '$lib/utils/panel-close';
  import { baseName } from '$lib/utils/path-display';
  import { onMount, onDestroy, untrack } from 'svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { EditorView } from '@codemirror/view';
  import { tryRequest } from '$lib/stores/rpc';
  import { onConnectionChange } from '$lib/stores/messages';
  import { LINK_DOWN_CODE } from '$lib/stores/late-delivery';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import { themeStore } from '$lib/theme/theme.svelte';
  import { createCodeView } from './file-editor/code-view';
  import ConflictBar from './file-editor/ConflictBar.svelte';
  import DiskCompare from './file-editor/DiskCompare.svelte';
  import EditorFooter from './file-editor/EditorFooter.svelte';
  import SaveAsForm from './file-editor/SaveAsForm.svelte';
  import SaveToComputer from './file-editor/SaveToComputer.svelte';
  import { EditorBuffer } from './editor-buffer.svelte';
  import { isAbsoluteHostPath } from '$lib/utils/host-path';
  import {
    ABSENT_VERSION, conflictFromReply, describeEncoding,
    readOnlyMessage, restoredDraftConflict, sameText,
    type EditorConflict, type EditorController, type EditorFileIdentity, type FileReadReply, type FileWriteReply
  } from '$lib/utils/editor-file';

  interface Props {
    filePath: string;
    sessionId?: string | null;
    savedContent?: string | null;
    savedDirty?: boolean;
    /** The file this editor was pinned to by an earlier read (a remount, or a restore). */
    identity?: EditorFileIdentity | null;
    onClose?: () => void;
    onSave?: (filePath: string) => void;
    onBufferChange?: (content: string, dirty: boolean) => void;
    /** The pinned file changed: first resolved, a save moved its baseline, or save-as moved it. */
    onIdentity?: (identity: EditorFileIdentity) => void;
    /** Put the cursor on this 1-based line once the file is open; a new `seq` is a new jump. */
    jump?: { line: number; column?: number; seq: number } | null;
    /**
     * Hands the overlay manager this editor's controller while it is mounted (`window.call editor
     * write|save`); returns the unregister.
     */
    controller?: (c: EditorController) => () => void;
    /**
     * The editor answers a Program Edit round (edit-rounds): a conflict then also offers to end the round as a
     * conflict, keeping the draft here, instead of only overwriting or reloading.
     */
    answersRound?: boolean;
    /** A conflict was raised (true) or settled — reloaded, overwritten, saved (false). */
    onConflict?: (standing: boolean) => void;
    /** The user ended the round from the conflict: the program hears `conflict`; the editor stays, over the draft. */
    onEndRound?: () => void;
  }

  let {
    filePath, sessionId, savedContent, savedDirty, identity, onClose, onSave, onBufferChange, onIdentity, jump,
    controller, answersRound = false, onConflict, onEndRound
  }: Props = $props();

  let editorContainer: HTMLDivElement;
  let editorView: EditorView | null = $state(null);
  const code = createCodeView();
  let unsubTheme: (() => void) | null = null;
  // Aborted on destroy so an in-flight read/write settles with the component (cleanup-on-destroy).
  const lifetime = new AbortController();
  let isLoading = $state(true);
  let isSaving = $state(false);
  const buffer = untrack(() => new EditorBuffer(savedContent, savedDirty));
  let hasChanges = $derived(buffer.dirty);
  let error = $state<string | null>(null);
  let mounted = $state(false);

  // --- What file this is (B03), what it was (B04), how it is stored (B09) ----------------------
  //
  // Seeded from the overlay's pin, which outlives this component. Read once at construction:
  // later identity props are this editor's own onIdentity coming back round, never a retarget.
  const pin = untrack(() => identity ?? null);
  /** Absolute path on the session's host. Every read and save after the first goes HERE — a
   * relative `filePath` is resolved exactly once, by the daemon, against the cwd of that moment. */
  let pinnedPath = $state<string | null>(pin?.resolvedPath ?? null);
  let savedAs = pin?.savedAs === true;
  /** Version of the disk content the buffer is based on; every save is conditional on it. */
  let baseVersion = $state<string | null>(pin?.baseVersion ?? null);
  let textEncoding = $state<string | null>(pin?.textEncoding ?? null);
  let newline = $state<string | null>(pin?.newline ?? null);
  let mixedNewlines = $state(pin?.mixedNewlines ?? false);
  /** Non-null: the file cannot be edited as text (binary, undecodable). Saving is disabled. */
  let readOnlyReason = $state<string | null>(null);
  /** Non-null: a save cannot simply go ahead; the panel offers the choices. The draft is kept. */
  let conflict = $state<EditorConflict | null>(null);
  // Report a conflict raised or settled (untracked: the listener re-records the editor's row, reading overlay state
  // this effect must not come to depend on).
  $effect(() => {
    const standing = conflict !== null;
    untrack(() => onConflict?.(standing));
  });
  /** The disk copy for Compare: null until read; '' with `diskMissing` for a deleted file. */
  let diskContent = $state<string | null>(null);
  let diskMissing = $state(false);
  let comparing = $state(false);
  let saveAsOpen = $state(false);
  let saveAsPath = $state('');
  let saveAsError = $state<string | null>(null);
  /**
   * Whether some read in THIS mount has established what the buffer is based on. A buffer handed
   * in clean was (the remount of a loaded editor); a draft handed in dirty was not — it may have
   * been made against a file that has since changed — so it is checked before any save.
   */
  let verified = untrack(() => savedContent == null || !savedDirty);

  const targetPath = $derived(pinnedPath ?? filePath);
  const readOnly = $derived(readOnlyReason !== null);
  const encodingLabel = $derived(describeEncoding(textEncoding, newline, mixedNewlines));
  // Word wrap (Alt+Z, as in Edit). Per mount: a view preference, not buffer state.
  let wordWrap = $state(false);

  function toggleWordWrap() {
    wordWrap = !wordWrap;
    if (editorView) code.setWordWrap(editorView, wordWrap);
  }

  // Restore can render the binding before its owner reconnects. Start the read when that
  // owner becomes available, without replacing an existing unsaved buffer on reconnect.
  $effect(() => {
    const ownerSessionId = sessionId;
    if (mounted) untrack(() => {
      // A clean baseline seeded at construction (see EditorBuffer) means this mount is a
      // remount of an already-loaded buffer — a desktop switch away and back destroys and
      // recreates this component while the overlay's content survives in memory. Paint it
      // straight from the buffer instead of refetching from disk, which used to flash the
      // spinner on every switch back to an unmodified open editor.
      if (!editorView && buffer.savedContent !== null && !buffer.dirty) {
        isLoading = false;
        createEditor(buffer.content!);
        return;
      }
      if ((!editorView || buffer.savedContent === null) && (ownerSessionId || isLoading)) void loadFile();
    });
  });

  // Get file name from path
  const fileName = $derived(baseName(targetPath));

  function setReadOnly(reason: string | null) {
    readOnlyReason = reason;
    if (editorView) code.setEditable(editorView, reason === null);
  }

  function createEditor(content: string) {
    editorView = code.open(editorContainer, content, {
      path: targetPath, editable: readOnlyReason === null, wordWrap,
      save: () => void saveFile(), saveAs: openSaveAs, close: closeEditor, toggleWordWrap,
      onChange: (text) => {
        buffer.content = text;
        onBufferChange?.(text, buffer.dirty);
      }
    });

    // Re-theme the editor live when the OS light/dark preference flips.
    unsubTheme?.();
    unsubTheme = themeStore.onChange((theme) => {
      if (editorView) code.setTheme(editorView, theme);
    });
  }

  // The jump a code search hit or an entry point asked for. Applied once per seq, after the
  // document is in the view — a line past the end clamps to the last one.
  let appliedJumpSeq = -1;
  $effect(() => {
    const view = editorView;
    const target = jump;
    if (!view || !target || isLoading || target.seq === appliedJumpSeq) return;
    appliedJumpSeq = target.seq;
    const doc = view.state.doc;
    const line = doc.line(Math.min(Math.max(1, target.line), doc.lines));
    const col = Math.max(0, Math.min((target.column ?? 1) - 1, line.length));
    view.dispatch({ selection: { anchor: line.from + col }, scrollIntoView: true });
    view.dispatch({ effects: EditorView.scrollIntoView(line.from + col, { y: 'center' }) });
  });

  // Opened by the user (a click, `/edit`, a search hit): the editor takes the keyboard once the
  // file is in — each time they open it, the same file at a new line included. It used to focus
  // only on a jump, so a plain open left the keyboard in the command input underneath; and a jump
  // an agent asked for (`bctl editor open --line`) took it from wherever the user was typing.
  $effect(() => {
    void centerFocus.openSeq;
    void jump;
    const view = editorView;
    if (!view || isLoading) return;
    untrack(() => {
      if (centerFocus.claimOpen(editorContainer, 'editor')) view.focus();
    });
  });

  /** A file with no session has no host: the backend would take "no session" as this computer and open the same path here. */
  function ownerGone(what: string): { ok: false; error: { message: string; payload: { code: string } } } {
    return { ok: false, error: { message: `The editor owner is not connected. Reconnect it${what}.`, payload: { code: LINK_DOWN_CODE } } };
  }

  /** Read the pinned file, or `path`. The caller unwraps it with `readReply`, in the same turn it resolves. */
  function readDisk(path = targetPath) {
    if (!sessionId) return Promise.resolve(ownerGone(', then retry'));
    // The session id is the whole address. Reading a file must not depend on WHICH kind of
    // session it is — FileMessageHandler resolves the context from sessionId and the channel
    // implementation differs beneath a common interface.
    //
    // This used to also send `sourceKind` and `wslDistro`, neither of which the backend reads.
    // `wslDistro` was the tell that the abstraction had stopped holding: it was derived by
    // stripping the scheme off ANY connection uri, so an SSH session passed `user@host` in a
    // field named for WSL. A transport's identity does not belong in the editor.
    //
    // Correlation and the deadline come from the shared RPC layer. The hand-rolled version here
    // budgeted a fixed 10s of total duration, so opening a large file on a slow link reported
    // "Timeout loading file" for a read that was progressing normally.
    //
    // The path is the PINNED one once known. Sending the relative path again re-resolved it
    // against whatever the session's cwd had become, and saved over a different file (B03).
    return tryRequest<FileReadReply>(
      'file:read',
      { path, sessionId: sessionId ?? undefined },
      { signal: lifetime.signal }
    );
  }

  /** The reply of a settled read; null (with `error` set) when it failed or the editor closed. */
  function readReply(outcome: Awaited<ReturnType<typeof readDisk>>): FileReadReply | null {
    if (lifetime.signal.aborted) return null;
    if (!outcome.ok) {
      error = outcome.error.message;
      return null;
    }
    return outcome.value;
  }

  /** Take the file's identity and representation from a read: what a save will write back. */
  function adoptRead(reply: FileReadReply) {
    // Pin once. A later read was addressed BY the pin, so it cannot move it; an older backend
    // that reports no resolved path pins an absolute path as given, and leaves a relative one
    // unpinned (it then behaves as it always did).
    pinnedPath ??= reply.resolvedPath ?? (isAbsoluteHostPath(filePath) ? filePath : null);
    textEncoding = reply.textEncoding ?? textEncoding;
    newline = reply.newline ?? newline;
    mixedNewlines = reply.mixedNewlines ?? false;
    setReadOnly(reply.editable === false ? readOnlyMessage(reply.unsupportedReason) : null);
  }

  function publishIdentity() {
    if (!pinnedPath) return;
    onIdentity?.({ resolvedPath: pinnedPath, baseVersion, textEncoding, newline, mixedNewlines, ...(savedAs ? { savedAs } : {}) });
  }

  /** Which read counts: one started again when the owner reconnected takes the place of the one before. */
  let reads = 0;

  async function loadFile() {
    if (isSaving) return;
    const mine = ++reads;
    if (!isLoading) saveWanted = null;
    isLoading = true;
    error = null;
    // The draft is usable even when its owner or file cannot be read.
    if (!editorView && buffer.content !== null) createEditor(buffer.content);
    if (!sessionId) {
      isLoading = false;
      saveWanted = null;
      error = 'The editor owner is not connected. Reconnect it, then retry.';
      return;
    }

    const outcome = await readDisk();
    if (lifetime.signal.aborted || mine !== reads) return;
    isLoading = false;
    const reply = readReply(outcome);
    if (!reply) return;

    const disk = reply.content ?? '';
    const diskVersion = reply.version ?? null;
    // The buffer before this read: a draft restored after a reload, kept across a desktop switch,
    // or edited here before a Retry — any of which may have been made against a file that has
    // moved on underneath it. A clean one has nothing to lose and simply takes the disk copy.
    const hadBuffer = buffer.content !== null;
    const wasClean = hadBuffer && !buffer.dirty;
    adoptRead(reply);
    const replaced = wasClean && buffer.content !== disk;
    if (replaced) {
      buffer.saved(disk);
      editorView?.dispatch({ changes: { from: 0, to: editorView.state.doc.length, insert: disk } });
      buffer.content = disk;
    } else {
      // The editor holds LF whatever the file has: a draft that differs only in line endings is what is on disk.
      buffer.read(hadBuffer && sameText(disk, buffer.content!) ? buffer.content! : disk);
    }
    const moved = hadBuffer ? restoredDraftConflict(baseVersion, diskVersion) : null;
    const found = buffer.dirty ? moved : null;
    // The save asked for meanwhile was of a text made before that change: it must not go over it.
    if (moved || replaced) saveWanted = null;
    if (found) {
      // The baseline stays where the draft was made: nothing is decided until the user chooses.
      conflict = found;
      diskContent = disk;
      diskMissing = reply.isNew === true;
    } else {
      baseVersion = diskVersion;
    }
    verified = true;
    if (!editorView) createEditor(buffer.content!);
    publishIdentity();
    onBufferChange?.(buffer.content!, buffer.dirty);
    await saveIfWanted(reply.isNew === true);
  }

  /** The text of a save asked for while a read or another save was still running: written when that ends well. */
  let saveWanted: string | null = null;

  async function saveIfWanted(fileIsNew = false) {
    const text = saveWanted;
    saveWanted = null;
    if (text === null || !sessionId || readOnly || conflict || (text === buffer.savedContent && !fileIsNew)) return;
    await writeBuffer(targetPath, baseVersion, 'save', text);
  }

  /**
   * Saves that ended without an answer that they were written: the link went, or the host's own did. The host may have
   * written one all the same, so the file is read again and compared with what was sent. Kept until that is known.
   * All of them were to replace `expectedVersion`, so at most one was written.
   */
  let unanswered: { path: string; contents: string[]; expectedVersion: string | null; mode: 'save' | 'save-as' } | null = null;

  /**
   * Reads the file of the unanswered save again. When it was written, `wanted` (or the text of a Ctrl+S pressed during
   * the read) is saved on top, unless whoever wanted it `gaveUp` meanwhile. `failure`: that read failed too, so it is
   * still not known.
   */
  async function checkUnanswered(wanted: string | null = null, gaveUp = () => false): Promise<{ saved: boolean; failure?: string }> {
    const write = unanswered;
    if (!write) return { saved: false };
    isSaving = true;
    const outcome = await readDisk(write.path);
    if (lifetime.signal.aborted) return { saved: false };
    isSaving = false;
    // A Save as cancelled meanwhile.
    if (unanswered !== write) return { saved: false };
    if (!outcome.ok) return { saved: false, failure: outcome.error.message };
    const disk = outcome.value;
    const version = disk.version ?? null;
    const found = disk.isNew ? undefined : write.contents.find((sent) => sameText(disk.content ?? '', sent));
    if (found === undefined) {
      // The file as it was before the save: the write may still be on its way, so it is asked again. Anything else is
      // somebody's change, which the next save meets as a conflict.
      if (version !== write.expectedVersion) unanswered = null;
      return { saved: false };
    }
    if (!gaveUp()) saveWanted ??= wanted;
    await written(found, disk.resolvedPath ?? write.path, version, write.mode);
    return { saved: true };
  }

  /** The text of a save asked for during a check that did not end in one. Taken: it is never written later. */
  function takeWanted(): string | null {
    const text = saveWanted;
    saveWanted = null;
    return text;
  }

  /** Outside a save: the link is back, or Retry. */
  async function checkUnansweredAgain(retry = false) {
    if (!unanswered || !sessionId || isSaving || isLoading) return;
    const { mode } = unanswered;
    const { saved, failure } = await checkUnanswered();
    if (saved || lifetime.signal.aborted) return;
    const wanted = takeWanted();
    if (failure) {
      if (retry || wanted !== null) error = failure;
    } else if (conflict || (!retry && wanted === null)) {
      return;
    } else if (wanted !== null && mode === 'save-as') {
      // The path of the Save as was read, not the open file, which is what Ctrl+S means.
      await saveFile(wanted);
    } else if (!unanswered) {
      // Somebody else's text is in the file: the read settles it, and `wanted` must not go over it.
      await loadFile();
    } else if (wanted !== null) {
      await writeBuffer(targetPath, baseVersion, 'save', wanted);
    } else {
      error = null;
    }
  }

  // The owner is back, possibly as another session.
  $effect(() => {
    if (sessionId) untrack(() => void checkUnansweredAgain());
  });

  async function retry() {
    if (unanswered?.mode === 'save') await checkUnansweredAgain(true);
    else await loadFile();
  }

  /** Save the open file, with `wanted`: the text of a Ctrl+S that had to wait. */
  async function saveFile(wanted?: string) {
    if (editorView && !readOnly && (isSaving || isLoading)) saveWanted = editorView.state.doc.toString();
    if (!editorView || isSaving || isLoading || readOnly || conflict) return;
    if (!sessionId) {
      error = 'The editor owner is not connected. Reconnect it before saving.';
      return;
    }
    let text = wanted ?? editorView.state.doc.toString();
    if (unanswered?.mode === 'save') {
      const { saved, failure } = await checkUnanswered(text);
      if (saved || lifetime.signal.aborted) return;
      text = takeWanted() ?? text;
      if (failure) {
        error = failure;
        return;
      }
    }
    // A draft no read has checked yet (its read failed, or it has not happened) is checked now:
    // saving it blind is how a restored draft overwrote a file that had changed while away.
    if (!verified) {
      const read = loadFile();
      // The read ends in this save, or in the text of a later Ctrl+S.
      saveWanted = text;
      await read;
      return;
    }
    await writeBuffer(targetPath, baseVersion, 'save', text);
  }

  /**
   * Write the buffer to `path`, replacing only `expectedVersion` (null: unconditionally — what
   * an explicit overwrite of an unversioned host, or an older backend, means). A conflict is a
   * result, not an error: nothing was written and the draft stays exactly as it is.
   */
  async function writeBuffer(path: string, expectedVersion: string | null, mode: 'save' | 'save-as' = 'save',
    content = editorView?.state.doc.toString()) {
    if (!editorView || content === undefined) return;
    const cancelled = mode === 'save-as' ? saveAsCancelled() : () => false;
    isSaving = true;
    saveWanted = null;
    error = null;
    saveAsError = null;

    // Same as the read: the session id addresses the file, nothing else. The encoding and newline
    // convention are the ones it was read in — CodeMirror hands back LF whatever the file had,
    // and the daemon re-applies them, so a UTF-16 CRLF script stays a UTF-16 CRLF script (B09).
    const payload: Record<string, unknown> = { path, content, sessionId: sessionId ?? undefined };
    if (expectedVersion !== null) payload.expectedVersion = expectedVersion;
    if (textEncoding) payload.textEncoding = textEncoding;
    if (newline) payload.newline = newline;
    const outcome = !sessionId ? ownerGone(' before saving') : await tryRequest<FileWriteReply>('file:write', payload, { signal: lifetime.signal });

    if (lifetime.signal.aborted) return;
    isSaving = false;
    if (cancelled()) {
      // Too late to stop the host, but the editor stays on its own file.
      if (outcome.ok && outcome.value.success === true) {
        notificationStore.showToast('Save as was cancelled too late', `A copy was written to ${outcome.value.path ?? path}`, 'info');
      }
      await saveWantedAfterCancel();
      return;
    }

    if (!outcome.ok) {
      const { payload: refusal } = outcome.error;
      const neverSent = (refusal as { code?: unknown } | undefined)?.code === LINK_DOWN_CODE;
      if (!neverSent) {
        const same = unanswered?.path === path && unanswered.mode === mode && unanswered.expectedVersion === expectedVersion;
        unanswered = { path, contents: [content, ...(same ? unanswered!.contents : [])], expectedVersion, mode };
        if ((await checkUnanswered(content)).saved || lifetime.signal.aborted) return;
        if (cancelled()) {
          await saveWantedAfterCancel();
          return;
        }
      }
      // Said to have failed: not written later, when the text may be another.
      saveWanted = null;
      if (mode === 'save-as') saveAsError = outcome.error.message;
      else error = outcome.error.message;
      return;
    }

    const found = conflictFromReply(outcome.value);
    if (found) {
      // What changed the file may be this editor's own earlier save, which arrived after it was looked for.
      if (unanswered?.mode === mode && unanswered.path === path) {
        const { saved, failure } = await checkUnanswered(content);
        if (saved || lifetime.signal.aborted) return;
        if (cancelled()) {
          await saveWantedAfterCancel();
          return;
        }
        if (failure) {
          // Whose text it is cannot be told, so nobody is asked about it: Retry or the next save looks again.
          saveWanted = null;
          if (mode === 'save-as') saveAsError = failure;
          else error = failure;
          return;
        }
      }
      saveWanted = null;
      if (mode === 'save-as') {
        saveAsError = found.reason === 'exists'
          ? FILE_EXISTS
          : 'That path changed while saving. Choose another path.';
      } else {
        conflict = found;
        diskContent = null;
        comparing = false;
      }
      return;
    }

    // Only an explicit `success: true` is a save. The RPC layer already turns `success: false`
    // into a failure, but a reply that does not say it succeeded used to fall through here with
    // no error, no save and Save still lit — the user could not tell the write had not happened.
    if (outcome.value.success !== true) {
      error = 'The file was not saved — the host did not confirm the write. Your changes are kept.';
      return;
    }
    await written(content, outcome.value.path ?? path, outcome.value.version ?? null, mode);
  }

  /** `content` is in the file at `path`: that is what the buffer is based on now. */
  async function written(content: string, path: string, version: string | null, mode: 'save' | 'save-as') {
    unanswered = null;
    error = null;
    saveAsError = null;
    if (mode === 'save-as' || !pinnedPath) pinnedPath = path;
    if (mode === 'save-as') savedAs = true;
    baseVersion = version;
    conflict = null;
    diskContent = null;
    diskMissing = false;
    comparing = false;
    saveAsOpen = false;
    verified = true;
    buffer.saved(content);
    publishIdentity();
    onBufferChange?.(buffer.content!, buffer.dirty);
    onSave?.(targetPath);
    await saveIfWanted();
  }

  // --- Conflict choices (B04). Each is explicit; none is taken on the user's behalf. -----------

  /** Discard the draft and load what is on disk now. */
  async function reloadFromDisk() {
    if (isSaving || isLoading) return;
    isLoading = true;
    error = null;
    const reply = readReply(await readDisk());
    if (lifetime.signal.aborted) return;
    isLoading = false;
    if (!reply) return;
    unanswered = null;
    const disk = reply.content ?? '';
    adoptRead(reply);
    baseVersion = reply.version ?? null;
    conflict = null;
    diskContent = null;
    diskMissing = false;
    comparing = false;
    saveAsOpen = false;
    verified = true;
    // Baseline first, so the update listener reports the replaced document as clean.
    buffer.saved(disk);
    if (editorView) {
      editorView.dispatch({ changes: { from: 0, to: editorView.state.doc.length, insert: disk } });
    } else {
      buffer.content = disk;
      createEditor(disk);
    }
    publishIdentity();
    onBufferChange?.(buffer.content ?? disk, buffer.dirty);
  }

  /** Show the disk copy beside the draft. Reads it if the conflict did not come with it. */
  async function toggleCompare() {
    if (comparing) { comparing = false; return; }
    if (diskContent === null) {
      error = null;
      const reply = readReply(await readDisk());
      if (lifetime.signal.aborted || !reply) return;
      diskContent = reply.content ?? '';
      diskMissing = reply.isNew === true;
    }
    comparing = true;
  }

  /** Replace the file with the draft: exactly the version the conflict reported, or recreate it. */
  async function overwrite() {
    if (!conflict || isSaving) return;
    const expected = conflict.reason === 'deleted' ? ABSENT_VERSION : conflict.currentVersion;
    conflict = null;
    await writeBuffer(targetPath, expected);
  }

  function openSaveAs() {
    saveAsPath = targetPath;
    saveAsError = null;
    saveAsOpen = true;
  }

  const FILE_EXISTS = 'A file already exists at that path. Choose another path.';

  /** How often a Save as was cancelled. */
  let saveAsCancels = 0;

  /** Tells whether Save as was cancelled since this call: ask after every wait, before anything is written. */
  function saveAsCancelled(): () => boolean {
    const before = saveAsCancels;
    return () => saveAsCancels !== before;
  }

  /** A Ctrl+S pressed while the cancelled Save as was still waiting for the host: it means the open file. */
  async function saveWantedAfterCancel() {
    const text = takeWanted();
    if (text !== null) await saveFile(text);
  }

  /** Cancelled: a copy whose answer was lost may exist, but the editor stays on its own file. */
  function closeSaveAs() {
    saveAsCancels++;
    saveAsOpen = false;
    saveAsError = null;
    if (unanswered?.mode === 'save-as') unanswered = null;
  }

  /**
   * Write the draft to a NEW file. Never replaces one: a file already there is a refusal. Not while the file
   * is being read: that read is about the old file, and would end in an editor that is on the new one.
   */
  async function confirmSaveAs() {
    const path = saveAsPath.trim();
    if (!path || !editorView || isSaving || isLoading) return;
    const text = editorView.state.doc.toString();
    const cancelled = saveAsCancelled();
    let failure: string | undefined;
    // Pressed again after no answer: the file found there may be the one this editor wrote.
    if (unanswered?.path === path) {
      const check = await checkUnanswered(text, cancelled);
      if (check.saved || lifetime.signal.aborted) return;
      failure = check.failure;
    }
    // Still unanswered: that read found no file. Otherwise look first: a refusal whose answer is lost could not be
    // told from a write when the file already there has the same text.
    if (!failure && !cancelled() && !(unanswered?.path === path && unanswered.mode === 'save-as')) {
      isSaving = true;
      const look = await readDisk(path);
      if (lifetime.signal.aborted) return;
      isSaving = false;
      if (!look.ok) failure = look.error.message;
      else if (!look.value.isNew) failure = FILE_EXISTS;
    }
    if (cancelled()) {
      await saveWantedAfterCancel();
      return;
    }
    const latest = takeWanted() ?? text;
    if (failure) {
      saveAsError = failure;
      return;
    }
    await writeBuffer(path, ABSENT_VERSION, 'save-as', latest);
  }

  /**
   * Close, Esc, Ctrl+Q / Ctrl+W: one press, nothing asked (panel-close.ts). Unsaved changes are not
   * lost: the shell keeps the draft (overlay-manager `closeEditor`) and hands it back when this file
   * is opened again.
   */
  function closeEditor() {
    closePanel({ close: () => onClose?.() });
  }

  /**
   * The remote way in: the same buffer and the same saveFile a keystroke reaches, so a CLI's save
   * is checked exactly as Ctrl+S is (unverified draft, conflict, read-only) and never overwrites.
   */
  const remote: EditorController = {
    replace(text) {
      if (!editorView || isLoading) return { ok: false, reason: 'busy', detail: 'the file is still loading' };
      if (readOnly) return { ok: false, reason: 'refused', detail: 'the file cannot be edited as text' };
      // The update listener records the buffer and reports it (onBufferChange), as typing does.
      editorView.dispatch({ changes: { from: 0, to: editorView.state.doc.length, insert: text } });
      return { ok: true };
    },
    async save() {
      if (!editorView || isLoading) return { ok: false, reason: 'busy', detail: 'the file is still loading' };
      if (isSaving) return { ok: false, reason: 'busy', detail: 'a save is already running' };
      if (readOnly) return { ok: false, reason: 'refused', detail: 'the file cannot be saved as text' };
      if (conflict) return { ok: false, reason: 'refused', detail: 'the file changed on disk; resolve it in the window' };
      await saveFile();
      if (lifetime.signal.aborted) return { ok: false, reason: 'failed', detail: 'the editor closed during the save' };
      if (conflict) return { ok: false, reason: 'refused', detail: 'the file changed on disk; resolve it in the window' };
      if (error || buffer.dirty) return { ok: false, reason: 'failed', detail: 'the save did not complete; see the editor' };
      return { ok: true };
    }
  };

  onMount(() => {
    mounted = true;
    const unregister = controller?.(remote);
    const unsubscribe = onConnectionChange(({ status }) => { if (status === 'connected') checkUnansweredAgain(); });
    return () => {
      unsubscribe();
      unregister?.();
    };
  });

  onDestroy(() => {
    // Settles any in-flight read/write so a closed editor stops waiting on a reply it can no
    // longer apply (cleanup-on-destroy rule).
    lifetime.abort();
    unsubTheme?.();
    unsubTheme = null;
    editorView?.destroy();
  });
</script>

<div class="file-editor">
  <div class="editor-header">
    <div class="file-info">
      <span class="file-icon">📝</span>
      <span class="file-path" title={targetPath}>{fileName}</span>
      {#if hasChanges}
        <span class="modified-indicator" title="Unsaved changes">●</span>
      {/if}
      {#if readOnly}
        <span class="readonly-badge" title={readOnlyReason ?? undefined}>read-only</span>
      {/if}
    </div>
    <div class="editor-actions">
      <button
        type="button"
        class="editor-btn save-btn"
        onclick={() => void saveFile()}
        disabled={!hasChanges || isSaving || isLoading || readOnly || conflict !== null}
        title={readOnly ? 'This file cannot be saved as text' : conflict ? 'Resolve the conflict below first' : 'Save (Ctrl+S)'}
      >
        {#if isSaving}
          Saving...
        {:else}
          Save
        {/if}
      </button>
      <SaveToComputer path={targetPath} {sessionId} {hasChanges} disabled={isLoading}
        text={() => editorView?.state.doc.toString() ?? buffer.content ?? ''}
        onOwnerGone={() => { error = ownerGone(', then retry').error.message; }} />
      <button
        type="button"
        class="editor-btn close-btn"
        data-panel-close
        onclick={closeEditor}
        title={hasChanges ? 'Close (Ctrl+Q): your unsaved changes are kept for when you open this file again' : 'Close (Ctrl+Q)'}
      >
        Close
      </button>
    </div>
  </div>

  {#if error}
    <div class="editor-error">
      <span class="error-icon">⚠️</span>
      <span class="error-message">{error}</span>
      <button type="button" class="retry-btn" onclick={retry} disabled={isLoading || isSaving}>Retry</button>
    </div>
  {/if}

  {#if readOnlyReason}
    <div class="editor-readonly" role="status">{readOnlyReason}</div>
  {/if}

  {#if conflict}
    <ConflictBar {conflict} {comparing} {isSaving} {isLoading} {targetPath} onCompare={toggleCompare} onReload={reloadFromDisk}
      onSaveAs={openSaveAs} onOverwrite={overwrite} onEndRound={answersRound ? onEndRound : undefined} />
  {/if}

  {#if saveAsOpen}
    <SaveAsForm bind:path={saveAsPath} error={saveAsError} {isSaving} {isLoading} onSave={() => void confirmSaveAs()}
      onCancel={closeSaveAs} onEscape={() => { closeSaveAs(); editorView?.focus(); }} />
  {/if}

  {#if comparing && diskContent !== null}
    <DiskCompare disk={diskContent} missing={diskMissing} draft={buffer.content ?? ''} />
  {/if}

  <div class="editor-container" bind:this={editorContainer}>
    {#if isLoading}
      <div class="loading-overlay">
        <span class="loading-spinner">↻</span>
        <span>Loading {fileName}...</span>
      </div>
    {/if}
  </div>

  <EditorFooter path={targetPath} {encodingLabel} />
</div>

<style>
  .file-editor {
    display: flex;
    flex-direction: column;
    height: 100%;
    background-color: var(--bg-primary);
    font-family: var(--font-mono);
  }

  .editor-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: var(--spacing-xs) var(--spacing-sm);
    background: linear-gradient(90deg, var(--bg-tertiary) 0%, color-mix(in srgb, var(--accent-green) 15%, var(--bg-tertiary)) 100%);
    border-bottom: 1px solid var(--accent-green);
    flex-shrink: 0;
  }

  .file-info {
    display: flex;
    align-items: center;
    gap: var(--spacing-xs);
    min-width: 0;
  }

  .file-icon {
    flex-shrink: 0;
  }

  .file-path {
    font-size: 0.9em;
    color: var(--accent-green);
    font-weight: 500;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .modified-indicator {
    color: var(--accent-yellow);
    font-size: 1.2em;
    flex-shrink: 0;
  }

  .editor-actions {
    display: flex;
    gap: var(--spacing-xs);
    flex-shrink: 0;
  }

  .editor-btn {
    padding: 4px 12px;
    border: none;
    border-radius: 4px;
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.15s;
  }

  .save-btn {
    background-color: var(--accent-green);
    color: var(--bg-primary);
  }

  .save-btn:hover:not(:disabled) {
    filter: brightness(1.1);
  }

  .save-btn:disabled {
    opacity: 0.5;
    cursor: not-allowed;
  }

  .close-btn {
    background-color: var(--bg-secondary);
    color: var(--fg-secondary);
    border: 1px solid var(--border-color);
  }

  .close-btn:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  .editor-error {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-sm);
    background-color: color-mix(in srgb, var(--accent-red) 20%, var(--bg-secondary));
    border-bottom: 1px solid var(--accent-red);
  }

  .error-icon {
    flex-shrink: 0;
  }

  .error-message {
    flex: 1;
    color: var(--accent-red);
    font-size: 0.9em;
  }

  .retry-btn {
    padding: 2px 8px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.85em;
    cursor: pointer;
  }

  .retry-btn:hover {
    background: var(--bg-hover);
  }

  .editor-container {
    flex: 1;
    min-height: 0;
    overflow: hidden;
    position: relative;
  }

  .editor-container :global(.cm-editor) {
    height: 100%;
  }

  .editor-container :global(.cm-scroller) {
    font-family: var(--font-mono);
    font-size: calc(14 * var(--px));
  }

  .loading-overlay {
    position: absolute;
    inset: 0;
    display: flex;
    align-items: center;
    justify-content: center;
    gap: var(--spacing-sm);
    background-color: var(--bg-primary);
    color: var(--fg-secondary);
  }

  .loading-spinner {
    animation: spin 0.8s linear infinite;
  }

  @keyframes spin {
    from { transform: rotate(0deg); }
    to { transform: rotate(360deg); }
  }

  .readonly-badge {
    flex-shrink: 0;
    padding: 0 6px;
    border: 1px solid var(--accent-yellow);
    border-radius: 3px;
    color: var(--accent-yellow);
    font-size: 0.75em;
  }

  .editor-readonly {
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: color-mix(in srgb, var(--accent-yellow) 15%, var(--bg-secondary));
    border-bottom: 1px solid var(--accent-yellow);
    color: var(--fg-primary);
    font-size: 0.85em;
  }
</style>
