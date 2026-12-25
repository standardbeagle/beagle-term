/**
 * Which planning page lies over the desktop, and what of it is picked. Apart from the pages' data (project-plan.svelte.ts), so
 * the sidebar and App.svelte can open one without loading them.
 */
export type PlanPage = 'overview' | 'project' | 'days';
/**
 * The pages this build has, so that nothing offers the way to one it has not. PLAN_PAGES (components/plan/pages.ts) holds the
 * pages themselves and is loaded only with the first one opened; a test keeps the two in step.
 */
export const PLAN_PAGES_HERE: readonly PlanPage[] = ['overview', 'project', 'days'];
export const hasPlanPage = (page: PlanPage): boolean => PLAN_PAGES_HERE.includes(page);
interface PlanPlace { page: PlanPage; projectKey: string | null; pieceId: string | null }
const MAX_BACK = 20;

let place = $state.raw<PlanPlace | null>(null);
let cameFrom: HTMLElement | null = null;
let earlier = $state.raw<PlanPlace[]>([]);
/** The desktop that was last in front. */
let desktopBefore: string | null = null;

/** The planning page over the desktop: which one, and what of it is picked. */
export const planView = {
  get isOpen(): boolean { return place !== null; },
  get page(): PlanPage | null { return place?.page ?? null; },
  /** The window's key of the project that is shown (`project`). */
  get projectKey(): string | null { return place?.projectKey ?? null; },
  /** The piece, or on `days` the backlog item, whose detail is open. */
  get pieceId(): string | null { return place?.pieceId ?? null; },
  get canGoBack(): boolean { return earlier.length > 0; },
  /** What had the keyboard when the first page was opened; it goes back there (PlanHost). */
  get cameFrom(): HTMLElement | null { return cameFrom; },
  open(page: PlanPage, at: { projectKey?: string | null; pieceId?: string | null } = {}) {
    const next: PlanPlace = { page, projectKey: at.projectKey ?? null, pieceId: at.pieceId ?? null };
    if (!place) cameFrom = typeof document === 'undefined' ? null : (document.activeElement as HTMLElement | null);
    if (place && (place.page !== next.page || place.projectKey !== next.projectKey)) earlier = [...earlier, place].slice(-MAX_BACK);
    place = next;
  },
  /** Opens or closes a detail on the page that is open. It is no step to go back over. */
  pick(pieceId: string | null) {
    if (place) place = { ...place, pieceId };
  },
  back() {
    const to = earlier[earlier.length - 1];
    if (!to) return;
    earlier = earlier.slice(0, -1);
    place = to;
  },
  /** One press, and nothing is asked. The keyboard goes where the caller puts it; a page's own way out is `leavePlan` (plan-leave.ts). */
  close() {
    place = null;
    earlier = [];
  },
  /**
   * The desktop in front. Another one than before takes the page away; the first to arrive does not, nor the same one again
   * after a time with none: a page opened while the desktops load stays open.
   */
  noteDesktop(id: string | null) {
    if (!id) return;
    if (desktopBefore !== null && desktopBefore !== id) this.close();
    desktopBefore = id;
  }
};
