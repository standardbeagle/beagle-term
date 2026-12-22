<script lang="ts">
  /**
   * The sidebar's mini project view: one compact line per active project — its ring in the shared activity
   * vocabulary, its name (and host, when it is not this computer), count badges (waiting on you, unread
   * notices, agents working, runs in flight, failed operations, terminals) and a sparkline of its last
   * builds and tests. A line opens the project's detail panel, as a fleet line opens the Fleet panel.
   *
   * Everything shown is the daemons' (project.summary, merged by host in the store); this only draws it. The unread
   * notices badge reads the daemons' post record as this window follows it (`countsWithSharedRead`), so reading a
   * notice anywhere drops it at once rather than at the next poll.
   */
  import type { ProjectView } from '$lib/types/project-summary';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { countBadges, countsWithSharedRead, projectActivityState, waitingReason } from '$lib/utils/project-summary';
  import { notices } from '$lib/stores/posts.svelte';
  import { ACTIVITY_STATE_LABEL } from '$lib/utils/activity-state';
  import StateRing from '../StateRing.svelte';
  import ProjectRunSparkline from './ProjectRunSparkline.svelte';

  interface Props {
    projects: ProjectView[];
    /** Opens the detail panel on a project (the window's key). */
    onOpen: (key: string) => void;
    /** Lines shown before "N more". */
    limit?: number;
  }

  let { projects, onOpen, limit = 6 }: Props = $props();

  let showAll = $state(false);
  const shown = $derived(showAll ? projects : projects.slice(0, limit));
  const hidden = $derived(projects.length - shown.length);

  function hostsOf(p: ProjectView): string {
    return p.parts.filter((x) => x.hostKey !== 'local').map((x) => hostLabelOf(x.hostKey, x.hostLabel)).join(', ');
  }

  /** Its badges; the unread count is the shared post record's, as the rail's and the queue's are. */
  function badgesOf(p: ProjectView) {
    return countBadges(countsWithSharedRead(p, notices));
  }

  function lineLabel(p: ProjectView): string {
    const ring = ACTIVITY_STATE_LABEL[projectActivityState(p)];
    const where = hostsOf(p);
    const badges = badgesOf(p).map((b) => b.label).join(', ');
    const asked = waitingReason(p);
    return `${p.name}${where ? ` on ${where}` : ''}: ${ring}${asked ? `, ${asked}` : ''}; ${badges}. Open the project's details`;
  }
</script>

<div class="project-lines" data-testid="dock-projects">
  <div class="head">
    <span class="title">Projects</span>
  </div>
  {#if projects.length === 0}
    <p class="empty">No project has anything running.</p>
  {:else}
    <ul class="lines" aria-label="Projects">
      {#each shown as p (p.key)}
        {@const ring = projectActivityState(p)}
        {@const where = hostsOf(p)}
        <li>
          <button type="button" class="line" data-testid="dock-project-line" data-key={p.key} data-state={ring}
            aria-label={lineLabel(p)} title={lineLabel(p)} onclick={() => onOpen(p.key)}>
            <span class="ring-dot" aria-hidden="true"><StateRing state={ring} announce={false} /></span>
            <span class="id">
              <span class="name">{p.name}</span>
              {#if where}<span class="host">{where}</span>{/if}
            </span>
            <span class="badges" aria-hidden="true">
              {#each badgesOf(p) as b (b.id)}
                <span class="badge tone-{b.tone}" data-badge={b.id}>{b.text}</span>
              {/each}
            </span>
            <span class="spark" aria-hidden="true"><ProjectRunSparkline runs={p.checks.recent} /></span>
          </button>
        </li>
      {/each}
    </ul>
    {#if hidden > 0 || showAll}
      <button type="button" class="more" onclick={() => (showAll = !showAll)} data-testid="dock-projects-more">
        {showAll ? 'Show fewer' : `${hidden} more`}
      </button>
    {/if}
  {/if}
</div>

<style>
  .project-lines {
    container-type: inline-size;
    font-size: 11px;
    padding: 2px 0 4px;
  }

  .head {
    display: flex;
    align-items: center;
    padding: 2px 4px;
  }

  .title {
    font-size: var(--fs-label, 10px);
    font-weight: 600;
    text-transform: uppercase;
    letter-spacing: 0.05em;
    color: var(--text-muted);
  }

  .empty {
    margin: 0;
    padding: 2px 4px;
    color: var(--text-subtle);
  }

  .lines {
    list-style: none;
    margin: 0;
    padding: 0;
  }

  .line {
    display: grid;
    grid-template-columns: 9px minmax(3em, 1fr) auto 44px;
    align-items: center;
    gap: 6px;
    width: 100%;
    padding: 2px 4px;
    background: none;
    border: none;
    border-radius: 4px;
    color: var(--text-primary);
    font: inherit;
    text-align: left;
    cursor: pointer;
  }

  .line:hover {
    background: var(--surface-hover);
  }

  .line:focus-visible,
  .more:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  .ring-dot {
    position: relative;
    display: inline-block;
    width: 9px;
    height: 9px;
    border-radius: 50%;
  }

  .id {
    display: flex;
    gap: 4px;
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
  }

  .name {
    overflow: hidden;
    text-overflow: ellipsis;
    font-weight: 600;
  }

  .host {
    color: var(--text-subtle);
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .badges {
    display: flex;
    gap: 3px;
    font-variant-numeric: tabular-nums;
  }

  .badge {
    padding: 0 3px;
    border-radius: 3px;
    color: var(--text-muted);
    background: var(--surface-raised);
    line-height: 1.4;
  }

  .badge.tone-attention {
    color: var(--accent-orange);
    font-weight: 700;
  }

  .badge.tone-busy {
    color: var(--accent-blue);
  }

  .badge.tone-failed {
    color: var(--tx-error);
  }

  .more {
    margin: 2px 4px 0;
    padding: 0 4px;
    background: none;
    border: none;
    color: var(--text-muted);
    font: inherit;
    cursor: pointer;
  }

  /* A narrow dock keeps the ring, the name and the first badges; the sparkline and plain counts go first. */
  @container (max-width: 220px) {
    .line {
      grid-template-columns: 9px minmax(3em, 1fr) auto;
    }
    .spark,
    .badge.tone-plain {
      display: none;
    }
  }
</style>
