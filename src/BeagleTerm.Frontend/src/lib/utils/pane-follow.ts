/**
 * When a pane goes back to its end because a command was run in it (Terminal.svelte).
 *
 * A block is known by its start time: its id changes when a queued command starts, and the list's
 * length says nothing once the history is at its cap (a new block evicts the oldest).
 */
type Block = { readonly startTime: Date };

export function startTimes(list: readonly Block[]): ReadonlySet<number> {
  return new Set(list.map((b) => b.startTime.getTime()));
}

/**
 * Whether `list` ends with a block that was not in it before. Removing the last block (a dismiss,
 * a move to another desktop) uncovers an older one, which is not new.
 */
export function endsWithNewBlock(before: ReadonlySet<number> | undefined, list: readonly Block[]): boolean {
  const last = list[list.length - 1];
  return !!last && !before?.has(last.startTime.getTime());
}
