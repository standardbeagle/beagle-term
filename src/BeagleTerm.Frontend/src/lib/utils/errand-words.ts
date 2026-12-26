/** The words of what waits for the user outside BeagleTerm (`PostErrand`), the same in the window and on the phone. */
import { noticeHeadline, type Post } from '$lib/stores/post-model';
import { clock } from './formats.svelte';

/** How many wait, and how many ended without the user. */
export function errandCount(errands: readonly Post[]): string {
  const ended = errands.filter((p) => p.errand?.state !== 'waiting').length;
  const waiting = errands.length - ended;
  return [
    ...(waiting ? [`${waiting} ${waiting === 1 ? 'thing waits' : 'things wait'} for you`] : []),
    ...(ended ? [`${ended} ended without you`] : [])
  ].join(', ');
}

/** What a screen reader is told when they change; it goes into a region that is always there, or it is often not read out. */
export const errandsSaid = (errands: readonly Post[]): string =>
  errands.length === 0 ? '' : errands.length > 1 ? errandCount(errands) : `Waits for you: ${noticeHeadline(errands[0])}`;

/** Since when it waits, or how it ended, on the user's own clock. */
export function errandWhen(p: Post, now: number): string {
  const e = p.errand;
  const until = e?.until ? clock(Date.parse(e.until), now) : null;
  if (e?.state === 'ran-out') return until ? `Ran out at ${until}` : 'Ran out';
  if (e?.state === 'failed') return e.said ?? 'It failed';
  const since = `since ${clock(Date.parse(p.postedAt), now)}`;
  return until ? `${since}, until ${until}` : since;
}
