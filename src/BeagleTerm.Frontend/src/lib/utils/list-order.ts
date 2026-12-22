/**
 * The order a list of running programs is drawn in. What needs the user comes first; everything else keeps its place, so
 * a state changing moves that one item and nothing beside it. Drawn only: the stored order is the user's, and a drag
 * writes back that order, not the one drawn.
 */

/** `items` with those that need the user first, each part in its own order. */
export function needsFirst<T>(items: readonly T[], needs: (item: T) => boolean): T[] {
  return [...items.filter(needs), ...items.filter((i) => !needs(i))];
}

/** `items` with those of one group together, at the first one's place; groups and items keep their order otherwise. */
export function together<T>(items: readonly T[], groupOf: (item: T) => string | null): T[] {
  const groups = new Map<string, T[]>();
  const slots: T[][] = [];
  for (const item of items) {
    const g = groupOf(item);
    const held = g === null ? undefined : groups.get(g);
    if (held) { held.push(item); continue; }
    const slot = [item];
    slots.push(slot);
    if (g !== null) groups.set(g, slot);
  }
  return slots.flat();
}

/**
 * The stored order after a drag of a drawn list: `drawn` is what the list held before it, `moved` after. Only what the
 * user moved changes place; an item that is drawn first because it needs them goes back to where it was.
 */
export function storedOrder(stored: readonly string[], drawn: readonly string[], moved: readonly string[]): string[] {
  // The dragged one: without it, both orders are the same.
  const dragged = drawn.find((id) => {
    const a = drawn.filter((x) => x !== id);
    const b = moved.filter((x) => x !== id);
    return a.every((x, i) => x === b[i]);
  });
  if (dragged === undefined || drawn.every((x, i) => x === moved[i])) return [...stored];
  // Beside the neighbour it was dropped after, else ahead of the one it was dropped before.
  const rest = stored.filter((x) => x !== dragged);
  const at = moved.indexOf(dragged);
  const after = at > 0 ? rest.indexOf(moved[at - 1]) : -1;
  const before = at + 1 < moved.length ? rest.indexOf(moved[at + 1]) : -1;
  const place = after >= 0 ? after + 1 : before >= 0 ? before : rest.length;
  return [...rest.slice(0, place), dragged, ...rest.slice(place)];
}
