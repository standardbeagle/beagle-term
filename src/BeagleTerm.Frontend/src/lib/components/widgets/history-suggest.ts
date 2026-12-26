/**
 * Clean-ups that the commit messages themselves ask for, by fixed rules: git's `fixup!`, `squash!` and `amend!`
 * titles, and a commit that says it reverts an earlier one. Only offered: each is an ordinary edit of the draft.
 */
import { drop, joinMessages, leads, short, stepOf, type Edit, type Plan, type Texts } from './history-edit';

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
export interface Original { hash: string; subject: string; message: string | null; outcome?: string }

type Kind = 'fixup' | 'squash' | 'amend';
interface Ask { kind: Kind; target: string }

const ASKS = /^(fixup|squash|amend)! +/;
/** The whole line, as `git revert` writes it, also with `--reference`: "… only for Windows" is not a revert of all of it. */
const REVERTS = /^This reverts commit ([0-9a-f]{7,64})(?: \(.*, \d{4}-\d\d-\d\d\))?\.?$/m;

/** Left out of the result, so there is nothing to fold into or to take back. */
const isGone = (c: Original): boolean => c.outcome === 'already-there';

/** What this commit's title asks for, of the ones before it: that title, else that hash, else one that begins so. */
function askOf(commits: readonly Original[], hash: string, texts: Texts): Ask | null {
  let rest = texts.subject(hash);
  const kind = ASKS.exec(rest)?.[1] as Kind | undefined;
  if (!kind) return null;
  while (ASKS.test(rest)) rest = rest.replace(ASKS, '');
  if (!rest) return null;
  const older = commits.slice(0, commits.findIndex((c) => c.hash === hash)).filter((c) => !isGone(c));
  const named = /^[0-9a-f]{4,64}$/i.test(rest) ? older.filter((c) => c.hash.startsWith(rest.toLowerCase())) : [];
  const target = older.find((c) => c.subject === rest) ?? (named.length === 1 ? named[0] : older.find((c) => c.subject.startsWith(rest)));
  return target ? { kind, target: target.hash } : null;
}

/** The message without its title paragraph. */
const bodyOf = (message: string | null): string =>
  (message ?? '').replace(/\r\n?/g, '\n').trimStart().replace(/^[^\n]+(\n[^\n]+)*/, '').trim();

/**
 * The message git gives these commits as one: `squash!` adds its text, and `amend!` puts its own in place of
 * the first one's, or adds it once a `squash!` is in there.
 */
function messageOf(step: readonly string[], commits: readonly Original[], texts: Texts): string | null {
  let message = commits.find((c) => c.hash === step[0])?.message ?? null;
  let joined = false;
  for (const hash of step.slice(1)) {
    const ask = askOf(commits, hash, texts);
    const body = bodyOf(texts.message(hash));
    if (message === null || !ask || ask.kind === 'fixup' || !body) continue;
    if (ask.kind === 'amend' && ask.target !== step[0]) continue;
    message = ask.kind === 'amend' && !joined ? body : joinMessages(message, body, true);
    joined ||= ask.kind === 'squash';
  }
  return message;
}

/** `step` among the ones folded into `into`, in the order they have on the branch. */
function foldInOrder(plan: Plan, step: readonly string[], into: number, commits: readonly Original[]): string[][] {
  const place = (hash: string): number => commits.findIndex((c) => c.hash === hash);
  const target = plan.steps[into];
  const later = target.findIndex((h, i) => i > 0 && place(h) > place(step[0]));
  const at = later < 0 ? target.length : later;
  return plan.steps.flatMap((s) => (s === target ? [[...s.slice(0, at), ...step, ...s.slice(at)]] : s[0] === step[0] ? [] : [s]));
}

