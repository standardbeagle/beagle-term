/**
 * What was uploaded from a listing, as rows of it. A listing is the output of a command that has ended (`ls *.txt`), so it is not
 * run again: only the files the user sent join it, or take the place of the row they replaced.
 *
 * Module state, because a desktop switch destroys and rebuilds every listing on it. Bounded: the oldest listings go first.
 */
import { SvelteMap } from 'svelte/reactivity';
import type { ObjectData } from '$lib/types';
import { rowPath } from './file-entry';

const MAX_REMEMBERED_LISTINGS = 200;
/** By the listing's view key, or its own symbol when it has none. */
const uploaded = new SvelteMap<string | symbol, readonly ObjectData[]>();

/** Which ask of the host a row came from. */
const askOf = new WeakMap<ObjectData, number>();

/** `ask` counts up: rows from an earlier one do not replace those of a later one. */
export function rememberUploaded(key: string | symbol, rows: readonly ObjectData[], ask: number): void {
  if (!rows.length) return;
  const byPath = new Map((uploaded.get(key) ?? []).map((r) => [rowPath(r), r]));
  for (const row of rows) {
    const before = byPath.get(rowPath(row));
    if (before && askOf.get(before)! > ask) continue;
    // What is selected, open or expanded goes by the id.
    const now = before ? { ...row, id: before.id } : row;
    askOf.set(now, ask);
    byPath.set(rowPath(row), now);
  }
  const next = [...byPath.values()];
  uploaded.delete(key);
  uploaded.set(key, next);
  while (uploaded.size > MAX_REMEMBERED_LISTINGS) uploaded.delete(uploaded.keys().next().value!);
}

export function forgetUploaded(key: string | symbol): void {
  uploaded.delete(key);
}

/** `objects` with what was uploaded: in the place of a row with the same path, else at the end. */
export function withUploaded(objects: ObjectData[], key: string | symbol): ObjectData[] {
  const rows = uploaded.get(key);
  if (!rows?.length) return objects;
  const byPath = new Map(rows.map((r) => [rowPath(r), r]));
  const out = objects.map((o) => {
    const path = rowPath(o);
    const now = byPath.get(path);
    if (!now) return o;
    byPath.delete(path);
    // The row's own id: what is selected, open or expanded goes by it.
    return { ...now, id: o.id };
  });
  return [...out, ...byPath.values()];
}

/** The rows of `children` that have one of `names`; in another case only when the host has no exact one (Windows keeps the old case). */
export function rowsNamed(children: readonly ObjectData[], names: readonly string[]): ObjectData[] {
  const nameOf = (o: ObjectData) => rowPath(o).split(/[\\/]/).pop() ?? '';
  const found = names.map((name) => children.find((c) => nameOf(c) === name)
    ?? children.find((c) => nameOf(c).toLowerCase() === name.toLowerCase()));
  return [...new Set(found.filter((o) => o !== undefined))];
}
