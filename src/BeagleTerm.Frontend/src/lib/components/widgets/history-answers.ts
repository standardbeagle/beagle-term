/**
 * Answering a conflict in the draft of the before-and-after view. The host names the three texts a question is about
 * and an answer belongs to exactly those, so it is never used for another question.
 */
import type { Plan } from './history-edit';

/** What a question is about; null: that side does not have the file. */
export interface QuestionKey { path: string; base: string | null; belowHash: string | null; commitHash: string | null }

/** `below`: the file as the result has it so far. `commit`: the commit's own. `text`: the whole file, written here. */
export type Take = 'below' | 'commit' | 'text';

export interface Answer extends QuestionKey { take: Take; text: string | null }

export interface Question extends QuestionKey {
  /** False when git ties it to other paths, as for a file renamed two ways. */
  canAnswer: boolean;
  /** The file with git's marks around each conflict, or null when only a whole side can be taken. */
  merged: string | null;
}

const text = (v: unknown): string | null => (typeof v === 'string' ? v : null);

const key = (v: Record<string, unknown>): QuestionKey =>
  ({ path: text(v.path) ?? '', base: text(v.base), belowHash: text(v.belowHash), commitHash: text(v.commitHash) });

export const extractQuestion = (v: Record<string, unknown>): Question =>
  ({ ...key(v), canAnswer: v.canAnswer === true, merged: v.canWrite === true ? text(v.merged) : null });

/** Null for a kind of answer this window does not know. */
export function extractAnswer(v: Record<string, unknown>): Answer | null {
  return v.take === 'below' || v.take === 'commit' || v.take === 'text' ? { ...key(v), take: v.take, text: text(v.text) } : null;
}

export const keyOf = (q: QuestionKey): string => JSON.stringify([q.path, q.base, q.belowHash, q.commitHash]);

/** The plan with this answer in place of an earlier one to the same question; without `take` the question is open again. */
export function answer(plan: Plan, question: QuestionKey, take?: Take, written: string | null = null): Plan {
  const { path, base, belowHash, commitHash } = question;
  const others = (plan.answers ?? []).filter((a) => keyOf(a) !== keyOf(question));
  return { ...plan, answers: take ? [...others, { path, base, belowHash, commitHash, take, text: take === 'text' ? written : null }] : others };
}

export const fileName = (path: string): string => path.slice(path.lastIndexOf('/') + 1);

/** A text box keeps one kind of line end only, so a file that mixes them cannot be written there unchanged. */
export function lineEnd(whole: string): '\n' | '\r\n' | null {
  const all = whole.match(/\r\n|\r|\n/g) ?? [];
  const kinds = new Set(all);
  if (kinds.size === 0) return '\n';
  const [only] = kinds;
  return kinds.size === 1 && only !== '\r' ? (only as '\n' | '\r\n') : null;
}

const BELOW = '<<<<<<< already in the result';
const COMMIT = '>>>>>>> from your commit';
const BEFORE = '||||||| before both';
const BETWEEN = '=======';

/**
 * The text to edit: plain line ends, and marks that say in words what git names by hash. Null when it cannot be edited
 * here, also when no mark is recognised (a repository can set their length): they would be saved as text of the file.
 */
export function editable(question: Question): string | null {
  if (question.merged === null || lineEnd(question.merged) === null) return null;
  const edited = question.merged.replace(/\r\n/g, '\n')
    .replace(/^<{7} [0-9a-f]{40,64}(:.*)?$/gm, BELOW)
    .replace(/^>{7} [0-9a-f]{40,64}(:.*)?$/gm, COMMIT)
    .replace(/^\|{7} [0-9a-f]{40,64}(:.*)?$/gm, BEFORE);
  return hunks(edited).length ? edited : null;
}

/** One place both sides changed: the lines `from` to `to` of the text, marks included. */
export interface Hunk { from: number; to: number; below: string[]; commit: string[] }

/** The conflicts still marked in the text. */
export function hunks(edited: string): Hunk[] {
  const lines = edited.split('\n');
  const found: Hunk[] = [];
  for (let from = lines.indexOf(BELOW); from >= 0; from = lines.indexOf(BELOW, from + 1)) {
    const to = lines.indexOf(COMMIT, from);
    const between = lines.indexOf(BETWEEN, from);
    if (to < 0 || between < 0 || between > to) continue;
    const before = lines.indexOf(BEFORE, from);
    found.push({
      from, to, below: lines.slice(from + 1, before > 0 && before < between ? before : between), commit: lines.slice(between + 1, to),
    });
  }
  return found;
}

export function settle(edited: string, hunk: Hunk, lines: string[]): string {
  const all = edited.split('\n');
  all.splice(hunk.from, hunk.to - hunk.from + 1, ...lines);
  return all.join('\n');
}

/** Whether a mark is left, a lone half of one included: that is never an answer. */
export const hasMarks = (edited: string): boolean =>
  /^(<{7}|>{7}|\|{7})( |$)/m.test(edited);

/** What goes to the host: the text with the line ends the file has. */
export const written = (question: Question, edited: string): string =>
  lineEnd(question.merged ?? '') === '\r\n' ? edited.replace(/\n/g, '\r\n') : edited;
