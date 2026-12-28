/**
 * Editing the draft of the before-and-after view: every edit is a new plan, so any of them can be
 * undone. The host keeps the plans (`git.history.edit`, `git.history.goto`) and works out the result.
 */

import type { Answer } from './history-answers';
import type { Split } from './history-split';

/**
 * Oldest first. Each step becomes one commit, made of its hashes, with the first one's message. `messages` are
 * the ones the user wrote, by commit: they stay while that commit is folded or dropped, and count again after.
 * `answers` stay too, also those that fit no question now.
 */
export interface Plan { steps: string[][]; dropped: string[]; messages: Record<string, string>; answers?: Answer[]; uncommitted?: Uncommitted[]; splits?: Split[] }

/** A changed file that goes into the commit `into`. */
/** Some of a file's changes, by their places in the diff between the two texts that `diff` names. */
export interface Chosen { parts: number[]; diff: string }
/** Without `parts` the whole file. */
export interface Uncommitted extends Partial<Chosen> { path: string; into: string }

/** An edit and what the Versions strip calls it. */
export interface Edit { name: string; plan: Plan }

const without = (steps: string[][], hash: string): string[][] =>
  steps.map((s) => s.filter((h) => h !== hash)).filter((s) => s.length);

export const stepOf = (plan: Plan, hash: string): number => plan.steps.findIndex((s) => s.includes(hash));

/** Whether this hash stands for its whole commit: the others in a step are folded into the first. */
export const leads = (plan: Plan, hash: string): boolean => plan.steps.some((s) => s[0] === hash);

/** One place towards the newest (1) or the oldest (-1) commit; null when it is there already. */
export function move(plan: Plan, hash: string, by: 1 | -1): Plan | null {
  const from = stepOf(plan, hash);
  const to = from + by;
  if (from < 0 || to < 0 || to >= plan.steps.length) return null;
  const steps = [...plan.steps];
  [steps[from], steps[to]] = [steps[to], steps[from]];
  return { ...plan, steps };
}

/** Into the commit below, which keeps its message. */
export function foldDown(plan: Plan, hash: string): Plan | null {
  const at = stepOf(plan, hash);
  if (at < 1) return null;
  const steps = plan.steps.filter((_, i) => i !== at);
  steps[at - 1] = [...plan.steps[at - 1], ...plan.steps[at]];
  return { ...plan, steps };
}

/** Into any other commit, which keeps its place and its message. */
export function foldInto(plan: Plan, hash: string, target: string): Plan | null {
  const [from, to] = [stepOf(plan, hash), stepOf(plan, target)];
  if (from < 0 || to < 0 || from === to) return null;
  const steps = plan.steps.map((s, i) => (i === to ? [...s, ...plan.steps[from]] : s)).filter((_, i) => i !== from);
  return { ...plan, steps };
}

/** Right after the commit `below`, or first without one; null when it is there already. */
export function moveAfter(plan: Plan, hash: string, below: string | null): Plan | null {
  const from = stepOf(plan, hash);
  const older = below === null ? -1 : stepOf(plan, below);
  if (from < 0 || older === from || older === from - 1 || (below !== null && older < 0)) return null;
  const steps = plan.steps.filter((_, i) => i !== from);
  steps.splice(older < from ? older + 1 : older, 0, plan.steps[from]);
  return { ...plan, steps };
}

const tidy = (message: string): string => message.replace(/\r\n?/g, '\n').trimEnd();

/** `original` is the message the commit has on the branch: written again, there is nothing left to change. */
export function reword(plan: Plan, hash: string, text: string, original: string): Plan | null {
  const next = tidy(text);
  if (!next.trim() || next === tidy(plan.messages[hash] ?? original)) return null;
  const { [hash]: _, ...messages } = plan.messages;
  return { ...plan, messages: next === tidy(original) ? messages : { ...messages, [hash]: next } };
}

/** The first paragraph on one line, as git shows a title. */
export function titleOf(message: string): string {
  const lines = message.split('\n').map((l) => l.trimEnd());
  const first = lines.findIndex((l) => l);
  const end = lines.indexOf('', Math.max(first, 0));
  return first < 0 ? '' : lines.slice(first, end < 0 ? undefined : end).join(' ');
}

