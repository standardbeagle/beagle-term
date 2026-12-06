<script lang="ts">
  // host-display: names its own machines (a registry's machine names, not connection addresses).
  /**
   * Agents, their subagents under them, and what each has booked. The activity ring is the shared
   * vocabulary (StateRing): the daemon reports it, nothing here works it out. Pressing an agent's
   * name brings its terminal forward through the window's own focus path; one this window does not
   * show (another window's, or a host not attached here) says so instead.
   */
  import StateRing from '../StateRing.svelte';
  import { ACTIVITY_STATE_LABEL } from '$lib/utils/activity-state';
  import { allocationTitle, coresText, memText, type AgentNode } from '$lib/utils/fleet-view';
  import type { FleetAgent } from '$lib/types/fleet';

  interface Props {
    roots: AgentNode[];
    /** Brings the agent's terminal forward; false when this window does not show it. */
    onFocus?: (agent: FleetAgent) => boolean;
  }

  let { roots, onFocus }: Props = $props();

  let notShown = $state<string | null>(null);

  function focus(a: FleetAgent) {
    notShown = onFocus?.(a) ? null : a.id;
  }
</script>

{#snippet branch(nodes: AgentNode[], depth: number)}
  <ul class="level" class:nested={depth > 0}>
    {#each nodes as node (node.agent.id)}
      {@const a = node.agent}
      <li data-testid="fleet-agent" data-agent-id={a.id}>
        <div class="agent-line">
          {#if a.activity}
            <span class="ring-dot" aria-hidden="true"><StateRing state={a.activity} announce={false} /></span>
          {:else}
            <span class="ring-dot none" aria-hidden="true"></span>
          {/if}
          <button type="button" class="agent-name" onclick={() => focus(a)} disabled={!a.processId || !onFocus}
            title={a.processId ? 'Show its terminal' : 'Not a terminal this window can show'}>
            {a.name}
          </button>
          {#if a.tool}<span class="tool">{a.tool}</span>{/if}
          <span class="where">{a.host}</span>
          {#if a.activity}<span class="activity activity-{a.activity}">{ACTIVITY_STATE_LABEL[a.activity]}</span>{/if}
        </div>
        {#if notShown === a.id}
          <p class="not-shown" role="status">Not shown in this window.</p>
        {/if}
        {#if node.allocations.length > 0}
          <ul class="runs" aria-label="Bookings of {a.name}">
            {#each node.allocations as r (r.id)}
              <li class="run" data-testid="fleet-agent-allocation">
                <span class="run-title">{allocationTitle(r)}</span>
                <span class="run-meta">{r.machine} · {r.state}{r.cores !== undefined ? ` · ${coresText(r.cores)}c` : ''}{r.memMb !== undefined ? ` · ${memText(r.memMb)}` : ''}{r.slots !== undefined ? ` · ${r.slots} slot${r.slots === 1 ? '' : 's'}` : ''}</span>
              </li>
            {/each}
          </ul>
        {/if}
        {#if node.children.length > 0}
          {@render branch(node.children, depth + 1)}
        {/if}
      </li>
    {/each}
  </ul>
{/snippet}

<div class="agents" data-testid="fleet-agents">
  {#if roots.length === 0}
    <p class="empty">No agents are running.</p>
  {:else}
    {@render branch(roots, 0)}
  {/if}
</div>

<style>
  .level {
    list-style: none;
    margin: 0;
    padding: 0;
  }

  .level.nested {
    margin-left: 7px;
    padding-left: 14px;
    border-left: 1px solid var(--border);
  }

  li {
    padding: 2px 0;
  }

  .agent-line {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 2px 6px;
    font-size: var(--fs-meta);
  }

  .ring-dot {
    position: relative;
    display: inline-block;
    width: 12px;
    height: 12px;
    border-radius: 50%;
    flex-shrink: 0;
  }

  .ring-dot.none {
    border: 1px dashed var(--border-strong);
  }

  .agent-name {
    background: none;
    border: none;
    padding: 0;
    color: var(--text-primary);
    font: inherit;
    font-size: var(--fs-title);
    font-weight: 600;
    cursor: pointer;
    text-align: left;
  }

  .agent-name:hover:not(:disabled) {
    text-decoration: underline;
  }

  .agent-name:disabled {
    cursor: default;
  }

  .agent-name:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  .tool,
  .where {
    color: var(--text-subtle);
  }

  .activity {
    font-weight: 600;
    color: var(--text-muted);
  }

  .activity-needs-input { color: var(--tx-needs); }
  .activity-stalled { color: var(--tx-warn); }
  .activity-disconnected { color: var(--tx-error); }

  .not-shown {
    margin: 0 0 0 18px;
    font-size: var(--fs-meta);
    color: var(--text-subtle);
  }

  .runs {
    list-style: none;
    margin: 0 0 0 18px;
    padding: 0;
  }

  .run {
    display: flex;
    flex-wrap: wrap;
    gap: 0 8px;
    font-size: var(--fs-meta);
  }

  .run-title {
    font-family: var(--font-mono);
    color: var(--text-primary);
  }

  .run-meta {
    color: var(--text-subtle);
  }

  .empty {
    margin: 0;
    font-size: var(--fs-meta);
    color: var(--text-subtle);
  }
</style>
