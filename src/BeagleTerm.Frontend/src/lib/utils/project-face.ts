/**
 * How a project looks in the lists of running programs: two letters and one steady colour, the same on every surface, so a
 * program is found by its project before anything is read. The colour is the same in every window. The letters are too,
 * except when two projects would share them: the one met second takes a later letter of its name (`storefront` St,
 * `storyteller` So), and both keep theirs for as long as the page lives.
 *
 * The hue comes from the name alone. Amber (needs you), green (done) and red (failed) are never a project's: those
 * colours mean a state. Drawn as a tint behind text in the theme's own colour, so contrast never depends on it.
 */
import { monogram } from './monogram';

export interface ProjectFace {
  mark: string;
  color: string;
}

/** Cool and rose hues, far enough apart to be told from their neighbours; each comes light or deep, so two on one hue still differ more often than not. */
export const PROJECT_HUES: readonly number[] = [174, 194, 212, 232, 258, 284, 310, 334];

/** Which project has which letters, for the life of the page: a few dozen names at most. */
const markOwner = new Map<string, string>();
const markByProject = new Map<string, string>();

function markOf(key: string): string {
  const had = markByProject.get(key);
  if (had) return had;
  const [first, second] = Array.from(monogram(key || '?'));
  const cased = (letter: string | undefined) => first.toUpperCase() + (letter ?? '').toLowerCase();
  const own = cased(second);
  const later = Array.from(key).slice(2).filter((c) => /[\p{L}\p{N}]/u.test(c)).map(cased);
  const mark = [own, ...later].find((m) => !markOwner.has(m)) ?? own;
  if (!markOwner.has(mark)) markOwner.set(mark, key);
  markByProject.set(key, mark);
  return mark;
}

export function projectFace(name: string): ProjectFace {
  const key = name.trim().toLowerCase();
  let h = 2166136261;
  for (const ch of key) h = Math.imul(h ^ ch.codePointAt(0)!, 16777619) >>> 0;
  return { mark: markOf(key), color: `hsl(${PROJECT_HUES[h % PROJECT_HUES.length]} 62% ${(h >>> 8) % 2 ? 66 : 48}%)` };
}
