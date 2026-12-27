/**
 * What a row of command output can DO — run its action, download, upload into the listed
 * directory — shared by the generic object table and the file listing so the two can never
 * route an action differently.
 *
 * Every action happens on the session that PRODUCED the rows. A listing in scrollback acts on its
 * own host, not on whichever session is in front by the time the user clicks; when that session
 * is gone the action is refused, never rerouted (that is how an old listing once downloaded from
 * another host and ran Stop-Process there).
 */
import { flushSync } from 'svelte';
import type { ObjectActionDef, ObjectData } from '$lib/types';
import { on } from '$lib/stores/messages';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { transferStore } from '$lib/stores/transfer.svelte';
import type { TransferEntry, TransferOutcome } from '$lib/stores/transfer.svelte';
import type { ExecutionTarget } from '$lib/stores/execution-actions.svelte';
import { isTransferEligible, isUploadEligible } from '$lib/utils/source';
import { isDirectoryObject, rowPath } from '$lib/components/file-listing/file-entry';
import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
import { getDropEligibilityError, uploadDropped } from '$lib/utils/drop-upload';
import { droppedItems } from '$lib/utils/dropped-tree';
import { pickLocalPaths, type PickKind } from '$lib/utils/pick-local-paths';
import { transferEnd } from '$lib/utils/transfer-end';
import { buildActionCommand, findSessionProcess, resolveActionValue } from '$lib/utils/object-actions';

export const SESSION_GONE = 'The session that produced this listing is no longer connected.';

const DOWNLOAD_ACTION: ObjectActionDef = Object.freeze({
  icon: '⬇', label: 'Download', title: 'Download from remote', actionType: 'download', value: ''
}) as ObjectActionDef;

/** On a directory row: the whole folder, recursively (`transfer:downloadTree`). */
const DOWNLOAD_FOLDER_ACTION: ObjectActionDef = Object.freeze({
  icon: '⬇', label: 'Download', title: 'Download this folder to this computer', actionType: 'download', value: ''
}) as ObjectActionDef;

/** The last part of a path on this computer: the name it gets on the host. */
function localName(path: string): string {
  return path.split(/[\\/]/).filter(Boolean).pop() ?? path;
}

function isFileKind(kind: string): boolean {
  return kind === 'fileInfo' || kind === 'directoryInfo' || kind === 'fileEntry';
}

export class ObjectRowActions {
  /** path -> transferId, or 'pending' until the request's own reply names it. */
  rowTransfers = $state<Map<string, string>>(new Map());

  readonly #getSessionManagerId: () => string | undefined;
  readonly #overlayManager = getOverlayManager();
  #unsubs: (() => void)[] = [];
  #timers = new Set<ReturnType<typeof setTimeout>>();
  #destroyed = false;

  readonly #inViewer: () => boolean;
  readonly #onView: () => ((path: string) => void) | undefined;

  /**
   * `inViewer`: the rows are shown inside the file viewer (its folder view), so a file they open
   * goes back to this folder when it is closed rather than closing the viewer.
   */
  constructor(
    getSessionManagerId: () => string | undefined,
    inViewer: () => boolean = () => false,
    /** Where a file's View goes instead of the viewer overlay (a folder shown as a panel: a panel beside it). */
    onView: () => ((path: string) => void) | undefined = () => undefined
  ) {
    this.#getSessionManagerId = getSessionManagerId;
    this.#inViewer = inViewer;
    this.#onView = onView;
  }

  /** The session these rows belong to: the one that produced them, when the caller said. */
  producingSessionManagerId(): string | undefined {
    return this.#getSessionManagerId() ?? desktopStore.activeForegroundProcess?.sessionManagerId;
  }

  /** The process to act through, or null when no process holds the producing session any more. */
  producingProcess(): { desktopId: string; processId: string } | null {
    const smId = this.#getSessionManagerId();
    if (!smId) return desktopStore.captureExecutionTarget();
    return findSessionProcess(desktopStore.desktops, desktopStore.activeDesktopId, smId);
  }

  /** Download is offered when the producing session is remote. */
  get isRemote(): boolean {
    return isTransferEligible(this.producingSessionManagerId());
  }

