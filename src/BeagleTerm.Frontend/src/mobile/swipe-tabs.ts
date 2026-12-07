/** The tab whose panel fills most of a scroll-snap track at scroll offset `left` (SwipeTabs.svelte). */
export function tabAt(left: number, width: number, count: number): number {
  if (width <= 0 || count <= 0) return 0;
  return Math.min(count - 1, Math.max(0, Math.round(left / width)));
}
