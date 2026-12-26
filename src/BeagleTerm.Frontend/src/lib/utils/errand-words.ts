/** The words of what waits for the user outside BeagleTerm (`PostErrand`), the same in the window and on the phone. */
import { type Post } from '$lib/stores/post-model';
import { clock } from './formats.svelte';

/** Since when it waits, or how it ended, on the user's own clock. */
export function errandWhen(p: Post, now: number): string {
  const e = p.errand;
  const until = e?.until ? clock(Date.parse(e.until), now) : null;
  if (e?.state === 'ran-out') return until ? `Ran out at ${until}` : 'Ran out';
  if (e?.state === 'failed') return e.said ?? 'It failed';
  const since = `since ${clock(Date.parse(p.postedAt), now)}`;
  return until ? `${since}, until ${until}` : since;
}
