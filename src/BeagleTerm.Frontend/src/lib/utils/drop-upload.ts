import { isUploadEligible } from '$lib/utils/source';
import { tryRequest } from '$lib/stores/rpc';
import { CancelledWithNote, transferStore, type TransferOutcome } from '$lib/stores/transfer.svelte';
import { hostKeyOfSessionManager } from '$lib/stores/host-recovery.svelte';
import { askForPlace, giveUpUpload, placeOnHost, type ByteSource, type PlaceResume } from '$lib/utils/host-file-transfer';
import { tarOf, type DroppedItems } from '$lib/utils/dropped-tree';

/**
 * Check whether file drop upload is allowed for the given session manager.
 * Returns an error message if not eligible, or null if eligible.
 */
export function getDropEligibilityError(sessionManagerId?: string): string | null {
  if (!sessionManagerId) {
    return 'No active session';
  }
  if (!isUploadEligible(sessionManagerId)) {
    return 'File upload needs a connected session';
  }
  return null;
}

/**
 * Puts what was dropped, files and whole folders, into `targetDir`, and shows it as a transfer. `manager` names the session manager
 * that reaches the folder's computer. It is asked for every request, because a reconnect changes it. It can come to name another
 * computer, when its view shows something else by then: one that is not known to be on the same host is not used, and the upload waits.
 */
export function uploadDropped(dropped: DroppedItems, targetDir: string, manager: () => string | null | undefined): Promise<TransferOutcome> {
  let last = manager();
  let host = hostKeyOfSessionManager(last);
  const route = () => {
    host ??= hostKeyOfSessionManager(last);
    const now = manager();
    if (now && now !== last && host !== undefined && hostKeyOfSessionManager(now) === host) last = now;
    return { sessionManagerId: last };
  };
  const resume: PlaceResume = { uploadId: null, unpacking: false };
  let ready: { tar: ByteSource; folder: string } | null = null;
  return transferStore.runHere({
    filename: dropped.names.length === 1 ? dropped.labels[0] : `${dropped.names.length} items`,
    async work({ signal, progress }) {
      // Retry sends the same bytes: the host may have most of them.
      if (!ready) {
        const tar = tarOf(await dropped.read(signal));
        ready = { tar, folder: await askForPlace(targetDir, tar.size, route(), tryRequest) };
      }
      let unpacked = resume.unpacking;
      const onUnpack = () => { unpacked = true; };
      try {
        const placed = await placeOnHost(ready.tar, ready.folder, route, tryRequest, { signal, resume, onProgress: progress, onUnpack });
        return { files: placed.files, bytes: placed.bytes };
      } catch (err) {
        // The upload is gone: Retry looks at the files anew.
        if (!resume.uploadId) ready = null;
        if (signal.aborted && unpacked) throw new CancelledWithNote('Some files may already be in place; Retry replaces them.');
        throw err;
      }
    },
    discard() {
      if (resume.uploadId) giveUpUpload(resume.uploadId, route(), tryRequest);
      resume.uploadId = null;
    },
  });
}

/**
 * Build a display label for the drop zone overlay.
 * Shows "Drop to attach on hostname — folders copy to cwd" when info is available.
 */
export function getDropZoneLabel(hostname?: string, cwd?: string): string {
  // Files are attached (their paths go at the prompt); a folder is copied into the working directory.
  if (hostname && cwd) {
    return `Drop to attach on ${hostname} — folders copy to ${cwd}`;
  }
  if (hostname) {
    return `Drop to attach on ${hostname}`;
  }
  return 'Drop to attach';
}
