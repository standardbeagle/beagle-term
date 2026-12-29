/**
 * The order a list of running programs is drawn in: the user's stored order. A state change or a click moves nothing;
 * what needs the user is marked where it stands. Only a drag or the user's own move command changes the order.
 */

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
