/**
 * The phone's file browser, viewer and basic editor for one terminal's host (DESIGN.md "Files"). It opens where the
 * terminal stands (`files:locate`: the host's own answer, deepest process first), lists a directory
 * (`files:list` → the daemon's `filetree.list`, the desktop file tree's), shows a file (`files:read` → `file.read`
 * with `maxBytes`, the desktop viewer's preview read: cut ON the host, with its real size, and the cut said), shows
 * an image inline (`files:download`, the existing slices), and saves an edit (`files:write` → `file.write`).
 *
 * A save always names the content version the edit was based on, and the HOST refuses it when the file changed on
 * disk since — the desktop editor's rule (`conflictFromReply` / `conflictMessage`), not a second comparison here.
 * The draft is kept: across the refusal, and across a page reload (`file-drafts.ts`), re-checked with the desktop's
 * `restoredDraftConflict` when the file is opened again.
 *
 * Every request goes to the terminal's host by its route id; the web host's gate gives these to a device with the
 * Transfer files scope, and a save only with Full terminal too. Nothing here branches on what kind of host it is.
 */
import type { RpcOptions, RpcOutcome } from '$lib/stores/rpc';
import { downloadFromHost, TransferError, type TryRequest } from '$lib/utils/host-file-transfer';
import { baseName } from '$lib/utils/path-display';
import { parentDirectory } from '$lib/utils/host-path';
import {
  conflictFromReply, conflictMessage, restoredDraftConflict, type EditorConflict, type FileWriteReply
} from '$lib/utils/editor-file';
import type { MobileTransport } from './transport';
import type { FileTransferTarget } from './file-transfer.svelte';
import { transferRefusalText } from './file-transfer.svelte';
import {
  canEdit, frameBytes, imageTypeOf, IMAGE_MAX_BYTES, isBinary, isDirectory, SAVE_FRAME_MAX_BYTES, sortEntries,
  truncationNote, VIEW_MAX_BYTES, type FileEntry, type FileReadResult
} from './file-view-model';
import { dropDraft, draftsFor, findDraft, keepDraft, type FileDraft } from './file-drafts';
import { holdUpdates } from './update-holds';
import { mayShow, type ShownFile } from './file-show';

export interface DirectoryView {
  path: string;
  entries: FileEntry[];
  /** The host listed only the first entries of a very large directory. */
  truncated: boolean;
}

export type OpenFile =
  | { kind: 'text'; path: string; name: string; read: FileReadResult; note: string | null }
  | { kind: 'binary'; path: string; name: string; size: number; reason: string }
  /** Decoded in the page and drawn on a canvas: the web host's CSP (`default-src 'self'`) refuses a blob: image. */
  | { kind: 'image'; path: string; name: string; size: number; bitmap: ImageBitmap }
  /** Drawn by an element from the web host's own address (`file-show.ts`); `asText`: it can be read as text as well. */
  | { kind: 'shown'; path: string; name: string; size: number; shown: ShownFile; asText: boolean }
  | { kind: 'error'; path: string; name: string; text: string };

export interface EditSession {
  path: string;
  /** What the editor shows and a save sends. */
  draft: string;
  /** The version the draft is based on: what a save names, and what the host compares. */
  baseVersion: string;
  textEncoding: string | null;
  newline: string | null;
  /** Set when the host refused a save (or a kept draft no longer matches the file); the draft is intact. */
  conflict: EditorConflict | null;
  saving: boolean;
  /** The last outcome to show: saved, or why not. */
  status: { kind: 'saved' | 'error' | 'restored'; text: string } | null;
}

export interface FileBrowserDeps {
  /** Decodes an image to pixels (tests); `createImageBitmap` otherwise. */
  decodeImage?: (blob: Blob) => Promise<ImageBitmap>;
  /** Where drafts are kept (tests); the browser's localStorage otherwise. */
  drafts?: Pick<Storage, 'getItem' | 'setItem'> | null;
  now?: () => number;
  /** How long typing waits before the draft is written down. */
  draftDelayMs?: number;
}

