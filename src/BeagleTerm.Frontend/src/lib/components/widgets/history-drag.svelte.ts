import { onDestroy } from 'svelte';
import { dropIndex } from '$lib/utils/drag-sort';
import { startPointerDrag } from '$lib/utils/pointer-drag';
import { GAP, ROW } from './git-history';

/** Moving commits with the pointer, in the list on the right. */
export function createRowDrag(list: {
  /** The lines on the right, newest first. */
  readonly rows: readonly { hash: string }[];
  readonly allowed: boolean;
  /** What is dragged by the commit that was pressed: itself, or the whole selection it is part of. */
  targets: (hash: string) => string[];
  /** Dropped before the line `before` (null: at the end); `hash` is the commit that was pressed. */
  onDrop: (hashes: string[], before: string | null, hash: string) => void;
}) {
  /** The dragged commits, oldest first; `index` is where they would be among the other lines on the right. */
  let dragged = $state.raw<{ hashes: string[]; index: number } | null>(null);
  let endDrag: (() => void) | null = null;
  onDestroy(() => endDrag?.());

  const others = (hashes: string[]) => list.rows.filter((r) => !hashes.includes(r.hash));
  const topOf = (hashes: string[]): number => list.rows.findIndex((r) => hashes.includes(r.hash));
  /** In px from the top of the rows: the middle of the gap they would go in. */
  const dropLine = $derived.by(() => {
    if (!dragged) return null;
    const from = topOf(dragged.hashes);
    const lines = list.rows.length - others(dragged.hashes).length;
    return from < 0 || from === dragged.index ? null : (dragged.index + (dragged.index > from ? lines : 0)) * (ROW + GAP) - GAP / 2;
  });

  function press(event: PointerEvent, hash: string): void {
    if (!list.allowed) return;
    endDrag?.();
    const el = event.currentTarget as HTMLElement;
    // The list, not the row: a refresh can take the row away while it is dragged.
    const rowsEl = el.parentElement!;
    const hashes = list.targets(hash);
    endDrag = startPointerDrag(event, {
      el,
      // The row is a button itself, and has no control inside.
      ignore: '',
      onStart: () => { dragged = { hashes, index: topOf(hashes) }; },
      onMove: (e) => {
        const rows = [...rowsEl.querySelectorAll<HTMLElement>('[data-hash]')].filter((r) => !hashes.includes(r.dataset.hash!));
        const middles = rows.map((r) => {
          const box = r.getBoundingClientRect();
          return box.top + box.height / 2;
        });
        dragged = { hashes, index: dropIndex(middles, e.clientY) };
      },
      onEnd: (commit) => {
        const to = dragged?.index ?? -1;
        dragged = null;
        endDrag = null;
        if (commit && to >= 0 && to !== topOf(hashes)) list.onDrop(hashes, others(hashes)[to]?.hash ?? null, hash);
      },
    });
  }

  return {
    get hashes() { return dragged?.hashes ?? null; },
    get dropLine() { return dropLine; },
    press
  };
}
