/**
 * The way from the window's one list of what waits for the user (`questions.svelte.ts`) to the planning pages. Apart from both:
 * the phone has the same pages and no such list, and the pages must not load the window's desktop to ask for it.
 */
import type { NeedsYouList } from '$lib/utils/needs-you-list';

interface Source {
  list: () => NeedsYouList;
  /** Asks the daemons again. */
  refresh: () => Promise<void>;
}
let source = $state.raw<Source | null>(null);

export const needsYou = {
  /** Null where nobody keeps one: the page goes by its own read. */
  get list(): NeedsYouList | null { return source?.list() ?? null; },
  async refresh(): Promise<void> { await source?.refresh(); },
  provide(from: Source | null): void { source = from; }
};
