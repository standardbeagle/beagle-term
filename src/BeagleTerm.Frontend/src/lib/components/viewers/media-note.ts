/**
 * The note a video or audio viewer copies for a comment ("Copy mm:ss"): the file's name and the
 * moment the player is at, so the user can paste it into what they type to the agent beside it.
 * Copied, never typed into a terminal.
 */

/** `m:ss`, or `h:mm:ss` from an hour on. Whole seconds, rounded down; anything not a time is 0:00. */
export function formatMediaTime(seconds: number): string {
  const total = Number.isFinite(seconds) && seconds > 0 ? Math.floor(seconds) : 0;
  const h = Math.floor(total / 3600);
  const m = Math.floor((total % 3600) / 60);
  const s = total % 60;
  const ss = String(s).padStart(2, '0');
  return h > 0 ? `${h}:${String(m).padStart(2, '0')}:${ss}` : `${m}:${ss}`;
}

/** `clip.mp4 @ 1:23` */
export function mediaNote(fileName: string, seconds: number): string {
  return `${fileName} @ ${formatMediaTime(seconds)}`;
}
