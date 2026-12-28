<script lang="ts">
  /** Draws the planning page that is open over the desktop's area (App.svelte loads it with the first one). */
  import { onDestroy } from 'svelte';
  import '$lib/stores/plan-shell-window';
  import { minuteClock } from '$lib/stores/activity-clock.svelte';
  import { planView } from '$lib/stores/plan-view.svelte';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import PlanFrame from './PlanFrame.svelte';
  import { PLAN_PAGES } from './pages';

  const Page = $derived(planView.page ? PLAN_PAGES[planView.page] : undefined);
  $effect(() => minuteClock.acquire());
  // A move that was only looked at is let go with the page it was on.
  onDestroy(() => projectPlanStore.cancelMove());
</script>

{#if planView.isOpen}
  {#key `${planView.page} ${planView.projectKey}`}
    {#if Page}
      <Page now={minuteClock.now} />
    {:else}
      <PlanFrame title="Projects"><p>This version of BeagleTerm does not have this page.</p></PlanFrame>
    {/if}
  {/key}
{/if}
