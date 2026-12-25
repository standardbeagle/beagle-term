/**
 * The way from the window's one list of what waits for the user (`questions.svelte.ts`) to the planning pages. Apart from both:
 * the phone has the same pages and no such list, and the pages must not load the window's desktop to ask for it.
 */
import type { NeedsYouList } from '$lib/utils/needs-you-list';
import type { Attention, PlanHost } from '$lib/types/project-plan';

interface Source {
  list: () => NeedsYouList;
  /** Asks the daemons again. */
  refresh: () => Promise<void>;
}
let source = $state.raw<Source | null>(null);
let pages = $state.raw<(() => PlanHost<Attention>[]) | null>(null);

export const needsYou = {
  /** Null where nobody keeps one: the page goes by its own read. */
  get list(): NeedsYouList | null { return source?.list() ?? null; },
  async refresh(): Promise<void> { await source?.refresh(); },
  provide(from: Source | null): void { source = from; },
  /** What the hosts said in the pages' own read. The list goes by it until it has an answer of its own, so that nothing is left out. */
  get read(): PlanHost<Attention>[] { return pages?.() ?? []; },
  alsoRead(read: () => PlanHost<Attention>[]): void { pages = read; }
};