/** The text and its last paragraph's `Name: value` lines, which git reads only at the very end. A body can be nothing else. */
function trailers(message: string, body = false): [string, string[]] {
  const text = tidy(message);
  const at = text.lastIndexOf('\n\n');
  const lines = at < 0 ? (body ? text.split('\n') : []) : text.slice(at + 2).split('\n');
  return lines.length && lines.every((l) => /^[A-Za-z0-9][A-Za-z0-9-]*: \S/.test(l)) ? [text.slice(0, Math.max(at, 0)).trimEnd(), lines] : [text, []];
}

/** Both messages, the older one's title first, with the trailers of both once at the end. `body`: the newer one has no title. */
export function joinMessages(older: string, newer: string, body = false): string {
  const [a, endA] = trailers(older);
  const [b, endB] = trailers(newer, body);
  return [a, b, [...new Set([...endA, ...endB])].join('\n')].filter(Boolean).join('\n\n');
}

export function drop(plan: Plan, hash: string): Plan | null {
  const at = stepOf(plan, hash);
  if (at < 0) return null;
  return { ...plan, steps: plan.steps.filter((_, i) => i !== at), dropped: [...plan.dropped, ...plan.steps[at]] };
}

/**
 * A dropped or folded commit as one of its own again: after the commit it was folded into, else after the
 * nearest one that came before it on the branch (`order`, oldest first), else first.
 */
export function putBack(plan: Plan, hash: string, order: readonly string[]): Plan | null {
  if (leads(plan, hash)) return null;
  const folded = stepOf(plan, hash);
  if (folded < 0 && !plan.dropped.includes(hash)) return null;
  const steps = without(plan.steps, hash);
  let after = folded;
  for (let i = order.indexOf(hash) - 1; after < 0 && i >= 0; i--) after = steps.findIndex((s) => s.includes(order[i]));
  steps.splice(after + 1, 0, [hash]);
  return { ...plan, steps, dropped: plan.dropped.filter((h) => h !== hash) };
}

export type Action = 'up' | 'down' | 'fold' | 'squash' | 'drop' | 'back';

/** What the commits are called in this plan. `message` is null from a host that does not send whole messages. */
export interface Texts { subject: (hash: string) => string; message: (hash: string) => string | null }

/** By character, not by UTF-16 unit: half an emoji is not text any more. */
export function short(subject: string): string {
  const letters = [...subject.replace(/\p{Cc}/gu, ' ')];
  return letters.length > 48 ? `${letters.slice(0, 47).join('')}…` : letters.join('');
}

/** What an action on this commit gives, or null when it cannot be done there. */
export function edit(action: Action, plan: Plan, hash: string, order: readonly string[], texts: Texts): Edit | null {
  const name = `“${short(texts.subject(hash))}”`;
  const made = (text: string, next: Plan | null): Edit | null => (next ? { name: text, plan: next } : null);
  if (action === 'back') return made(plan.dropped.includes(hash) ? `Put back ${name}` : `Took out ${name}`, putBack(plan, hash, order));
  // What is folded into another commit goes where that one goes.
  if (!leads(plan, hash)) return null;
  switch (action) {
    case 'up': return made(`Moved ${name} up`, move(plan, hash, 1));
    case 'down': return made(`Moved ${name} down`, move(plan, hash, -1));
    case 'fold': {
      const into = plan.steps[stepOf(plan, hash) - 1]?.[0];
      return into === undefined ? null : made(`Folded ${name} into “${short(texts.subject(into))}”`, foldDown(plan, hash));
    }
    case 'squash': {
      const into = plan.steps[stepOf(plan, hash) - 1]?.[0];
      const next = foldDown(plan, hash);
      if (into === undefined || !next) return null;
      const [older, newer] = [texts.message(into), texts.message(hash)];
      if (older === null || newer === null) return null;
      return made(`Joined ${name} with “${short(texts.subject(into))}”`,
        { ...next, messages: { ...next.messages, [into]: joinMessages(older, newer) } });
    }
    case 'drop': return made(`Dropped ${name}`, drop(plan, hash));
  }
}

