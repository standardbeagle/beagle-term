/**
 * Read-only terminals (docs/features/readonly-terminals.md): a daemon process with a screen and no
 * child, fed by the client that created it (`beaglectl term create --readonly --from-stdin`). The
 * daemon decides what one is; this module only names the facts it sends and the words the window
 * shows for them.
 *
 * - Live, `process:activity` carries `readonly: true` (and `ended: true` once the feed has ended),
 *   and so do the dock's Unplaced rows and the `desktop:placeRequested` that shows one on a desktop.
 * - After a daemon restart nothing is live, so the record must say it: the daemon tags every
 *   read-only terminal {@link READONLY_TAG} (a tag no client may set or remove) and mirrors its tags
 *   onto the desktop row, which outlives the daemon.
 */

/** The daemon-owned tag on every read-only terminal, mirrored onto its desktop row. */
export const READONLY_TAG = 'beagle:readonly';

/** Whether a desktop row's recorded tags mark it a read-only terminal. */
export function isReadonlyRow(tags: unknown): boolean {
  return Array.isArray(tags) && tags.includes(READONLY_TAG);
}

/** The tombstone a read-only terminal leaves when the daemon that fed it restarted. */
export function readonlyLostText(name: string | undefined): string {
  return `feed ended with the daemon restart — ${name || 'read-only terminal'}`;
}

/**
 * The marker's detail for that loss: why it offers no Restart. Nothing re-runs a feed; the program
 * that fed it (its feeder) owns it and makes a new terminal when it streams again.
 */
export const READONLY_LOST_DETAIL = 'it was read-only: its feed ended with the restart, and only its feeder can start a new one';

/** The daemon's evidence for a read-only terminal whose feed ended (ManagedProcess.FeedEndedEvidence). */
export const FEED_ENDED_EVIDENCE = 'feed ended';

/** The badge on a read-only terminal, and the label once its feed has ended. */
export const READONLY_LABEL = 'read-only';
export const FEED_ENDED_LABEL = 'feed ended';

/** The brief hint a keystroke into a read-only terminal raises, in place of silently dropping it. */
export const READONLY_KEY_HINT = 'Read-only terminal: input is not sent anywhere';

/** How long that hint stays up after the last refused key. */
export const READONLY_HINT_MS = 1500;
