/** `/upload`, `/download`, `/sync` and dropped files: each transfer says how it ended under the command that started it. */
import { desktopStore } from '$lib/stores/desktop.svelte';
import type { ExecutionTarget } from '$lib/stores/execution-actions.svelte';
import { promptPlace } from '$lib/stores/prompt-place';
import { transferStore, type TransferOutcome } from '$lib/stores/transfer.svelte';
import { getDropEligibilityError } from '$lib/utils/drop-upload';
import { pickLocalPaths, type PickKind } from '$lib/utils/pick-local-paths';
import { transferEnd } from '$lib/utils/transfer-end';

/** `/upload` and `/sync up` with no path: choose in the native dialog, send to the session's cwd. */
export async function pickAndUpload(command: string, kind: PickKind, target: ExecutionTarget | undefined) {
  const { sessionManagerId: smId, cwd } = promptPlace(target);
  const eligibilityError = getDropEligibilityError(smId);
  if (eligibilityError) {
    desktopStore.addCommandInfo(command, eligibilityError, target);
    return;
  }
  if (!cwd) {
    desktopStore.addCommandError(command,
      "The session's working directory is not known yet. Use /upload <local-path> <remote-path>.", target);
    return;
  }
  const picked = await pickLocalPaths(kind);
  if (!picked.ok) {
    desktopStore.addCommandError(command, picked.error, target);
    return;
  }
  if (picked.paths.length === 0) {
    desktopStore.addCommandInfo(command, 'Nothing chosen', target);
    return;
  }
  desktopStore.addCommandInfo(command, `Uploading ${picked.paths.length} item${picked.paths.length > 1 ? 's' : ''} to ${cwd}...`, target);
  followTransfer(command, 'Upload', 'transfer:uploadTree',
    { localPaths: picked.paths, targetDir: cwd, sessionManagerId: smId }, target);
}

/**
 * Sends a transfer and reports how it ended under the command that started it. A transfer is
 * a request with an outcome; announcing "Uploading..." and never saying whether it worked left
 * a refused upload (missing file, over the size limit) indistinguishable from a slow one.
 */
export function followTransfer(
  command: string, verb: string, type: string, payload: Record<string, unknown>,
  target: ExecutionTarget | undefined
) {
  reportTransfer(command, verb, transferStore.run(type, payload), target);
}

/** Says how a transfer ended where it was started. `to` as for `transferEnd`. */
export function reportTransfer(command: string, verb: string, running: Promise<TransferOutcome>, target: ExecutionTarget | undefined, to?: string) {
  void running.then((outcome) => {
    const end = transferEnd(verb, outcome, to);
    if (end.failed) desktopStore.addSystemError(command, end.text, target);
    else desktopStore.addSystemInfo(command, end.text, target);
  });
}
