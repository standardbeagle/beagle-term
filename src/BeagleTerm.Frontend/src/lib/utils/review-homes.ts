/**
 * Where a review opens when its owner is not a terminal: an owner id the daemon uses for questions no
 * terminal carries, mapped to how to show it (a panel). A component registers its own owner id when it
 * loads; the Inbox asks here and never names one (the in-process form of a plugin's own surface home,
 * docs/design/plugin-architecture.md §4.7).
 */
const homes = new Map<string, () => void>();

/** Registers `open` as the home of reviews owned by `ownerId`; the returned function unregisters it. */
export function registerReviewHome(ownerId: string, open: () => void): () => void {
  homes.set(ownerId, open);
  return () => {
    if (homes.get(ownerId) === open) homes.delete(ownerId);
  };
}

/** Opens the registered home of `ownerId`'s reviews; false when there is none. */
export function openReviewHome(ownerId: string): boolean {
  const open = homes.get(ownerId);
  if (!open) return false;
  open();
  return true;
}
