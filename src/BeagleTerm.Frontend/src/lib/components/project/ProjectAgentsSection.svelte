<script lang="ts">
  /**
   * A project's terminals, agents first: each with its ring (the shared vocabulary), its agent, branch and
   * host, how long it has been in its state, its time split, and a button that brings its terminal forward.
   * Counts by state head the list. One that waits on the user is in ProjectWaitingSection, not here. All of it is
   * the daemons'.
   */
  import When from '$lib/components/When.svelte';
  import type { ProjectView } from '$lib/types/project-summary';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { agoText, durationText, terminalActivityState } from '$lib/utils/project-summary';
  import { ACTIVITY_STATE_LABEL } from '$lib/utils/activity-state';
  import StateRing from '../StateRing.svelte';
  import ShowTerminalButton from './ShowTerminalButton.svelte';

  interface Props {
    project: Pick<ProjectView, 'terminals' | 'counts'>;
    now: number;
    /** Brings a terminal forward; false when this window does not show it. */
    onFocusTerminal?: (processId: string, hostKey: string) => boolean;
  }

  let { project, now, onFocusTerminal }: Props = $props();

  const c = $derived(project.counts);
  const others = $derived(project.terminals.filter((t) => t.state !== 'needs-input'));
</script>

<div data-testid="project-agents">
  {#if c.agents > 0}
    <p class="summary">
      {c.agentsWorking} working, {c.agentsIdle} idle{c.agentsUnknown > 0 ? `, ${c.agentsUnknown} unclassified` : ''} · {c.terminals} terminal{c.terminals === 1 ? '' : 's'} in all
    </p>
  {/if}
  {#if project.terminals.length === 0}
    <p class="empty">No terminal is open in this project.</p>
  {:else}
    <ul class="rows">
      {#each others as t (t.hostKey + '/' + t.processId)}
        {@const ring = terminalActivityState(t.state)}
        <li class="row" data-testid="project-terminal" data-process-id={t.processId} data-state={t.state}>
          <span class="ring-dot" aria-hidden="true"><StateRing state={ring} announce={false} /></span>
          <span class="who">
            <span class="name">{t.name}</span>
            {#if t.agent}<span class="agent">{t.agent}</span>{/if}
            {#if t.branch}<span class="muted mono">{t.branch}</span>{/if}
            {#if t.hostKey !== 'local'}<span class="muted">{hostLabelOf(t.hostKey, t.hostLabel)}</span>{/if}
          </span>
          <span class="state">
            {ACTIVITY_STATE_LABEL[ring]}{t.stateSinceMs !== null ? ` for ${durationText(now - t.stateSinceMs)}` : ''}
          </span>
          {#if t.agent}
            <span class="muted times">
              working {durationText(t.workingMs)} · waiting {durationText(t.needsInputMs)}
              {#if t.lastNeedsInputAtMs !== null} · last asked <When at={t.lastNeedsInputAtMs}>{agoText(t.lastNeedsInputAtMs, now)}</When>{/if}
            </span>
          {/if}
          {#if onFocusTerminal}
            <ShowTerminalButton processId={t.processId} label="Show" ariaLabel={`Show ${t.name}'s terminal`}
              onShow={() => onFocusTerminal(t.processId, t.hostKey)} />
          {/if}
        </li>
      {/each}
    </ul>
  {/if}
</div>

<style>
  .summary,
  .empty {
    margin: 0 0 4px;
    font-size: var(--fs-meta);
    color: var(--text-muted);
  }

  .rows {
    list-style: none;
    margin: 0;
    padding: 0;
  }

  .row {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 2px 8px;
    padding: 3px 0;
    border-bottom: 1px solid var(--border);
    font-size: var(--fs-meta);
  }

  .ring-dot {
    position: relative;
    display: inline-block;
    width: 9px;
    height: 9px;
    border-radius: 50%;
    flex: none;
  }

  .who {
    display: flex;
    gap: 6px;
    min-width: 0;
    flex: 1 1 12em;
  }

  .name {
    font-weight: 600;
  }

  .agent {
    color: var(--accent-blue);
  }

  .muted {
    color: var(--text-subtle);
  }

  .mono {
    font-family: var(--font-mono);
  }

  .times {
    flex-basis: 100%;
    padding-left: 17px;
  }
</style>