function refusal(outcome: Extract<RpcOutcome<unknown>, { ok: false }>): string {
  const p = outcome.error.payload as Record<string, unknown> | undefined;
  const code = p && typeof p.code === 'string' ? p.code : outcome.error.code;
  return transferRefusalText(new TransferError(outcome.error.message, code));
}

export function createFileBrowser(
  transport: Pick<MobileTransport, 'request' | 'showFile'>,
  target: () => FileTransferTarget,
  scopes: () => readonly string[],
  deps: FileBrowserDeps = {}
) {
  const store = deps.drafts === undefined ? undefined : deps.drafts;
  const now = deps.now ?? (() => Date.now());
  const decodeImage = deps.decodeImage ?? ((blob: Blob) => createImageBitmap(blob));
  const host = () => target().sessionManagerId ?? '';
  const route = (): Record<string, unknown> => {
    const sm = target().sessionManagerId;
    return sm ? { sessionManagerId: sm } : {};
  };
  const tryRequest: TryRequest = <T>(method: string, payload?: Record<string, unknown>, options?: RpcOptions) =>
    transport.request<T>(method, payload, options) as Promise<RpcOutcome<T>>;

  let dir = $state<DirectoryView | null>(null);
  let listing = $state(false);
  let error = $state<string | null>(null);
  let file = $state<OpenFile | null>(null);
  let opening = $state(false);
  let edit = $state<EditSession | null>(null);
  let drafts = $state<FileDraft[]>(draftsFor(host(), store));
  // A newer list or open supersedes an older one still in flight.
  let listSeq = 0;
  let openSeq = 0;
  let draftTimer: ReturnType<typeof setTimeout> | null = null;
  let releaseHold: (() => void) | null = null;

  const refreshDrafts = () => (drafts = draftsFor(host(), store));

  function revokeImage(): void {
    if (file?.kind === 'image') file.bitmap.close();
    if (file?.kind === 'shown') file.shown.close();
  }

  /** Opens a file an element can show. False: the host shows no such file, so it is read as text. */
  async function show(path: string, name: string, seq: number): Promise<boolean> {
    if (!transport.showFile || !mayShow(name)) return false;
    try {
      const shown = await transport.showFile({ path, ...route() });
      if (seq !== openSeq) shown.close();
      else file = { kind: 'shown', path, name, size: shown.size, shown, asText: /\.(?:svg|html?)$/i.test(name) };
    } catch (err) {
      if (err instanceof TransferError && err.code === 'unsupported') return false;
      if (seq === openSeq) file = { kind: 'error', path, name, text: transferRefusalText(err) };
    }
    return true;
  }

  /**
   * Writes the open edit's draft down now (a reload must find it), or forgets it when it matches the file again.
   * False only when there were changes and they could not be kept (the phone's storage is full or refused).
   */
  function flushDraft(): boolean {
    if (draftTimer) clearTimeout(draftTimer);
    draftTimer = null;
    const e = edit;
    if (!e || file?.kind !== 'text') return true;
    let kept = true;
    if (e.draft === file.read.content && !e.conflict) dropDraft(host(), e.path, store);
    else kept = keepDraft({ host: host(), path: e.path, content: e.draft, baseVersion: e.baseVersion, textEncoding: e.textEncoding, newline: e.newline, at: now() }, store);
    refreshDrafts();
    // An unsaved edit holds an automatic update off (`app-update.ts`), as a transfer does.
    if (e.draft !== file.read.content) releaseHold ??= holdUpdates();
    else {
      releaseHold?.();
      releaseHold = null;
    }
    return kept;
  }

  async function list(path: string): Promise<void> {
    const seq = ++listSeq;
    listing = true;
    error = null;
    const outcome = await tryRequest<{ path?: string; entries?: FileEntry[] | null; truncated?: boolean }>('files:list', { ...route(), path });
    if (seq !== listSeq) return;
    listing = false;
    if (!outcome.ok) {
      error = refusal(outcome);
      return;
    }
    dir = { path: outcome.value.path || path, entries: sortEntries(outcome.value.entries ?? []), truncated: !!outcome.value.truncated };
  }

  async function readText(path: string, seq: number): Promise<void> {
    const outcome = await tryRequest<FileReadResult>('files:read', { ...route(), path, maxBytes: VIEW_MAX_BYTES });
    if (seq !== openSeq) return;
    const name = baseName(path);
    if (!outcome.ok) {
      file = { kind: 'error', path, name, text: refusal(outcome) };
      return;
    }
    const read: FileReadResult = { ...outcome.value, path: outcome.value.path || path };
    if (isBinary(read)) {
      file = { kind: 'binary', path: read.path, name, size: read.size, reason: read.unsupportedReason ?? '' };
      return;
    }
    file = { kind: 'text', path: read.path, name, read, note: truncationNote(read) };
    // A draft kept for this file (a reload, or the browser closed): back into the editor, checked against the disk.
    const kept = findDraft(host(), read.path, store);
    if (kept && kept.content === read.content) {
      // On disk already, whoever saved it: its own save may have landed without its answer. Nothing is unsaved.
      dropDraft(host(), read.path, store);
      refreshDrafts();
    } else if (kept && canEdit(read, scopes()).ok) {
      const conflict = restoredDraftConflict(kept.baseVersion, read.version);
      edit = {
        path: read.path, draft: kept.content, baseVersion: kept.baseVersion,
        textEncoding: kept.textEncoding ?? read.textEncoding, newline: kept.newline ?? read.newline,
        conflict, saving: false,
        status: conflict ? null : { kind: 'restored', text: 'Your unsaved changes were kept. They are not saved yet.' }
      };
    }
  }

  /**
   * A save landed after its editor was closed: `content` is on disk as `version`. The draft kept at the close is that content, or
   * what was written on top of it since the file was opened again, and is based on that version now: checked against the one from
   * before it, it would conflict with its own save.
   */
  function landed(at: string, saved: EditSession, content: string, version: string): void {
    const kept = findDraft(at, saved.path, store);
    if (kept?.baseVersion === saved.baseVersion) {
      if (kept.content === content) dropDraft(at, saved.path, store);
      else keepDraft({ ...kept, baseVersion: version }, store);
      refreshDrafts();
    }
    if (at === host() && edit?.path === saved.path && edit.baseVersion === saved.baseVersion && file?.kind === 'text') {
      edit.baseVersion = version;
      edit.conflict = null;
      file.read = { ...file.read, content, version, size: new TextEncoder().encode(content).length };
    }
  }

  async function openPath(path: string, size?: number, asText = false): Promise<void> {
    if (edit) flushDraft();
    const seq = ++openSeq;
    revokeImage();
    edit = null;
    opening = true;
    const name = baseName(path);
    file = null;
    try {
      const imageType = imageTypeOf(name);
      if (imageType && (size === undefined || size <= IMAGE_MAX_BYTES)) {
        try {
          const got = await downloadFromHost(path, route(), tryRequest, { maxBytes: IMAGE_MAX_BYTES });
          if (seq !== openSeq) return;
          let bitmap: ImageBitmap;
          try {
            bitmap = await decodeImage(new Blob([got.blob], { type: imageType }));
          } catch {
            if (seq !== openSeq) return;
            file = { kind: 'error', path: got.path, name, text: 'This image could not be shown on this phone.' };
            return;
          }
          if (seq !== openSeq) {
            bitmap.close();
            return;
          }
          file = { kind: 'image', path: got.path, name, size: got.blob.size, bitmap };
        } catch (err) {
          if (seq !== openSeq) return;
          // Its size was not known here: shown by an element, as one from the folder's list is.
          if (err instanceof TransferError && err.code === 'too-large-to-show' && (await show(path, name, seq))) return;
          if (seq === openSeq) file = { kind: 'error', path, name, text: transferRefusalText(err) };
        }
        return;
      }
      // An unsaved edit is gone on with, not looked at.
      if (!asText && !findDraft(host(), path, store) && (await show(path, name, seq))) return;
      if (seq === openSeq) await readText(path, seq);
    } finally {
      if (seq === openSeq) opening = false;
    }
  }

  /** Where the terminal stands, or what `printed` names there; null when that failed (and `error` says why). */
  async function locate(printed?: string): Promise<{ path: string; exists: boolean } | null> {
    error = null;
    listing = true;
    const t = target();
    const outcome = await tryRequest<{ path?: string; exists?: boolean }>('files:locate', {
      ...route(), ...(t.processId ? { processId: t.processId } : {}), ...(printed ? { path: printed } : {})
    });
    if (!outcome.ok || !outcome.value.path) {
      listing = false;
      error = outcome.ok ? 'That computer did not say where this terminal is.' : refusal(outcome);
      return null;
    }
    listing = false;
    return { path: outcome.value.path, exists: outcome.value.exists !== false };
  }

  async function start(): Promise<void> {
    const at = await locate();
    if (at) await list(at.path);
  }

  const api = {
    get dir() { return dir; },
    get listing() { return listing; },
    get error() { return error; },
    get file() { return file; },
    get opening() { return opening; },
    get edit() { return edit; },
    /** Unsaved drafts on this host, newest first. */
    get drafts() { return drafts; },

    /** Opens where the terminal stands. */
    start,

    /**
     * Opens a path as the terminal printed it (a tapped link): the host says which file that is — relative to where
     * the terminal's programs are working — and the browser shows its folder with the file (or the folder) open.
     */
    async openPrinted(printed: string): Promise<void> {
      const at = await locate(printed);
      if (!at) return;
      if (!at.exists) {
        await start();
        file = { kind: 'error', path: at.path, name: baseName(at.path), text: 'There is no such file on that computer.' };
        return;
      }
      const parent = parentDirectory(at.path);
      if (parent && parent !== at.path) await list(parent);
      const entry = dir?.entries.find((e) => e.path === at.path);
      if (entry && isDirectory(entry)) return list(at.path);
      if (!entry && !dir) return list(at.path);
      return openPath(at.path, entry?.size);
    },

    list,

    /** The folder above the one shown; nothing at a root. */
    up(): Promise<void> | void {
      const parent = dir ? parentDirectory(dir.path) : '';
      if (parent && parent !== dir?.path) return list(parent);
    },

    /** A tap on an entry: into a folder, or open a file. */
    async choose(entry: FileEntry): Promise<void> {
      if (isDirectory(entry)) return list(entry.path);
      if (entry.broken) {
        file = { kind: 'error', path: entry.path, name: entry.name, text: 'This link leads nowhere.' };
        return;
      }
      return openPath(entry.path, entry.size);
    },

    openPath: (path: string, size?: number) => openPath(path, size),

    /** The text of a file that is shown as a picture or a page. */
    showText: (): Promise<void> | void => (file?.kind === 'shown' ? openPath(file.path, undefined, true) : undefined),

    /**
     * Before a close: writes an unsaved draft down so reopening offers it back, and says what could NOT be kept — the
     * file's name when its changes would be lost by closing (the phone's storage refused them), else null. Closing
     * never asks otherwise.
     */
    keepForClose(): string | null {
      if (!edit || file?.kind !== 'text' || edit.draft === file.read.content) return null;
      return flushDraft() ? null : file.name;
    },

    /** Back from a file to its folder. Keeps an unsaved draft (written down, so it no longer holds updates off). */
    closeFile(): void {
      if (edit) flushDraft();
      releaseHold?.();
      releaseHold = null;
      openSeq++;
      revokeImage();
      file = null;
      edit = null;
      opening = false;
    },

    /** Why this file cannot be edited here, or null when it can. */
    get editRefusal(): string | null {
      if (file?.kind !== 'text') return null;
      const verdict = canEdit(file.read, scopes());
      return verdict.ok ? null : verdict.text;
    },

    beginEdit(): boolean {
      if (file?.kind !== 'text' || !canEdit(file.read, scopes()).ok) return false;
      const r = file.read;
      edit = { path: r.path, draft: r.content, baseVersion: r.version!, textEncoding: r.textEncoding, newline: r.newline, conflict: null, saving: false, status: null };
      return true;
    },

    /** The editor's text changed. Written down shortly after typing stops, so a reload keeps it. */
    setDraft(text: string): void {
      if (!edit) return;
      edit.draft = text;
      if (edit.status?.kind === 'saved') edit.status = null;
      if (draftTimer) clearTimeout(draftTimer);
      draftTimer = setTimeout(flushDraft, deps.draftDelayMs ?? 400);
    },

    get dirty(): boolean {
      return !!edit && file?.kind === 'text' && edit.draft !== file.read.content;
    },

    /**
     * Saves the draft over the version it was based on. The host refuses when the file changed on disk since; the
     * draft is then kept, the refusal said, and Reload offered. Resolves to whether it was saved.
     */
    async save(): Promise<boolean> {
      const e = edit;
      if (!e || e.saving || file?.kind !== 'text') return false;
      if (e.conflict) {
        e.status = { kind: 'error', text: conflictMessage(e.conflict) };
        return false;
      }
      const payload = {
        ...route(), path: e.path, content: e.draft, expectedVersion: e.baseVersion,
        ...(e.textEncoding ? { textEncoding: e.textEncoding } : {}), ...(e.newline ? { newline: e.newline } : {})
      };
      if (frameBytes(payload) > SAVE_FRAME_MAX_BYTES) {
        e.status = { kind: 'error', text: 'It is too large to save from a phone. Your changes are kept here.' };
        flushDraft();
        return false;
      }
      e.saving = true;
      e.status = null;
      const content = e.draft;
      const at = host();
      const outcome = await tryRequest<FileWriteReply>('files:write', payload, { timeoutMs: 60_000 });
      e.saving = false;
      if (edit !== e) {
        if (outcome.ok && !conflictFromReply(outcome.value) && outcome.value.version) landed(at, e, content, outcome.value.version);
        return false;
      }
      if (!outcome.ok) {
        e.status = { kind: 'error', text: `Not saved: ${refusal(outcome)} Your changes are kept here.` };
        flushDraft();
        return false;
      }
      const conflict = conflictFromReply(outcome.value);
      if (conflict) {
        e.conflict = conflict;
        e.status = { kind: 'error', text: conflictMessage(conflict) };
        flushDraft();
        return false;
      }
      // Saved: the file IS the draft now, at the version the host reports.
      const version = outcome.value.version ?? null;
      if (file?.kind === 'text') {
        file.read = { ...file.read, content, version, size: new TextEncoder().encode(content).length };
      }
      if (version) e.baseVersion = version;
      e.status = { kind: 'saved', text: 'Saved.' };
      dropDraft(host(), e.path, store);
      refreshDrafts();
      releaseHold?.();
      releaseHold = null;
      return true;
    },

    /** Reads the file from disk again, DISCARDING the draft (what a conflict offers). */
    async reload(): Promise<void> {
      const path = file?.path ?? edit?.path;
      if (!path) return;
      const asText = file?.kind === 'text';
      dropDraft(host(), path, store);
      refreshDrafts();
      edit = null;
      releaseHold?.();
      releaseHold = null;
      await openPath(path, undefined, asText);
    },

    /** Leaves the editor without saving, forgetting the draft. */
    discard(): void {
      if (!edit) return;
      dropDraft(host(), edit.path, store);
      refreshDrafts();
      edit = null;
      releaseHold?.();
      releaseHold = null;
    },

    /** The terminal view closed: a draft not yet written down is written now, and nothing is held. */
    stop(): void {
      api.closeFile();
      listSeq++;
    }
  };
  return api;
}

export type FileBrowserStore = ReturnType<typeof createFileBrowser>;
