/**
 * Clean-ups that the commit messages themselves ask for, by fixed rules: git's `fixup!`, `squash!` and `amend!`
 * titles, and a commit that says it reverts an earlier one. Only offered: each is an ordinary edit of the draft.
 */
import { commitOf, pieceOf } from './history-split';
import { drop, joinMessages, leads, short, stepOf, type Edit, type Plan, type Texts } from './history-edit';

export interface Suggestion {
  /** The later commit, which asks for it. */
  hash: string;
  /** The commit to look at afterwards; null when neither is left. */
  target: string | null;
  text: string;
  reason: string;
  /** A new message is not used. */
  leavesOut?: boolean;
  edit: Edit;
}

/** A commit as it is on the branch. */
export interface Original { hash: string; subject: string; message: string | null; outcome?: string }

type Kind = 'fixup' | 'squash' | 'amend';
interface Ask { kind: Kind; target: string }

const ASKS = /^(fixup|squash|amend)! +/;
/** The whole line, as `git revert` writes it, also with `--reference`: "… only for Windows" is not a revert of all of it. */
const REVERTS = /^This reverts commit ([0-9a-f]{7,64})(?: \(.*, \d{4}-\d\d-\d\d\))?\.?$/m;

/** Nothing of it is in the result, so there is nothing to fold into or to take back. */
const isGone = (c: Original): boolean => c.outcome === 'already-there' || c.outcome === 'empty';

/** The branch and what its messages ask for, each worked out once. */
class Branch {
  private readonly places: Map<string, number>;
  private readonly asks = new Map<string, Ask | null>();
  private readonly reverts = new Map<string, string | null>();

  constructor(readonly commits: readonly Original[], public texts: Texts) {
    this.places = new Map(commits.map((c, i) => [c.hash, i]));
  }

  place(hash: string): number { return this.places.get(hash) ?? -1; }

  /** With another message, a commit can ask for something else. */
  changed(hash: string, texts: Texts): void {
    this.texts = texts;
    this.asks.delete(hash);
  }

  ask(hash: string): Ask | null {
    if (!this.asks.has(hash)) this.asks.set(hash, this.askOf(hash));
    return this.asks.get(hash)!;
  }

  reverted(hash: string): string | null {
    if (!this.reverts.has(hash)) this.reverts.set(hash, this.revertedBy(hash));
    return this.reverts.get(hash)!;
  }

  private older(hash: string): Original[] { return this.commits.slice(0, Math.max(this.place(hash), 0)).filter((c) => !isGone(c)); }

  /** What the title asks for, of the commits before it: that title, else that hash, else one that begins so. */
  private askOf(hash: string): Ask | null {
    let rest = this.texts.subject(hash);
    const kind = ASKS.exec(rest)?.[1] as Kind | undefined;
    if (!kind) return null;
    while (ASKS.test(rest)) rest = rest.replace(ASKS, '');
    if (!rest) return null;
    const older = this.older(hash);
    const named = /^[0-9a-f]{4,64}$/i.test(rest) ? older.filter((c) => c.hash.startsWith(rest.toLowerCase())) : [];
    const one = new Set(named.map((c) => commitOf(c.hash))).size === 1;
    const target = older.find((c) => c.subject === rest) ?? (one ? named[0] : older.find((c) => c.subject.startsWith(rest)));
    // Of a commit that is split, the last piece is the one that is still that commit.
    return target ? { kind, target: older.filter((c) => commitOf(c.hash) === commitOf(target.hash)).at(-1)!.hash } : null;
  }

  /** The one earlier commit that it says it reverts, whole. Null when it names any other: that one's change would come back. */
  private revertedBy(hash: string): string | null {
    const message = (this.texts.message(hash) ?? '').replace(/\r\n?/g, '\n');
    const named = REVERTS.exec(message)?.[1];
    if (!named) return null;
    const older = this.older(hash).filter((c) => c.hash.startsWith(named));
    const others = message.match(/\b[0-9a-f]{7,64}\b/gi)?.some((h) => !older[0]?.hash.startsWith(h.toLowerCase()));
    return older.length === 1 && !others ? older[0].hash : null;
  }
}

/** The message without its title paragraph. */
const bodyOf = (message: string | null): string =>
  (message ?? '').replace(/\r\n?/g, '\n').trimStart().replace(/^[^\n]+(\n[^\n]+)*/, '').trim();

/**
 * The message git gives these commits as one: `squash!` adds its text, and `amend!` puts its own in place of
 * the first one's, or adds it once a `squash!` is in there.
 */
function messageOf(step: readonly string[], branch: Branch): string | null {
  let message = branch.commits[branch.place(step[0])]?.message ?? null;
  let joined = false;
  for (const hash of step.slice(1)) {
    const ask = branch.ask(hash);
    if (message === null || !ask || ask.kind === 'fixup') continue;
    const body = bodyOf(branch.texts.message(hash));
    if (body && (ask.kind === 'squash' || commitOf(ask.target) === commitOf(step[0]))) {
      message = ask.kind === 'amend' && !joined ? body : joinMessages(message, body, true);
    }
    joined ||= ask.kind === 'squash';
  }
  return message;
}

