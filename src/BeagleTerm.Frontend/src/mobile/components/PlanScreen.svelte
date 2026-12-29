<script lang="ts" module>
  /** The project last looked at, for "One project". */
  let lastProject: string | null = null;
</script>

<script lang="ts">
  /**
   * The planning pages over the phone's lists: the window's own pages (`lib/components/plan`), which lay themselves out by the
   * width they have, with the ways between them under the thumb. Mounted while `planView` has a page open.
   */
  import { onDestroy, untrack, type Snippet } from 'svelte';
  import { minuteClock } from '$lib/stores/activity-clock.svelte';
  import { addWork } from '$lib/stores/add-work.svelte';
  import { planView, type PlanPage } from '$lib/stores/plan-view.svelte';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import { workActs } from '$lib/stores/work-acts.svelte';
  import { projectSummaryStore } from '$lib/stores/project-summary.svelte';
  import { projectsKnown } from '$lib/utils/plan-overview';
  import AddWork from '$lib/components/plan/AddWork.svelte';
  import { PLAN_PAGES } from '$lib/components/plan/pages';
  import type { MobileTransport } from '../transport';
  import { followPhone, type PhonePlaces } from '../phone-plan.svelte';
  import type { ProjectAt } from '../terminals-model';
  import { holdUpdates } from '../update-holds';

  interface Props {
    places: PhonePlaces;
    transport: MobileTransport;
    /** The wire is down: what is shown is what was last read. */
    offline: boolean;
    showRow: (ref: string) => boolean;
    showMessages: (at: ProjectAt) => void;
    /** What stands above everything on the phone, this screen included. */
    above?: Snippet;
  }
  let { places, transport, offline, showRow, showMessages, above }: Props = $props();

  untrack(() => followPhone(places, transport, showRow, showMessages));
  $effect(() => followPhone(places, transport, showRow, showMessages));
  $effect(() => minuteClock.acquire());
  // What this device may do is asked again with every page: it can be changed at the computer meanwhile.
  $effect(() => {
    void planView.page;
    void transport.scopes().catch(() => {});
  });
  // The Add work form and the answers to a plan keep their text (and files) when they are closed, where the look at the page's fields does not see it.
  const typed = $derived(addWork.prompt.trim() !== '' || addWork.title.trim() !== '' || addWork.files.items.length > 0 || workActs.hasDrafts);
  $effect(() => (typed ? holdUpdates() : undefined));
  // A move that was only looked at is let go with the pages.
  onDestroy(() => projectPlanStore.cancelMove());

  const TABS: ReadonlyArray<{ page: PlanPage; name: string }> = [
    { page: 'overview', name: 'All projects' },
    { page: 'project', name: 'One project' },
    { page: 'days', name: 'Next days' }
  ];
  const Page = $derived(planView.page ? PLAN_PAGES[planView.page] : undefined);
  $effect(() => { if (planView.projectKey) lastProject = planView.projectKey; });

  const overview = $derived(projectPlanStore.overview?.projects ?? []);
  const projects = $derived(projectsKnown(overview, projectSummaryStore.projects));
  /** An older host, or one whose overview could not be read, still tells its projects in the summary. Not asked for otherwise. */
  const partial = $derived(projectPlanStore.error('overview') !== null
    || (projectPlanStore.loaded('overview') && (overview.length === 0 || projectPlanStore.silent('overview').length > 0)));
  $effect(() => (partial ? projectSummaryStore.start() : undefined));
  function go(page: PlanPage) {
    if (page !== 'project') return planView.open(page);
    const key = projects.some((p) => p.key === lastProject) ? lastProject : projects[0]?.key;
    if (key) planView.open('project', { projectKey: key });
  }
</script>

<div class="screen" data-testid="mobile-plan">
  {@render above?.()}
  {#if offline}<p class="offline" role="status">Your computer is not connected. This is what was last read.</p>{/if}
  <div class="pages">
    {#key `${planView.page} ${planView.projectKey}`}
      {#if Page}<Page now={minuteClock.now} />{/if}
    {/key}
    {#if addWork.isOpen}<div class="form"><AddWork /></div>{/if}
  </div>
  <nav aria-label="Projects" data-testid="mobile-plan-tabs">
    {#each TABS as t (t.page)}
      <button type="button" aria-current={planView.page === t.page ? 'page' : undefined} data-page={t.page}
        disabled={t.page === 'project' && planView.page !== 'project' && projects.length === 0} onclick={() => go(t.page)}>{t.name}</button>
    {/each}
  </nav>
</div>

<style>
  .screen {
    /* The pages measure with the window's text size; here it is the phone's. */
    --font-size: 16px;
    --px: calc(var(--font-size) / 14);
    --fs-title: calc(var(--font-size) * 0.95);
    --fs-meta: calc(var(--font-size) * 0.88);
    --fs-label: calc(var(--font-size) * 0.82);
    --font-ui: system-ui, -apple-system, 'Segoe UI', Roboto, sans-serif;
    position: fixed;
    inset: 0;
    /* Over the lists, under a terminal, a chat and the sheets. */
    z-index: 15;
    display: flex;
    flex-direction: column;
    padding: env(safe-area-inset-top) env(safe-area-inset-right) 0 env(safe-area-inset-left);
    background: var(--surface-base);
    font-family: var(--font-ui);
    font-size: var(--font-size);
  }
  .pages { position: relative; flex: 1; min-height: 0; }
  /* The form lies over the whole window; here that ends above the tabs. */
  .form { position: absolute; inset: 0; z-index: 60; contain: layout; }
  .offline { margin: 0; padding: 8px 12px; background: var(--surface-overlay); font-size: var(--fs-meta); }

  nav { display: flex; flex: none; padding-bottom: env(safe-area-inset-bottom); border-top: 1px solid var(--border); background: var(--surface-raised); }
  nav button {
    flex: 1; min-width: 0; min-height: 56px; padding: 0 4px; border: 0; border-top: 3px solid transparent; background: none; color: var(--text-muted);
    font: inherit; font-size: var(--fs-meta); -webkit-tap-highlight-color: transparent;
  }
  nav button[aria-current='page'] { border-top-color: var(--accent); color: var(--text-primary); font-weight: 650; }
  nav button:disabled { opacity: 0.5; }
  nav button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: -3px; }
</style>
