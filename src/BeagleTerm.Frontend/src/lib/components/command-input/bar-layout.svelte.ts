/** What is measured of the bar: which way the list opens, and how many characters fit in a line. */
import { settingsStore } from '$lib/stores/settings.svelte';
import { resolveDropdownPlacement, DEFAULT_PLACEMENT_LIMITS } from '$lib/utils/dropdown-placement';
import type { Entry } from './entry.svelte';
import type { Completions } from './completions.svelte';

/**
 * The row's edges within the box that clips what hangs off it. The terminal hides its
 * overflow, so room the window has but the terminal does not would be cut off; the window
 * is the fallback when the bar is mounted outside one.
 */
export function placementBounds(row: HTMLElement) {
  const rect = row.getBoundingClientRect();
  const clip = row.closest('.terminal')?.getBoundingClientRect();
  const top = Math.max(0, clip?.top ?? 0);
  const bottom = Math.min(window.innerHeight, clip?.bottom ?? window.innerHeight);
  return { top: rect.top - top, bottom: rect.bottom - top, viewportHeight: bottom - top };
}

/** Measures now and again whenever the row could have moved; returns the teardown. */
export function trackPlacement(entry: Entry, measure: () => void): () => void {
  measure();
  if (!entry.rootElement) return () => {};
  window.addEventListener('resize', measure);
  // Capture phase: the row can be moved by any scrolling ancestor, not just the window.
  window.addEventListener('scroll', measure, true);
  // The input itself grows with wrapped lines, and panes resize without a window resize.
  const observer = new ResizeObserver(() => measure());
  observer.observe(entry.rootElement);
  observer.observe(document.documentElement);
  return () => {
    window.removeEventListener('resize', measure);
    window.removeEventListener('scroll', measure, true);
    observer.disconnect();
  };
}

export function createBarLayout(entry: Entry, list: Completions) {
  // Dropdown placement. Placement is a measurement, not a constant: it is taken when the
  // list opens and re-taken whenever the row could have moved. The arithmetic lives in
  // `resolveDropdownPlacement` so it can be tested without a layout.
  let dropdownPlacement = $state<'above' | 'below'>('above');
  let dropdownMaxHeight = $state(DEFAULT_PLACEMENT_LIMITS.maxHeight);

  function updateDropdownPlacement() {
    if (!entry.rootElement) return;
    const resolved = resolveDropdownPlacement(placementBounds(entry.rootElement));
    dropdownPlacement = resolved.placement;
    dropdownMaxHeight = resolved.maxHeight;
  }

  $effect(() => {
    // Re-measure while the list is open. Reading these here is what subscribes the effect;
    // the bar's position too, since moving it top/bottom resizes nothing.
    void settingsStore.inputPosition;
    if (!(list.showDropdown && list.completions.length > 1) && list.ghostCompletions.length <= 1) return;
    if (!entry.rootElement) return;
    return trackPlacement(entry, updateDropdownPlacement);
  });

  /**
   * How many characters fit in the bar. Which parts get a line of their own is decided by this alone, never by what they
   * hold: a line typed as `@machine …` changes the button's and the folder's text, and the bar may not change its height
   * under the typing. 0 until measured, and in a hidden desktop.
   */
  let barChars = $state(0);
  $effect(() => {
    const bar = entry.rootElement;
    if (!bar) return;
    const observer = new ResizeObserver(() => {
      if (bar.clientWidth > 0) barChars = Math.floor(bar.clientWidth / (parseFloat(getComputedStyle(bar).fontSize) * 0.6));
    });
    observer.observe(bar);
    return () => observer.disconnect();
  });
  /** The machine and the folder on a line above the entry. */
  const stacked = $derived(barChars > 0 && barChars < 72);
  /** The machine and the folder each on a line of their own. */
  const stackedTwice = $derived(barChars > 0 && barChars < 40);
  /** What the machine button leaves out, so that the machine's name is whole: `once` first, then the shell. */
  const buttonLeavesOut = $derived(barChars === 0 || barChars >= 32 ? 'nothing' : barChars >= 27 ? 'once' : 'shell');

  return {
    get dropdownPlacement() { return dropdownPlacement; },
    get dropdownMaxHeight() { return dropdownMaxHeight; },
    get barChars() { return barChars; },
    get stacked() { return stacked; },
    get stackedTwice() { return stackedTwice; },
    get buttonLeavesOut() { return buttonLeavesOut; },
  };
}

export type BarLayout = ReturnType<typeof createBarLayout>;
