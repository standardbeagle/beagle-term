/**
 * Where a video or audio was when the overlay handed it to a panel ("Open in panel"), so the panel
 * carries on from that moment instead of starting over.
 *
 * The overlay's player and the panel's are two elements: the overlay closes as the panel opens, and
 * the panel loads the file afresh. So the overlay leaves its position here, keyed by the path it
 * resolved (the path the panel is opened with), and the panel's player takes it once — when its
 * metadata has loaded, which is when a seek can land. A hand-off nobody takes goes stale quickly, so
 * a later, unrelated viewer of the same file starts at the beginning as it always did.
 */

export interface MediaPosition {
  /** Seconds into the media. */
  time: number;
  /** Whether it was playing (not paused) when handed off. */
  playing: boolean;
}

/** A hand-off older than this is not the one the panel opening now was for. */
export const HANDOFF_TTL_MS = 15_000;

const pending = new Map<string, { position: MediaPosition; at: number }>();

/** Leaves `position` for the next player of `path` to take. */
export function handOffMedia(path: string, position: MediaPosition, now: number = Date.now()): void {
  if (!path) return;
  const time = Number.isFinite(position.time) && position.time > 0 ? position.time : 0;
  if (time === 0 && !position.playing) {
    pending.delete(path);
    return;
  }
  pending.set(path, { position: { time, playing: position.playing }, at: now });
}

/** The position left for `path`, once: a second call, or one after the hand-off went stale, gets nothing. */
export function takeMediaHandoff(path: string, now: number = Date.now()): MediaPosition | undefined {
  const entry = pending.get(path);
  if (!entry) return undefined;
  pending.delete(path);
  return now - entry.at <= HANDOFF_TTL_MS ? entry.position : undefined;
}
