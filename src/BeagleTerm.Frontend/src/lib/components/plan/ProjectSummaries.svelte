<script lang="ts">
  /** The internal reports that sum up a project's finished work over a time the user picks (docs/features/proof.md). */
  import './plan-parts.css';
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import { proofStore } from '$lib/stores/proof.svelte';
  import { day, fieldTime, wallClock } from '$lib/utils/formats.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import type { ProofDraft } from '$lib/types/proof';
  import DraftView from '../proof/DraftView.svelte';

  /** `project` is the window's key. */
  let { project, manyHosts }: { project: string; manyHosts: boolean } = $props();

  const DAY = 86_400_000;
  const hosts = $derived(proofStore.summariesOf(project));
  let from = $state(fieldTime(Date.now() - 6 * DAY).slice(0, 10));
  let to = $state(fieldTime(Date.now()).slice(0, 10));
  let busy = $state(false);
  let refused = $state<string | null>(null);
  const isTime = $derived(from !== '' && to !== '' && from <= to);
  /** The day after, by the calendar: a day is not always 24 hours. */
  const after = (date: string) => new Date(Date.parse(`${date}T00:00Z`) + DAY).toISOString().slice(0, 10);

  async function sumUp({ hostKey, project: itsKey }: (typeof hosts)[number]) {
    busy = true;
    refused = await proofStore.summarize(hostKey, itsKey, wallClock(`${from}T00:00`), wallClock(`${after(to)}T00:00`));
    busy = false;
  }
  const nameOf = (d: ProofDraft) => (d.from && d.to ? `${day(Date.parse(d.from))} to ${day(Date.parse(d.to) - 1)}` : 'Summary');
</script>

{#if hosts.length > 0 && (planAccess.mayManage || hosts.some((h) => h.drafts.length > 0))}
  <section tabindex="-1" aria-labelledby="project-summaries" data-testid="project-summaries" data-plan-section="project-summaries">
    <div class="sec"><h3 id="project-summaries">Executive summaries</h3><span>Of the finished work that brought its proof</span></div>
    {#if planAccess.mayManage}
      <div class="ask">
        <label>From <input type="date" bind:value={from} max={to} data-testid="summary-from" /></label>
        <label>to <input type="date" bind:value={to} min={from} data-testid="summary-to" /></label>
        {#each hosts as h (h.hostKey)}
          <button type="button" class="plan-btn" disabled={busy || !isTime} data-testid="summary-write" onclick={() => void sumUp(h)}>Sum up{manyHosts ? ` the work on ${hostLabelOf(h.hostKey)}` : ''}</button>
        {/each}
      </div>
    {/if}
    {#if refused}<p class="caution" role="alert">{refused}</p>{/if}
    {#each hosts as h (h.hostKey)}
      {#each h.drafts as d (d.id)}<DraftView draft={d} name={nameOf(d)} acts={proofStore.acts(h.hostKey, d.id)} mayWrite={planAccess.mayManage} />{/each}
    {/each}
  </section>
{/if}

<style>
  section { display: grid; gap: 10px; }
  h3 { margin: 0; font-size: 1em; font-weight: 650; }
  .sec { display: flex; flex-wrap: wrap; align-items: baseline; gap: 0 10px; }
  .sec span { font-size: 0.86em; color: var(--text-muted); }
  .ask { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
  input { padding: 4px 8px; border: 1px solid var(--border-strong); border-radius: 6px; background: var(--surface-base); color: inherit; font: inherit; }
</style>
