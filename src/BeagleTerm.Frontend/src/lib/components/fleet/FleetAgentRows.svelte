<script lang="ts">
  /**
   * Every agent this window hears of, on every connected host, as one row each: project, host, state, the daemon's
   * answer to "is it stuck, and on what?" (ActivityWhy — never worked out here), how long it has been in that state,
   * when it last showed a sign of life, and the fleet runs it started (running or queued, with place in line and why).
   * Blocked and possibly stuck first, in the daemon's order (`why.rank`), the longest in that state first within it.
   * Pressing a row brings its terminal forward; one this window does not show says so instead.
   *
   * Cheap by construction: the activity is what the window already holds (pushed on change), the runs are the
   * allocation snapshot the Fleet panel subscribes to while it is open, and the ages move on the shared
   * human-scale tick.
   */
  import StateRing from '../StateRing.svelte';
  import ActivityAge from '../ActivityAge.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { humanClock } from '$lib/stores/human-clock.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { estimateText, formatAge, whyText, type ActivityWhy } from '$lib/utils/activity-why';
  import type { ActivityState } from '$lib/utils/activity-state';
  import type { FleetAgent, FleetAllocation, FleetSnapshot } from '$lib/types/fleet';
  import { runsByTerminal, runLabel, runEstimate } from './fleet-agent-waits';

  interface Props {
    snapshot: FleetSnapshot | null;
    /** Brings the agent's terminal forward (the panel's own focus path); false when this window does not show it. */
    onFocus?: (agent: FleetAgent) => boolean;
  }

  let { snapshot, onFocus }: Props = $props();

  /** An agent's runs drawn in its row; the rest are counted (the queue below lists them all). */
  const RUNS_SHOWN = 5;

  interface Row {
    id: string;
    agent: string;
    name: string;
    project: string | null;
    where: string;
    ring: ActivityState;
    why: ActivityWhy | undefined;
    since: number | undefined;
    runs: FleetAllocation[];
  }

  const RING: Record<string, ActivityState> = {
    'needs-you': 'needs-input', stuck: 'stalled', waiting: 'working', working: 'working', idle: 'ready', unknown: 'ready'
  };

  function ringOf(state: string, why: ActivityWhy | undefined): ActivityState {
    if (why) return RING[why.level] ?? 'ready';
    return state === 'needs-input' ? 'needs-input' : state === 'working' ? 'working' : 'ready';
  }

  const rows = $derived.by((): Row[] => {
    const runs = runsByTerminal(snapshot);
    const out: Row[] = [];
    for (const [id, a] of processActivity.all()) {
      if (!a.agent) continue;
      const sm = processActivity.sessionManagerOf(id);
      const manager = sm ? sessionManagerStore.getSessionManager(sm) : undefined;
      const place = processActivity.placeOf(id);
      out.push({
        id,
        agent: a.agent,
        name: processActivity.nameOf(id)?.name ?? a.agent,
        project: place?.project?.name ?? a.project?.name ?? place?.folder ?? null,
        where: hostLabelOf(manager?.connectionKey, manager?.hostLabel),
        ring: ringOf(a.state, a.why),
        why: a.why,
        since: processActivity.statusCell(id)?.since,
        runs: runs.get(id) ?? []
      });
    }
    return out.sort((x, y) => (x.why?.rank ?? 5) - (y.why?.rank ?? 5) || (x.since ?? Infinity) - (y.since ?? Infinity));
  });

  $effect(() => (rows.length > 0 ? humanClock.acquire() : undefined));

  let notShown = $state<string | null>(null);

  function focus(row: Row) {
    notShown = onFocus?.({ id: row.id, host: row.where, name: row.name, processId: row.id, tool: row.agent }) ? null : row.id;
  }
</script>

