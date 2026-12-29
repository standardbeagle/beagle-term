<script lang="ts">
  /** Each computer's backlog in a line: how many agents run of how many, how many may, and the button that stops or lets go on. */
  import { hostLabelOf } from '$lib/utils/host-name';
  import { hostWords } from '$lib/utils/work-list';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import { workActs } from '$lib/stores/work-acts.svelte';

  /** What the daemon takes (BacklogSettings.MostRunning). */
  const MOST = 64;
  async function setLimit(hostKey: string, now: number, field: HTMLInputElement) {
    const most = field.valueAsNumber;
    if (Number.isInteger(most) && most >= 1 && most <= MOST && (most !== now || backlogStore.host(hostKey)?.limitOpen)) await workActs.limit(hostKey, most);
    // Refused, or not a limit: the field says again what counts.
    const h = backlogStore.host(hostKey);
    field.value = h?.limitOpen ? '' : String(h?.maxRunning ?? now);
  }
</script>

{#if backlogStore.hosts.length > 0}
  <ul aria-label="Agents on each computer" data-testid="work-hosts">
    {#each backlogStore.hosts as h (h.hostKey)}
      <li data-host={h.hostKey}>
        <span><b>{hostLabelOf(h.hostKey)}</b> {hostWords(h)}{#if h.settingsProblem}<em data-testid="work-settings-problem">{h.settingsProblem}</em>{/if}</span>
        {#if planAccess.mayManage}
          {#if h.maxRunning > 0}
            <label title={h.limitOpen ? `As many as the machine has room for and the AI accounts last, up to ${h.maxRunning}` : 'Agents already running carry on when you lower it'}>At most <input type="number" min="1" max={MOST} value={h.limitOpen ? '' : h.maxRunning} placeholder={h.limitOpen ? 'auto' : undefined} data-testid="work-limit-host" aria-label={`Most agents at once on ${hostLabelOf(h.hostKey)}`} onchange={(e) => void setLimit(h.hostKey, h.maxRunning, e.currentTarget)} /></label>
          {/if}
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
  em { display: block; color: var(--text-primary); font-style: normal; }
  label { white-space: nowrap; }
  input { width: 4.5em; min-height: 28px; padding: 2px 6px; border: 1px solid var(--border-strong); border-radius: 6px; background: var(--surface-base); color: inherit; font: inherit; }
  :global([data-input-mode='touch']) input { min-height: 44px; }
  b { color: var(--text-primary); font-weight: 650; }
  @container plan-page (max-width: 53em) { li { flex: 1 1 100%; justify-content: space-between; } }
</style>
