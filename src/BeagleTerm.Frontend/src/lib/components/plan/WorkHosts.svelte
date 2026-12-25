<script lang="ts">
  /** Each computer's backlog in a line: how many agents run of how many, and the one button that stops or lets go on. */
  import { hostLabelOf } from '$lib/utils/host-name';
  import { hostWords } from '$lib/utils/work-list';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import { workActs } from '$lib/stores/work-acts.svelte';
</script>

{#if backlogStore.hosts.length > 0}
  <ul aria-label="Agents on each computer" data-testid="work-hosts">
    {#each backlogStore.hosts as h (h.hostKey)}
      <li data-host={h.hostKey}>
        <span><b>{hostLabelOf(h.hostKey)}</b> {hostWords(h)}</span>
        {#if planAccess.mayManage}
          <button type="button" class="plan-btn" data-testid="work-pause-host" aria-label={`${h.paused.global ? 'Resume' : 'Pause'} ${hostLabelOf(h.hostKey)}`} onclick={() => void workActs.pause(h.hostKey, h.paused.global)}>{h.paused.global ? 'Resume' : 'Pause'}</button>
        {/if}
      </li>
    {/each}
  </ul>
{/if}

<style>
  ul { display: flex; flex-wrap: wrap; gap: 6px 28px; margin: 0 0 12px; padding: 0; list-style: none; font-size: 0.9em; color: var(--text-muted); }
  li { display: flex; align-items: center; gap: 10px; min-width: 0; }
  span { min-width: 0; overflow-wrap: anywhere; }
  b { color: var(--text-primary); font-weight: 650; }
  @container plan-page (max-width: 53em) { li { flex: 1 1 100%; justify-content: space-between; } }
</style>