{#if rows.length === 0}
  <p class="empty" data-testid="agent-rows-empty">No agent is running in a terminal this window can see.</p>
{:else}
  <ul class="agent-rows" data-testid="agent-rows">
    {#each rows as row (row.id)}
      <li data-testid="agent-row" data-process-id={row.id} data-level={row.why?.level ?? 'unknown'}>
        <button type="button" class="row" onclick={() => focus(row)} disabled={!onFocus}
          aria-label="{row.name}{row.project ? ` in ${row.project}` : ''} on {row.where}: {row.why ? whyText(row.why, humanClock.now) : row.ring}">
          <span class="ring" aria-hidden="true"><StateRing state={row.ring} announce={false} tooltip={false} /></span>
          <span class="main">
            <span class="line1">
              <span class="name">{row.name}</span>
              {#if row.project}<span class="muted">{row.project}</span>{/if}
              <span class="muted host">{row.where}</span>
              {#if row.since !== undefined}
                <span class="muted in-state" data-testid="agent-row-in-state" title="How long it has been in this state">for {formatAge(humanClock.now - row.since)}</span>
              {/if}
              <ActivityAge why={row.why} />
            </span>
            {#if estimateText(row.why?.estimate, humanClock.now)}
              <span class="estimate" data-testid="agent-row-estimate" title={row.why?.estimate?.basis ? `From its history: ${row.why.estimate.basis}` : undefined}>{estimateText(row.why?.estimate, humanClock.now)}</span>
            {/if}
            {#if row.why}
              <span class="why" data-testid="agent-row-why" class:attention={row.why.level === 'needs-you' || row.why.level === 'stuck'}>{whyText(row.why, humanClock.now)}</span>
            {/if}
            {#if row.runs.length > 0}
              <span class="runs" data-testid="agent-row-runs">
                {#each row.runs.slice(0, RUNS_SHOWN) as run (run.machine + '/' + run.id)}
                  <span class="run" data-testid="agent-row-run" data-state={run.state}>{run.name || run.program || run.kind} — {runLabel(run)}{#if runEstimate(run, humanClock.now)}<span class="run-eta" data-testid="agent-row-run-estimate">{` · ${runEstimate(run, humanClock.now)}`}</span>{/if}</span>
                {/each}
                {#if row.runs.length > RUNS_SHOWN}
                  <span class="run muted" data-testid="agent-row-runs-more">and {row.runs.length - RUNS_SHOWN} more</span>
                {/if}
              </span>
            {/if}
            {#if notShown === row.id}
              <span class="muted" role="status">Not shown in this window.</span>
            {/if}
          </span>
        </button>
      </li>
    {/each}
  </ul>
{/if}

<style>
  .agent-rows {
    list-style: none;
    margin: 0;
    padding: 0;
    display: grid;
    gap: 4px;
  }

  .row {
    position: relative;
    display: flex;
    gap: 8px;
    align-items: flex-start;
    width: 100%;
    padding: 6px 8px;
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background: var(--bg-secondary);
    color: inherit;
    font: inherit;
    text-align: left;
    cursor: pointer;
  }

  .row:disabled { cursor: default; }
  .row:hover:not(:disabled) { background: var(--bg-hover, var(--bg-secondary)); }

  .ring {
    position: relative;
    flex: none;
    width: 12px;
    height: 12px;
    margin-top: 2px;
    border-radius: 50%;
  }

  .main {
    display: flex;
    flex-direction: column;
    gap: 2px;
    min-width: 0;
    flex: 1;
  }

  .line1 {
    display: flex;
    gap: 8px;
    align-items: baseline;
    flex-wrap: wrap;
  }

  .name { font-weight: 600; }
  .muted { color: var(--fg-muted, var(--text-muted, inherit)); font-size: 11px; }
  .host { margin-left: auto; }
  .why { font-size: 12px; overflow-wrap: anywhere; }
  .estimate { font-size: 11px; color: var(--fg-muted, var(--text-muted, inherit)); }
  .why.attention { color: var(--accent-yellow, var(--accent-orange, inherit)); }

  .runs {
    display: flex;
    flex-direction: column;
    gap: 1px;
    font-size: 11px;
    color: var(--fg-muted, var(--text-muted, inherit));
  }

  .empty { color: var(--fg-muted, var(--text-muted, inherit)); font-size: 12px; }
</style>