function fold(plan: Plan, hash: string, commits: readonly Original[], texts: Texts): Suggestion | null {
  const ask = askOf(commits, hash, texts);
  const at = ask ? stepOf(plan, ask.target) : -1;
  if (!ask || at < 0 || plan.steps[at][0] === hash) return null;
  const into = plan.steps[at][0];
  const step = plan.steps[stepOf(plan, hash)];
  const steps = foldInOrder(plan, step, at, commits);
  const name = `“${short(texts.subject(into))}”`;
  const body = bodyOf(texts.message(hash));
  const now = texts.message(into);
  if (ask.kind !== 'fixup' && (now === null || texts.message(hash) === null)) return null;

  let messages = plan.messages;
  let how = `${name} keeps its message`;
  if (ask.kind !== 'fixup' && body) {
    // A message the user wrote or joined is only ever added to.
    const own = plan.messages[into] !== undefined && plan.messages[into] !== messageOf(plan.steps[at], commits, texts);
    const next = own ? null : messageOf(steps.find((s) => s[0] === into)!, commits, texts);
    if (ask.kind === 'squash') {
      messages = { ...messages, [into]: next ?? joinMessages(now!, body, true) };
      how = 'the messages are joined';
    } else if (next !== null && ask.target === into) {
      messages = { ...messages, [into]: next };
      how = plan.steps[at].some((h) => askOf(commits, h, texts)?.kind === 'squash') ? 'its message is added' : 'its message replaces the earlier one';
    } else {
      how = `${name} keeps its message, and the new one is left out`;
    }
  }
  const text = `“${short(texts.subject(hash))}” into ${name}`;
  return {
    hash, target: into,
    text: `Fold ${text}`,
    reason: `Its title starts with “${ask.kind}!”: ${how}.`,
    edit: { name: `Folded ${text}`, plan: { ...plan, steps, messages } },
  };
}

/** The one earlier commit that this one says it reverts, whole. Null when it names more: some of it would come back. */
function revertedBy(hash: string, commits: readonly Original[], texts: Texts): string | null {
  const message = (texts.message(hash) ?? '').replace(/\r\n?/g, '\n');
  const named = REVERTS.exec(message)?.[1];
  if (!named || message.match(/\breverts\s+commit\b/gi)?.length !== 1) return null;
  const older = commits.slice(0, commits.findIndex((c) => c.hash === hash)).filter((c) => c.hash.startsWith(named));
  return older.length === 1 && !isGone(older[0]) ? older[0].hash : null;
}

function undo(plan: Plan, hash: string, commits: readonly Original[], texts: Texts): Suggestion | null {
  const target = revertedBy(hash, commits, texts);
  // With something folded in, dropping would take that along.
  const alone = (h: string): boolean => plan.steps[stepOf(plan, h)]?.length === 1;
  if (!target || !alone(hash) || !alone(target)) return null;
  // Reverted in turn: those two go together, and the first commit stays with its message.
  if (plan.steps.some((s) => revertedBy(s[0], commits, texts) === hash)) return null;
  const names = `“${short(texts.subject(target))}” and “${short(texts.subject(hash))}”`;
  return {
    hash, target: null,
    text: `Drop ${names}`,
    reason: 'The later one says that it reverts the earlier one. Anything else it changed goes too: “Final files” shows it.',
    edit: { name: `Dropped ${names}`, plan: drop(drop(plan, target)!, hash)! },
  };
}

/** `commits` is the branch as it is, oldest first. */
export function suggest(plan: Plan, commits: readonly Original[], texts: Texts): Suggestion[] {
  const open = commits.filter((c) => leads(plan, c.hash) && !isGone(c)).map((c) => c.hash);
  return [fold, undo].flatMap((rule) => open.flatMap((hash) => rule(plan, hash, commits, texts) ?? []));
}

/** Every fold as one edit. A drop takes files along when the revert did more than it says, so each is chosen by itself. */
export function foldAll(plan: Plan, commits: readonly Original[], textsFor: (plan: Plan) => Texts): (Edit & { count: number }) | null {
  let next = plan;
  let count = 0;
  for (const commit of commits) {
    const made = leads(next, commit.hash) && !isGone(commit) ? fold(next, commit.hash, commits, textsFor(next)) : null;
    if (!made) continue;
    next = made.edit.plan;
    count++;
  }
  return count ? { name: `Took ${count} suggested ${count === 1 ? 'fold' : 'folds'}`, plan: next, count } : null;
}
