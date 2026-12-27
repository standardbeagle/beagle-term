import type { TransferOutcome } from '$lib/stores/transfer.svelte';
import { formatBytes } from '$lib/utils/format-bytes';
import { grewNote } from '$lib/utils/transfer-note';

/**
 * How a transfer ended, as the console it was started from says it. `to` names the folder when the end does not: a transfer that
 * failed or was cancelled has no path of its own.
 */
export function transferEnd(verb: string, outcome: TransferOutcome, to?: string): { failed: boolean; text: string } {
  if (!outcome.ok) {
    const what = to ? `${verb} to ${to}` : verb;
    return outcome.error === 'Cancelled'
      ? { failed: false, text: `${what} cancelled${outcome.note ? `. ${outcome.note}` : ''}` }
      : { failed: true, text: `${what} failed: ${outcome.error}` };
  }
  const { entry, localPath, filesTransferred } = outcome;
  const files = entry.folder && typeof filesTransferred === 'number' ? `${filesTransferred} file${filesTransferred === 1 ? '' : 's'}, ` : '';
  const left = entry.skippedCount
    ? ` — ${entry.skippedCount} entr${entry.skippedCount === 1 ? 'y' : 'ies'} not copied (see the transfer panel)` : '';
  const grew = entry.asOf ? ` — ${grewNote(entry.asOf)}` : '';
  return {
    failed: false,
    text: `${verb} complete: ${entry.filename || 'transfer'}${entry.folder ? '/' : ''} (${files}${formatBytes(entry.bytesTransferred)})`
      + `${localPath ? ` -> ${localPath}` : ''}${left}${grew}`
  };
}
