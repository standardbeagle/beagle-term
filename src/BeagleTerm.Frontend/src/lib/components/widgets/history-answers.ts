/**
 * Answering a conflict in the draft of the before-and-after view. The host names the three texts a question is about
 * and an answer belongs to exactly those, so it is never used for another question.
 */
import type { Plan } from './history-edit';

/** What a question is about; null: that side does not have the file. */
export interface QuestionKey { path: string; base: string | null; belowHash: string | null; commitHash: string | null }

/** `below`: the file as the result has it so far. `commit`: the commit's own. `text`: the whole file, written here. */
export type Take = 'below' | 'commit' | 'text';

export interface Answer extends QuestionKey {
  /** `ask`: no answer, ask although there is a remembered one. */
  take: Take | 'ask';
  text: string | null;
  /** What Apply does: true remembers it, false forgets the one remembered before. */
  remember?: boolean | null;
  /** For one the host remembered: when. */
  rememberedAt?: string | null;
}

export interface Question extends QuestionKey {
  /** False when git ties it to other paths, as for a file renamed two ways. */
  canAnswer: boolean;
  /** The file with git's marks around each conflict, or null when only a whole side can be taken. */
  merged: string | null;
  /** There is a remembered answer, and the user wanted the question all the same. */
  remembered?: boolean;
}

const text = (v: unknown): string | null => (typeof v === 'string' ? v : null);

const key = (v: Record<string, unknown>): QuestionKey =>
  ({ path: text(v.path) ?? '', base: text(v.base), belowHash: text(v.belowHash), commitHash: text(v.commitHash) });

export const extractQuestion = (v: Record<string, unknown>): Question =>
  ({ ...key(v), canAnswer: v.canAnswer === true, merged: text(v.merged), remembered: v.remembered === true });

/** Null for a kind of answer this window does not know. */
export function extractAnswer(v: Record<string, unknown>): Answer | null {
  if (v.take !== 'below' && v.take !== 'commit' && v.take !== 'text' && v.take !== 'ask') return null;
  return { ...key(v), take: v.take, text: text(v.text), remember: typeof v.remember === 'boolean' ? v.remember : null, rememberedAt: text(v.rememberedAt) };
}

export const keyOf = (q: QuestionKey): string => JSON.stringify([q.path, q.base, q.belowHash, q.commitHash]);

/** What the host takes in one plan (`HistoryEditIsValid`). */
export const MAX_ANSWERS = 500;
export const MAX_TEXT = 512 * 1024;

/**
 * The plan with this answer in place of an earlier one to the same question; without `take` the question is open again.
 * When there are too many, the oldest go that nothing `used` lately: they would be asked again only if their texts came back.
 */
export function answer(plan: Plan, question: QuestionKey, take?: Answer['take'], written: string | null = null, used: QuestionKey[] = [], remember: boolean | null = null): Plan {
  const { path, base, belowHash, commitHash } = question;
  const others = (plan.answers ?? []).filter((a) => keyOf(a) !== keyOf(question));
  const needed = new Set(used.map(keyOf));
  const length = () => others.reduce((n, a) => n + (a.text?.length ?? 0), take === 'text' ? written?.length ?? 0 : 0);
  while (take && (others.length >= MAX_ANSWERS || length() > MAX_TEXT)) {
    const tooLong = length() > MAX_TEXT;
    const at = others.findIndex((a) => !needed.has(keyOf(a)) && (!tooLong || a.text !== null));
    // Nothing to spare: the host says that it is too much.
    if (at < 0) break;
    others.splice(at, 1);
  }
  return { ...plan, answers: take ? [...others, { path, base, belowHash, commitHash, take, text: take === 'text' ? written : null, remember }] : others };
}

/** Short and on one line, for the name of a version. */
export function fileName(path: string): string {
  const name = [...path.slice(path.lastIndexOf('/') + 1).replace(/\p{Cc}/gu, '?')];
  return name.length > 60 ? `${name.slice(0, 59).join('')}…` : name.join('');
}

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
 * here, also when a mark is not one this view can tell for certain, by its length (a repository can set it), nested in
 * another, or a line of the file that looks like one: it would be saved as text of the file, or cut a side in two.
 */
export function editable(question: Question): string | null {
  if (question.merged === null || lineEnd(question.merged) === null) return null;
  const edited = question.merged.replace(/\r\n/g, '\n')
    .replace(/^<{7} [0-9a-f]{40,64}(:.*)?$/gm, BELOW)
    .replace(/^>{7} [0-9a-f]{40,64}(:.*)?$/gm, COMMIT)
    .replace(/^\|{7} [0-9a-f]{40,64}(:.*)?$/gm, BEFORE);
  const found = hunks(edited);
  const lines = edited.split('\n');
  const clear = found.every((h) => lines.slice(h.from, h.to).filter((l) => l === BETWEEN).length === 1);
  const rest = lines.filter((_, i) => !found.some((h) => i >= h.from && i <= h.to));
  const inside = found.some((h) => hasMarks([...h.below, ...h.commit].join('\n')));
  return found.length && clear && !inside && !hasMarks(rest.join('\n')) ? edited : null;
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
  /^(<{7,}|>{7,}|\|{7,})( |$)/m.test(edited);

const lone = (lines: string[]): number => lines.filter((l) => l === BETWEEN).length;

/**
 * Whether the text cannot be saved yet: a mark is left, or a `=======` that the file did not have outside its conflicts,
 * which is what stays when the other two were deleted by hand.
 */
export function unsettled(start: string, edited: string): boolean {
  const own = lone(start.split('\n')) - hunks(start).length;
  return hasMarks(edited) || lone(edited.split('\n')) > own;
}

/** What goes to the host: the text with the line ends the file has. */
export const written = (question: Question, edited: string): string =>
  lineEnd(question.merged ?? '') === '\r\n' ? edited.replace(/\n/g, '\r\n') : edited;