/** `step` among the ones folded into `into`, in the order they have on the branch. */
function foldInOrder(plan: Plan, step: readonly string[], into: number, branch: Branch): string[][] {
  const target = plan.steps[into];
  const later = target.findIndex((h, i) => i > 0 && branch.place(h) > branch.place(step[0]));
  const at = later < 0 ? target.length : later;
  return plan.steps.flatMap((s) => (s === target ? [[...s.slice(0, at), ...step, ...s.slice(at)]] : s[0] === step[0] ? [] : [s]));
}

function fold(plan: Plan, hash: string, branch: Branch): Suggestion | null {
  const { texts } = branch;
  const ask = branch.ask(hash);
  const at = ask ? stepOf(plan, ask.target) : -1;
  if (!ask || at < 0 || plan.steps[at][0] === hash) return null;
  // The user wrote or joined a message here, which a fixup would leave out.
  if (ask.kind === 'fixup' && plan.messages[hash] !== undefined) return null;
  const into = plan.steps[at][0];
  const steps = foldInOrder(plan, plan.steps[stepOf(plan, hash)], at, branch);
  const name = `“${short(texts.subject(into))}”`;
  const body = bodyOf(texts.message(hash));
  const now = texts.message(into);
  if (ask.kind !== 'fixup' && (now === null || texts.message(hash) === null)) return null;

  let messages = plan.messages;
  let how = `${name} keeps its message`;
  let leavesOut = false;
  if (ask.kind !== 'fixup' && body) {
    // Only the message these rules gave is worked out again. The user's choice, also to keep the old one, is only added to.
    const ours = now === messageOf(plan.steps[at], branch);
    const step = steps.find((s) => s[0] === into)!;
    if (!ours && `\n\n${now}\n\n`.includes(`\n\n${body}\n\n`)) {
      how = 'its message is already there';
    } else if (ask.kind === 'squash') {
      messages = { ...messages, [into]: ours ? messageOf(step, branch)! : joinMessages(now!, body, true) };
      how = 'the messages are joined';
    } else if (ours && commitOf(ask.target) === commitOf(into)) {
      messages = { ...messages, [into]: messageOf(step, branch)! };
      how = step.slice(0, step.indexOf(hash)).some((h) => branch.ask(h)?.kind === 'squash') ? 'its message is added' : 'its message replaces the earlier one';
    } else {
      how = `${name} keeps its message, and the new one is left out`;
      leavesOut = true;
    }
  }
  const text = `“${short(texts.subject(hash))}” into ${name}`;
  return {
    hash, target: into,
    text: `Fold ${text}`,
    reason: `Its title starts with “${ask.kind}!”: ${how}.`,
    leavesOut,
    edit: { name: `Folded ${text}`, plan: { ...plan, steps, messages } },
  };
}

function undo(plan: Plan, hash: string, branch: Branch): Suggestion | null {
  const target = branch.reverted(hash);
  // With something folded in, dropping would take that along.
  const alone = (h: string): boolean => plan.steps[stepOf(plan, h)]?.length === 1;
  // The message speaks of the whole commit, not of a part of it.
  if (!target || pieceOf(hash) || pieceOf(target) || !alone(hash) || !alone(target)) return null;
  // Reverted in turn: those two go together, and the first commit stays with its message.
  if (plan.steps.some((s) => branch.reverted(s[0]) === hash)) return null;
  const names = `“${short(branch.texts.subject(target))}” and “${short(branch.texts.subject(hash))}”`;
  return {
    hash, target: null,
    text: `Drop ${names}`,
    reason: 'The later one says that it reverts the earlier one. Anything else it changed goes too: “Final files” shows it.',
    edit: { name: `Dropped ${names}`, plan: drop(drop(plan, target)!, hash)! },
  };
}

/** `commits` is the branch as it is, oldest first. */
export function suggest(plan: Plan, commits: readonly Original[], texts: Texts): Suggestion[] {
  const branch = new Branch(commits, texts);
  const open = commits.filter((c) => !isGone(c) && leads(plan, c.hash)).map((c) => c.hash);
  return [fold, undo].flatMap((rule) => open.flatMap((hash) => rule(plan, hash, branch) ?? []));
}

/**
 * Every fold that keeps all text, as one edit. A fold that leaves a message out is chosen by itself, and so is a
 * drop: it takes files along when the revert did more than it says.
 */
export function foldAll(plan: Plan, commits: readonly Original[], textsFor: (plan: Plan) => Texts): (Edit & { count: number }) | null {
  const branch = new Branch(commits, textsFor(plan));
  let next = plan;
  let count = 0;
  for (const commit of commits) {
    const made = !isGone(commit) && leads(next, commit.hash) ? fold(next, commit.hash, branch) : null;
    if (!made || made.leavesOut) continue;
    next = made.edit.plan;
    branch.changed(made.target!, textsFor(next));
    count++;
  }
  return count ? { name: `Took ${count} suggested ${count === 1 ? 'fold' : 'folds'}`, plan: next, count } : null;
}
