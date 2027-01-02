<script lang="ts">
  /** A project's part of the backlog, and the trackers it is imported from. */
  import { clock, count } from '$lib/utils/formats.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { allRows, countWords, type WorkParts } from '$lib/utils/work-list';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { MAY_NOT_WORK, planAccess } from '$lib/stores/plan-access.svelte';
  import { planView } from '$lib/stores/plan-view.svelte';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import type { WorkMove } from '$lib/stores/work-move.svelte';
  import WorkLists from '../WorkLists.svelte';
  import WorkSources from '../WorkSources.svelte';

  interface Props {
    /** This project as each host with a backlog keys it. */
    queues: Array<{ hostKey: string; project: string }>;
    name: string;
    parts: WorkParts;
    paused: boolean;
    move: WorkMove;
    now: number;
    manyHosts: boolean;
    onEdit: (id: string) => void;
  }
  let { queues, name, parts, paused, move, now, manyHosts, onEdit }: Props = $props();

  const unfetched = $derived(queues.flatMap((q) => (backlogStore.host(q.hostKey)?.fetchTroubles ?? []).filter((t) => t.project === q.project).map((t) => ({ ...t, hostKey: q.hostKey }))));
</script>

<section class="backlog" tabindex="-1" aria-labelledby="project-backlog" data-testid="project-backlog" data-plan-section="project-backlog">
  <div class="plan-sec"><h3 id="project-backlog">Backlog</h3><span>{countWords(parts) || 'Nothing waits or runs'}</span></div>
  {#if planAccess.isRefused}<p class="plan-caution" data-testid="work-may-not">{MAY_NOT_WORK}</p>{/if}
  {#if paused}<p class="plan-caution" data-testid="project-paused">This project is paused: nothing new starts in it.</p>{/if}
  {#each unfetched as t (`${t.hostKey} ${t.branch}`)}<p class="plan-caution" data-testid="project-unfetched">The branch {t.branch} could not be fetched from its remote since {clock(t.since, now)}{manyHosts ? ` (${hostLabelOf(t.hostKey)})` : ''}: {count(t.failures)} tries failed. {t.nextAt > now ? `The next one is at ${clock(t.nextAt, now)}, or at once when you start or plan an item` : 'It is tried again soon'}.</p>{/each}
  {#if projectPlanStore.error('backlog') && allRows(parts).length === 0}<p class="plan-caution">It could not be read: {projectPlanStore.error('backlog')}</p>{/if}
  <WorkLists {parts} {now} {move} {manyHosts} showProject={false} picked={planView.pieceId} onPick={(id) => planView.pick(id)} {onEdit} />
  <WorkSources {queues} {name} {now} />
</section>

<style>
  h3 { margin: 0; font-size: 1em; font-weight: 650; }
  .backlog { margin-top: 24px; }
</style>
