/**
 * Clean-ups that the commit messages themselves ask for, by fixed rules: git's `fixup!`, `squash!` and `amend!`
 * titles, and a commit that says it reverts an earlier one. Only offered: each is an ordinary edit of the draft.
 */
import { drop, foldInto, joinMessages, leads, short, stepOf, type Edit, type Plan, type Texts } from './history-edit';

export interface Suggestion {
  /** The later commit, which asks for it. */
  hash: string;
  /** The commit to look at afterwards; null when neither is left. */
  target: string | null;
  text: string;
  reason: string;
  edit: Edit;
}

/** A commit as it is on the branch. */
interface Original { hash: string; subject: string }

const ASKS = /^(fixup|squash|amend)! +/;
const REVERTS = /^This reverts commit ([0-9a-f]{7,64})\b/m;

/** The commit `git rebase --autosquash` would take: one with this title, else with this hash, else one whose title begins so. */
function wanted(rest: string, older: readonly Original[]): string | undefined {
  return (older.find((c) => c.subject === rest)
    ?? older.find((c) => /^[0-9a-f]{7,64}$/.test(rest) && c.hash.startsWith(rest))
    ?? older.find((c) => c.subject.startsWith(rest)))?.hash;
}

/** The message without its title paragraph. */
const bodyOf = (message: string): string => message.replace(/\r\n?/g, '\n').trimStart().replace(/^[^\n]+(\n[^\n]+)*/, '').trim();

function fold(plan: Plan, { hash }: Original, older: readonly Original[], texts: Texts): Suggestion | null {
  let rest = texts.subject(hash);
  const kind = ASKS.exec(rest)?.[1];
  if (!kind) return null;
  while (ASKS.test(rest)) rest = rest.replace(ASKS, '');
  const target = rest ? wanted(rest, older) : undefined;
  let next = target === undefined ? null : foldInto(plan, hash, target);
  if (target === undefined || !next) return null;
  const into = next.steps[stepOf(next, target)][0];
  const name = `“${short(texts.subject(into))}”`;
  if (kind !== 'fixup') {
    const [old, own] = [texts.message(into), texts.message(hash)];
    if (old === null || own === null) return null;
    const body = bodyOf(own);
    // Without a text of its own there is nothing to join or to put in place.
    if (body) next = { ...next, messages: { ...next.messages, [into]: kind === 'amend' ? body : joinMessages(old, body) } };
  }
  const how = { fixup: 'keep that message', squash: 'join the messages', amend: 'use the new message' }[kind as 'fixup' | 'squash' | 'amend'];
  return {
    hash, target: into,
    text: `Fold “${short(texts.subject(hash))}” into ${name}`,
    reason: `Its title starts with “${kind}!”: ${how}.`,
    edit: { name: `Folded “${short(texts.subject(hash))}” into ${name}`, plan: next },
  };
}

function undo(plan: Plan, { hash }: Original, older: readonly Original[], texts: Texts): Suggestion | null {
  const named = REVERTS.exec(texts.message(hash) ?? '')?.[1];
  const target = named && older.find((c) => c.hash.startsWith(named))?.hash;
  // With something folded in, dropping would take that along.
  const alone = (h: string): boolean => plan.steps[stepOf(plan, h)]?.length === 1;
  if (!target || !alone(hash) || !alone(target)) return null;
  const names = `“${short(texts.subject(target))}” and “${short(texts.subject(hash))}”`;
  return {
    hash, target: null,
    text: `Drop ${names}`,
    reason: 'The later one says that it reverts the earlier one. “Final files” shows whether anything else goes with them.',
    edit: { name: `Dropped ${names}`, plan: drop(drop(plan, target)!, hash)! },
  };
}

const RULES = [fold, undo];

function each(plan: Plan, commits: readonly Original[], texts: Texts, rule: typeof fold): Suggestion[] {
  return commits.flatMap((commit, i) => (leads(plan, commit.hash) ? rule(plan, commit, commits.slice(0, i), texts) ?? [] : []));
}

/** `commits` is the branch as it is, oldest first. */
export function suggest(plan: Plan, commits: readonly Original[], texts: Texts): Suggestion[] {
  return RULES.flatMap((rule) => each(plan, commits, texts, rule));
}

/** Every suggestion as one edit. One that no longer fits after the ones before it is left out. */
export function takeAll(plan: Plan, commits: readonly Original[], textsFor: (plan: Plan) => Texts): Edit | null {
  let next = plan;
  let taken = 0;
  for (const rule of RULES) {
    for (const [i, commit] of commits.entries()) {
      const made = leads(next, commit.hash) ? rule(next, commit, commits.slice(0, i), textsFor(next)) : null;
      if (!made) continue;
      next = made.edit.plan;
      taken++;
    }
  }
  return taken ? { name: `Took ${taken} ${taken === 1 ? 'suggestion' : 'suggestions'}`, plan: next } : null;
}
