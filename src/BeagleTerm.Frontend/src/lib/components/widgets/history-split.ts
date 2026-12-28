/**
 * A commit in pieces, as the host's plan has it (HistorySplit): `<hash>/1` … `<hash>/n` are used wherever a
 * commit is. What goes into each piece is written down for all but the last, which has the rest.
 */
import { foldInto, stepOf, type Plan } from './history-edit';

/** Changes of one file by their place in the commit's own diff; without `parts` the whole file. */
export interface Choice { path: string; parts?: number[] }
export interface Split { hash: string; pieces: Choice[][] }

export interface ChangedPart { line: number; removed: number; added: number; text: string | null }
/** Without parts it only goes whole. */
export interface ChangedFile { path: string; status: string; binary: boolean; parts: ChangedPart[] }

export const commitOf = (name: string): string => name.split('/', 1)[0];
/** From 1; 0 for a whole commit. */
export const pieceOf = (name: string): number => Number(name.split('/')[1] ?? 0);

const splitOf = (plan: Plan, name: string): Split | undefined => plan.splits?.find((s) => s.hash === commitOf(name));

export function partText(plan: Plan, name: string): string | null {
  const split = pieceOf(name) ? splitOf(plan, name) : undefined;
  return split ? `part ${pieceOf(name)} of ${split.pieces.length + 1}` : null;
}

/** Changes when the commit is split in another way: the same name then stands for something else. */
export const pieceKey = (plan: Plan, name: string): string => `${name} ${JSON.stringify(splitOf(plan, name)?.pieces ?? [])}`;

/** One change that can be chosen: the file's place, and the change's, or none for a file that only goes whole. */
export const idOf = (file: number, part?: number): string => (part === undefined ? `${file}` : `${file}:${part}`);
export const idsOf = (files: readonly ChangedFile[], file: number): string[] =>
  (files[file].parts.length ? files[file].parts.map((_, i) => idOf(file, i)) : [idOf(file)]);

function idsIn(piece: readonly Choice[], files: readonly ChangedFile[]): string[] {
  return piece.flatMap((c) => {
    const file = files.findIndex((f) => f.path === c.path);
    return file < 0 ? [] : c.parts ? c.parts.map((i) => idOf(file, i)) : idsOf(files, file);
  });
}

/** What the commit or piece `name` has, in the order of the files. */
export function changesIn(plan: Plan, name: string, files: readonly ChangedFile[]): string[] {
  const all = files.flatMap((_, i) => idsOf(files, i));
  const pieces = splitOf(plan, name)?.pieces ?? [];
  const at = pieceOf(name) || 1;
  const mine = new Set(idsIn(at <= pieces.length ? pieces[at - 1] : pieces.flat(), files));
  return all.filter((id) => mine.has(id) === at <= pieces.length);
}

function choicesOf(ids: ReadonlySet<string>, files: readonly ChangedFile[]): Choice[] {
  return files.flatMap(({ path }, file) => {
    const all = idsOf(files, file);
    const chosen = all.flatMap((id, i) => (ids.has(id) ? [i] : []));
    return !chosen.length ? [] : chosen.length === all.length ? [{ path }] : [{ path, parts: chosen }];
  });
}

/** The commit as it is called after `name` was split in two: the names behind it move on by one. */
function renamed(name: string, split: string): string {
  if (commitOf(name) !== commitOf(split)) return name;
  const [at, was] = [pieceOf(split) || 1, pieceOf(name) || 1];
  return `${commitOf(name)}/${was >= at ? was + 1 : was}`;
}

/**
 * `chosen` out of `name` as a commit of its own, right before what it was in; the rest keeps its place, its message and the
 * changed files that go into it. `message` is the new commit's, else it has the same one. Null unless that leaves something in both.
 */
export function splitOff(plan: Plan, name: string, files: readonly ChangedFile[], chosen: ReadonlySet<string>, message = ''): { plan: Plan; made: string } | null {
  const at = stepOf(plan, name);
  const mine = changesIn(plan, name, files);
  const taken = new Set(mine.filter((id) => chosen.has(id)));
  if (at < 0 || !taken.size || taken.size === mine.length) return null;
  const hash = commitOf(name);
  const piece = pieceOf(name) || 1;
  const pieces = [...(splitOf(plan, name)?.pieces ?? [])];
  const first = choicesOf(taken, files);
  if (piece > pieces.length) pieces.push(first);
  else pieces.splice(piece - 1, 1, first, choicesOf(new Set(mine.filter((id) => !taken.has(id))), files));

  const made = `${hash}/${piece}`;
  const now = (n: string) => renamed(n, name);
  const steps = plan.steps.map((s) => s.map(now));
  steps.splice(at, 0, [made]);
  const text = message.replace(/\r\n?/g, '\n').trim() || plan.messages[name];
  return {
    made,
    plan: {
      ...plan, steps, dropped: plan.dropped.map(now),
      messages: { ...Object.fromEntries(Object.entries(plan.messages).map(([n, t]) => [now(n), t])), ...(text ? { [made]: text } : {}) },
      ...(plan.uncommitted ? { uncommitted: plan.uncommitted.map((u) => ({ ...u, into: now(u.into) })) } : {}),
      splits: [...(plan.splits ?? []).filter((s) => s.hash !== hash), { hash, pieces }],
    },
  };
}

/** `chosen` out of `name` and into the commit `target`; `into` is what that is called now. Null as for a split, or when both are one commit. */
export function moveInto(plan: Plan, name: string, files: readonly ChangedFile[], chosen: ReadonlySet<string>, target: string): { plan: Plan; into: string } | null {
  if (stepOf(plan, name) === stepOf(plan, target)) return null;
  const off = splitOff(plan, name, files, chosen);
  const into = renamed(target, name);
  const next = off && foldInto(off.plan, off.made, into);
  return next && { plan: next, into };
}

/** The rows as `splits` has them, for the time until the host has worked out an edit: a piece looks like its commit. */
export function rowsInPieces<T extends { hash: string }>(rows: readonly T[], splits: readonly Split[] = []): T[] {
  const byName = new Map(rows.map((r) => [r.hash, r]));
  return wholeRows(rows).flatMap((row) => {
    const split = splits.find((s) => s.hash === row.hash);
    if (!split) return [row];
    return Array.from({ length: split.pieces.length + 1 }, (_, i) => {
      const name = `${row.hash}/${i + 1}`;
      return byName.get(name) ?? { ...row, hash: name };
    });
  });
}

/** One row for each commit of the branch, also for one that is split. */
export function wholeRows<T extends { hash: string }>(rows: readonly T[]): T[] {
  // The last piece has what belongs to the whole commit, such as its branches.
  const last = new Map(rows.map((r) => [commitOf(r.hash), r]));
  return [...last].map(([hash, row]) => (row.hash === hash ? row : { ...row, hash }));
}
