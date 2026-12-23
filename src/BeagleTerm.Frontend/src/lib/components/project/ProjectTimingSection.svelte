<script lang="ts">
  /**
   * A project's time: how long it has had terminals, how its agents' observed time split between working,
   * waiting on the user and idle (a stacked bar, the share in words beside it), and when an agent last
   * waited on the user (while one waits, ProjectWaitingSection says so instead). The daemon measured it (its activity tick).
   */
  import When from '$lib/components/When.svelte';
  import type { ProjectView } from '$lib/types/project-summary';
  import { agoText, durationText, timeShares } from '$lib/utils/project-summary';

  interface Props {
    project: Pick<ProjectView, 'timing' | 'counts'>;
    now: number;
  }

  let { project, now }: Props = $props();

  const t = $derived(project.timing);
  const shares = $derived(timeShares(t));
  const observed = $derived(t.workingMs + t.needsInputMs + t.idleMs);
</script>

<dl class="timing" data-testid="project-timing">
  <div>
    <dt>Active</dt>
    <dd>{t.activeSinceMs !== null ? durationText(now - t.activeSinceMs) : 'nothing open'}</dd>
  </div>
  <!-- While one waits, the panel's first section says what for and how long: once is enough. -->
  {#if t.needsInputSinceMs === null}
  <div>
    <dt>Last waited on you</dt>
    <dd data-testid="project-needs-input">
      {#if t.lastNeedsInputAtMs !== null}
        <When at={t.lastNeedsInputAtMs}>{agoText(t.lastNeedsInputAtMs, now)}</When>
      {:else}
        not since this session server started
      {/if}
    </dd>
  </div>
  {/if}
  <div class="split">
    <dt>Agents' time</dt>
    <dd>
      {#if observed > 0}
        <span class="bar" role="img"
          aria-label="Working {shares.working}%, waiting on you {shares.needsInput}%, idle {shares.idle}%">
          <span class="seg working" style="flex-grow: {shares.working}"></span>
          <span class="seg needs-input" style="flex-grow: {shares.needsInput}"></span>
          <span class="seg idle" style="flex-grow: {shares.idle}"></span>
        </span>
        <span class="legend">
          working {durationText(t.workingMs)} · waiting {durationText(t.needsInputMs)} · idle {durationText(t.idleMs)}
        </span>
      {:else}
        <span class="muted">{project.counts.agents > 0 ? 'not observed yet' : 'no agents'}</span>
      {/if}
    </dd>
  </div>
</dl>

<style>
  .timing {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(min(200px, 100%), 1fr));
    gap: 6px 16px;
    margin: 0;
    font-size: var(--fs-meta);
  }

  .split {
    grid-column: 1 / -1;
  }

  dt {
    color: var(--text-muted);
    font-size: var(--fs-label);
  }

  dd {
    margin: 0;
    font-variant-numeric: tabular-nums;
  }

  .bar {
    display: flex;
    height: 6px;
    border-radius: 3px;
    overflow: hidden;
    background: var(--surface-raised);
    margin: 3px 0;
  }

  .seg.working {
    background: var(--accent-blue);
  }

  .seg.needs-input {
    background: var(--accent-orange);
  }

  .seg.idle {
    background: color-mix(in srgb, var(--accent-green) 45%, transparent);
  }

  .legend,
  .muted {
    color: var(--text-subtle);
  }
</style>