const counted = (hashes: readonly string[], texts: Texts): string =>
  hashes.length === 1 ? `“${short(texts.subject(hashes[0]))}”` : `${hashes.length} commits`;

/**
 * One action on commits next to each other (`hashes`, oldest first), as one edit: all of them or none.
 * `textsFor` is asked for every plan on the way, as joining reads the message joined so far.
 */
export function editAll(
  action: Action, plan: Plan, hashes: readonly string[], order: readonly string[], textsFor: (plan: Plan) => Texts,
): Edit | null {
  if (hashes.length === 1) return edit(action, plan, hashes[0], order, textsFor(plan));
  if (!hashes.length || action === 'back') return null;
  let next = plan;
  for (const hash of action === 'up' ? [...hashes].reverse() : hashes) {
    const made = edit(action, next, hash, order, textsFor(next));
    if (!made) return null;
    next = made.plan;
  }
  const texts = textsFor(plan);
  const what = counted(hashes, texts);
  const below = plan.steps[stepOf(plan, hashes[0]) - 1]?.[0];
  const into = below === undefined ? '' : `“${short(texts.subject(below))}”`;
  const names = { up: `Moved ${what} up`, down: `Moved ${what} down`, fold: `Folded ${what} into ${into}`, squash: `Joined ${what} with ${into}`, drop: `Dropped ${what}` };
  return { name: names[action], plan: next };
}

/** All of `hashes` (oldest first) into one other commit, which is not among them. */
export function foldAllInto(plan: Plan, hashes: readonly string[], target: string, texts: Texts): Edit | null {
  let next: Plan | null = hashes.length ? plan : null;
  for (const hash of hashes) next = next && foldInto(next, hash, target);
  const into = plan.steps[stepOf(plan, target)]?.[0];
  return next && into !== undefined ? { name: `Folded ${counted(hashes, texts)} into “${short(texts.subject(into))}”`, plan: next } : null;
}

/** All of `hashes` (oldest first) right after the commit `below`, or first without one. */
export function moveAllAfter(plan: Plan, hashes: readonly string[], below: string | null, texts: Texts): Edit | null {
  let next = plan;
  let after = below;
  for (const hash of hashes) {
    next = moveAfter(next, hash, after) ?? next;
    after = hash;
  }
  return next === plan ? null : { name: `Moved ${counted(hashes, texts)}`, plan: next };
}

/** The changed file, or only its chosen changes, goes into this commit, or, without one, stays uncommitted. */
export function putIn(plan: Plan, path: string, into: string | null, texts: Texts, chosen: Chosen | null = null): Edit | null {
  const now = plan.uncommitted ?? [];
  const as = now.find((u) => u.path === path);
  const same = as?.diff === chosen?.diff && `${as?.parts}` === `${chosen?.parts}`;
  if (((as?.into ?? null) === into && same) || (into !== null && stepOf(plan, into) < 0)) return null;
  const file = short(path.slice(path.lastIndexOf('/') + 1));
  const rest = now.filter((u) => u.path !== path);
  return into === null
    ? { name: `Left ${file} uncommitted`, plan: { ...plan, uncommitted: rest } }
    : {
      name: `Put ${chosen ? `${chosen.parts.length} ${chosen.parts.length === 1 ? 'change' : 'changes'} of ` : ''}${file} into “${short(texts.subject(into))}”`,
      plan: { ...plan, uncommitted: [...rest, { path, into, ...chosen }] },
    };
}

/** The action a key means on a commit, by the key's place: Alt+J types another letter on a Mac. */
export function actionForKey(e: Pick<KeyboardEvent, 'code' | 'key' | 'altKey' | 'ctrlKey' | 'metaKey' | 'shiftKey'>): Action | null {
  if (e.ctrlKey || e.metaKey || e.shiftKey) return null;
  if (e.altKey) return e.code === 'KeyK' || e.key === 'ArrowUp' ? 'up' : e.code === 'KeyJ' || e.key === 'ArrowDown' ? 'down' : null;
  return e.key === 'f' ? 'fold' : e.key === 's' ? 'squash' : e.key === 'd' ? 'drop' : null;
}
