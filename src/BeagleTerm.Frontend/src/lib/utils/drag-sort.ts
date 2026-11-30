/**
 * The arithmetic of a vertical drag-to-sort list, kept apart from the DOM so it can be tested.
 * A list being dragged asks two questions on each pointer move: where among the OTHER rows does the
 * pointer sit, and what order does putting the dragged row there give.
 */

/** How many of the other rows' vertical midpoints lie above `y`: the dragged row's new index. */
export function dropIndex(otherMidpoints: readonly number[], y: number): number {
  let n = 0;
  for (const m of otherMidpoints) if (m < y) n++;
  return n;
}

/** `ids` with `id` moved to `index` (counted among the others). Unknown id: `ids` unchanged. */
export function moveTo(ids: readonly string[], id: string, index: number): string[] {
  if (!ids.includes(id)) return ids.slice();
  const rest = ids.filter((x) => x !== id);
  const at = Math.max(0, Math.min(index, rest.length));
  return [...rest.slice(0, at), id, ...rest.slice(at)];
}

/** `ids` with `id` moved `delta` places (keyboard reordering), clamped to the ends. */
export function moveBy(ids: readonly string[], id: string, delta: number): string[] {
  const i = ids.indexOf(id);
  if (i < 0) return ids.slice();
  return moveTo(ids, id, i + delta);
}
