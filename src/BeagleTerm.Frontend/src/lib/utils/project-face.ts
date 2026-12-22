/**
 * How a project looks in the lists of running programs: two letters and one steady colour, the same on every surface and
 * in every window, so a program is found by its project before anything is read.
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

export function projectFace(name: string): ProjectFace {
  const key = name.trim().toLowerCase();
  let h = 2166136261;
  for (const ch of key) h = Math.imul(h ^ ch.codePointAt(0)!, 16777619) >>> 0;
  const m = monogram(key || '?');
  return { mark: m.length > 1 ? m[0].toUpperCase() + m.slice(1).toLowerCase() : m, color: `hsl(${PROJECT_HUES[h % PROJECT_HUES.length]} 62% ${(h >>> 8) % 2 ? 66 : 48}%)` };
}
