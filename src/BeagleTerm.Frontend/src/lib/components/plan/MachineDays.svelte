<script lang="ts">
  /** A machine in the next days: what it is, what runs, waits and is held there, and when it is away. */
  import { count } from '$lib/utils/formats.svelte';
  import { machineWords, runNote, runsInOrder, runWhen } from '$lib/utils/plan-days';
  import { shownOf } from '$lib/utils/plan-overview';
  import type { PlanMachine } from '$lib/utils/project-plan';
  import { maintenanceLane, runLane, type PlanAxis } from '$lib/utils/plan-time';
  import TimeLane from './TimeLane.svelte';
  import WhenDone from './WhenDone.svelte';

  interface Props { machine: PlanMachine; now: number; axis: PlanAxis }
  let { machine, now, axis }: Props = $props();

  let all = $state(false);
  const words = $derived(machineWords(machine, now));
  const runs = $derived(shownOf(runsInOrder(machine), all, 6));
  const unlisted = $derived(machine.runsTotal - machine.runs.length);
</script>

<section class="machine" aria-label={machine.name} data-testid="plan-machine" data-state={words.unread ? 'unread' : 'read'}>
  <div class="row head">
    <div class="what">
      <h4>{machine.name}</h4>
      <small>{words.text}</small>
      {#if words.unread}<small data-tone="trouble">{words.unread}</small>{/if}
      {#each words.notes as n (n)}<small>{n}</small>{/each}
    </div>
    {#if machine.maintenance.length > 0}<span class="lane"><TimeLane lane={maintenanceLane(machine, now)} {axis} /></span>{/if}
  </div>
  {#if machine.runs.length > 0}
    <ul>
      {#each runs.shown as r (r.id)}
        <li class="row" data-testid="plan-run">
          <span class="what"><span class="title">{r.label}</span><small>{runNote(r, now)}</small></span>
          <span class="lane"><TimeLane lane={runLane(r, axis)} {axis} /></span>
          <span class="when"><WhenDone words={runWhen(r, now)} keepBasis /></span>
        </li>
      {/each}
    </ul>
    {#if runs.hidden.length > 0}<button type="button" class="plan-link" onclick={() => { all = true; }}>Show {count(runs.hidden.length)} more on {machine.name}</button>{/if}
  {/if}
  {#if unlisted > 0 && runs.hidden.length === 0}<p>{count(unlisted)} more {unlisted === 1 ? 'is' : 'are'} not listed here.</p>{/if}
</section>

<style>
  .machine { padding: 7px 0; border-top: 1px solid var(--border); }
  h4 { margin: 0; font-size: 1em; font-weight: 650; overflow-wrap: anywhere; }
  ul { margin: 0; padding: 0; list-style: none; }
  .row { display: grid; grid-template-columns: var(--day-cols); grid-template-areas: 'what what what lane when'; gap: 0 var(--col-gap); align-items: center; padding: 3px 0; }
  .row > * { min-width: 0; }
  .what { grid-area: what; }
  li .what { padding-left: 14px; }
  .title { overflow-wrap: anywhere; line-height: 1.3; }
  small { display: block; font-size: 0.82em; color: var(--text-muted); overflow-wrap: anywhere; }
  small[data-tone='trouble'] { color: var(--tx-trouble); }
  .lane { grid-area: lane; }
  .when { grid-area: when; }
  p { margin: 4px 0; font-size: 0.86em; color: var(--text-muted); }
  button { font-size: 0.88em; }

  @container plan-page (max-width: 53em) {
    .row { grid-template-columns: minmax(0, 1fr); grid-template-areas: 'what' 'lane' 'when'; gap: 3px; padding: 6px 0; }
    .row > * { padding-left: 0; }
    li.row { padding-left: 12px; }
    li .what { padding-left: 0; }
  }
</style>