  /**
   * Host actions plus the frontend's own: Download on a remote file row, and Download on a directory
   * row of ANY connected session — a local folder download is a copy into Downloads, and the
   * transport decides the mechanism. The array is fresh.
   */
  actionsFor(obj: ObjectData, isRemote = this.isRemote): ObjectActionDef[] {
    const own = obj.actions ?? [];
    if (!isFileKind(obj.kind)) return own;
    if (isDirectoryObject(obj)) {
      return isUploadEligible(this.producingSessionManagerId()) ? [...own, DOWNLOAD_FOLDER_ACTION] : own;
    }
    if (!isRemote) return own;
    return [...own, DOWNLOAD_ACTION];
  }

  #refuse(action: ObjectActionDef, reason: string) {
    desktopStore.addSystemError(`(${action.label})`, reason);
  }

  dispatch(action: ObjectActionDef, obj: ObjectData): void {
    if (action.actionType === 'execute') {
      // Fixed text plus quoted literals (never row text spliced into a template), run on the
      // producing session as raw PowerShell — the quoting is PowerShell's.
      const built = buildActionCommand(action, obj);
      if (!built.ok) return this.#refuse(action, built.reason);
      const target = this.producingProcess();
      if (!target) return this.#refuse(action, SESSION_GONE);
      desktopStore.executeOn(target, built.command, false);
      return;
    }

    const resolved = resolveActionValue(action.value, obj);
    switch (action.actionType) {
      case 'copy':
        if (resolved) void navigator.clipboard?.writeText(resolved);
        break;
      case 'edit':
      case 'view': {
        // Opens the overlay directly, owned by the process whose session listed the file — the
        // same state `/edit` and `/view` use.
        if (!resolved) break;
        const onView = action.actionType === 'view' ? this.#onView() : undefined;
        if (onView) {
          onView(resolved);
          break;
        }
        const overlay = this.#overlayManager.activeOverlay;
        const target = this.producingProcess();
        if (!target) return this.#refuse(action, SESSION_GONE);
        if (!overlay) return;
        const fromViewer = this.#inViewer();
        if (action.actionType === 'edit') this.#overlayManager.openEditor(overlay, resolved, { ownerProcessId: target.processId, fromViewer });
        else this.#overlayManager.openViewer(overlay, resolved, { ownerProcessId: target.processId, fromViewer });
        break;
      }
      case 'database':
        if (resolved) {
          const overlay = this.#overlayManager.activeOverlay;
          const smId = this.#getSessionManagerId() ?? desktopStore.activeForegroundProcess?.sessionManagerId ?? null;
          if (overlay) this.#overlayManager.openDatabase(overlay, resolved, { sessionManagerId: smId });
        }
        break;
      case 'download':
        this.requestDownload(obj);
        break;
    }
  }

  requestDownload(obj: ObjectData): void {
    const path = rowPath(obj);
    const smId = this.producingSessionManagerId();
    if (!path || !smId) return;
    this.rowTransfers = new Map(this.rowTransfers).set(path, 'pending');
    // Bound to its transfer by the request's own reply (onStarted), and followed to its end: a
    // download refused before it starts has no transfer:started to resolve the pending row.
    const type = isDirectoryObject(obj) ? 'transfer:downloadTree' : 'transfer:download';
    void transferStore.run(type, { path, sessionManagerId: smId }, {
      onStarted: (transferId) => {
        if (this.rowTransfers.get(path) === 'pending') this.rowTransfers = new Map(this.rowTransfers).set(path, transferId);
      }
    }).then((outcome) => {
      if (this.#destroyed || outcome.ok || this.rowTransfers.get(path) !== 'pending') return;
      const next = new Map(this.rowTransfers);
      if (outcome.transferId && transferStore.get(outcome.transferId)) next.set(path, outcome.transferId);
      else next.delete(path);
      this.rowTransfers = next;
    });
  }

  transferFor(obj: ObjectData): TransferEntry | undefined {
    const id = this.rowTransfers.get(rowPath(obj));
    if (!id || id === 'pending') return undefined;
    return transferStore.get(id);
  }

  isTransferPending(obj: ObjectData): boolean {
    return this.rowTransfers.get(rowPath(obj)) === 'pending';
  }

  /** Where messages about these rows go: the console that listed them, whichever tab is in front by then. */
  #origin(): ExecutionTarget | undefined {
    const smId = this.#getSessionManagerId();
    return (smId ? desktopStore.consoleOfSession(smId) : undefined) ?? desktopStore.captureExecutionTarget() ?? undefined;
  }

  /**
   * Sends local paths to `targetDir` on the producing session, and says how it ended in the console it
   * was started from. Resolves to whether everything arrived.
   */
  async upload(
    localPaths: string[], names: string[], targetDir: string, origin = this.#origin(), smId = this.producingSessionManagerId()
  ): Promise<boolean> {
    return this.#follow(transferStore.run('transfer:uploadTree', { localPaths, targetDir, sessionManagerId: smId }), names, targetDir, origin);
  }

  async #follow(running: Promise<TransferOutcome>, labels: string[], targetDir: string, origin: ExecutionTarget | undefined): Promise<boolean> {
    desktopStore.addSystemInfo(
      '(file drop)',
      `Uploading ${labels.length} item${labels.length > 1 ? 's' : ''} to ${targetDir}: ${labels.join(', ')}`,
      origin
    );
    const outcome = await running;
    const end = transferEnd('Upload', outcome, targetDir);
    if (end.failed) desktopStore.addSystemError('(file drop)', end.text, origin);
    else desktopStore.addSystemInfo('(file drop)', end.text, origin);
    return outcome.ok;
  }

  /** The Upload buttons: the native picker instead of a drop. Resolves to the names that arrived in `targetDir`. */
  async pickAndUpload(kind: PickKind, targetDir: string): Promise<string[]> {
    // Before the picker: the user may be in another tab by the time it closes.
    const origin = this.#origin();
    const smId = this.producingSessionManagerId();
    const refused = this.#uploadRefusal(targetDir);
    if (refused) return this.#notSent(refused, origin);
    const picked = await pickLocalPaths(kind);
    if (!picked.ok) {
      desktopStore.addSystemError('(file drop)', picked.error, origin);
      return [];
    }
    if (picked.paths.length === 0) return [];
    const names = picked.paths.map(localName);
    return await this.upload(picked.paths, names, targetDir, origin, smId) ? names : [];
  }

  /** A drop on the listing goes into `targetDir`. Resolves to the names that arrived there. */
  async drop(event: DragEvent, targetDir: string): Promise<string[]> {
    const dropped = droppedItems(event.dataTransfer);
    const origin = this.#origin();
    if (!dropped.names.length) return this.#notSent('No files dropped', origin);
    const smId = this.producingSessionManagerId();
    const refused = this.#uploadRefusal(targetDir);
    if (refused || !smId) return this.#notSent(refused ?? 'No active session', origin);
    const arrived = await this.#follow(uploadDropped(dropped, targetDir, () => this.#getSessionManagerId() ?? smId), dropped.labels, targetDir, origin);
    return arrived ? dropped.names : [];
  }

  #uploadRefusal(targetDir: string): string | null {
    return getDropEligibilityError(this.producingSessionManagerId())
      ?? (targetDir ? null : 'Could not tell which directory this listing shows');
  }

  #notSent(reason: string, origin: ExecutionTarget | undefined): string[] {
    desktopStore.addSystemInfo('(file drop)', reason, origin);
    return [];
  }

  /** Subscribes to transfer events. Returns the teardown; call it from the owner's onMount. */
  start(): () => void {
    this.#destroyed = false;
    // Fallback for a start this owner did not request itself (its own bind through onStarted).
    this.#unsubs.push(on<{ transferId: string; filename?: string; fileName?: string }>('transfer:started', (payload) => {
      const name = payload.filename ?? payload.fileName;
      if (!name) return;
      for (const [path, status] of this.rowTransfers.entries()) {
        if (status === 'pending' && path.endsWith(name)) {
          this.rowTransfers = new Map(this.rowTransfers).set(path, payload.transferId);
          flushSync();
          break;
        }
      }
    }));
    // A finished transfer's row line stays three seconds, then goes.
    this.#unsubs.push(on<{ transferId: string }>('transfer:complete', (payload) => {
      const timerId = setTimeout(() => {
        this.#timers.delete(timerId);
        if (this.#destroyed) return;
        const next = new Map(this.rowTransfers);
        for (const [path, tid] of next.entries()) if (tid === payload.transferId) next.delete(path);
        this.rowTransfers = next;
        flushSync();
      }, 3000);
      this.#timers.add(timerId);
    }));
    return () => this.stop();
  }

  stop(): void {
    this.#destroyed = true;
    this.#unsubs.forEach((u) => u());
    this.#unsubs = [];
    this.#timers.forEach((t) => clearTimeout(t));
    this.#timers.clear();
  }
}
