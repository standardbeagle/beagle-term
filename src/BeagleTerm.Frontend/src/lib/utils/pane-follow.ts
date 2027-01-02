/**
 * When a pane goes back to its end because a command was run in it (terminal/follow-end.svelte.ts).
 *
 * A block is known by when it was SUBMITTED. Neither its id nor its start time will do: a queued
 * command that starts is renamed and its clock restarts, and the user may have scrolled up to read
 * meanwhile. The list's length says nothing once the history is at its cap (a new block evicts the
 * oldest).
 */
type Block = { readonly startTime: Date; readonly submittedAt?: Date };

const submitted = (b: Block): number => (b.submittedAt ?? b.startTime).getTime();

export function submitTimes(list: readonly Block[]): ReadonlySet<number> {
  return new Set(list.map(submitted));
}

/**
 * Whether `list` ends with a block that was not in it before. Removing the last block (a dismiss,
 * a move to another desktop) uncovers an older one, which is not new.
 */
export function endsWithNewBlock(before: ReadonlySet<number> | undefined, list: readonly Block[]): boolean {
  const last = list[list.length - 1];
  return !!last && !before?.has(submitted(last));
}
