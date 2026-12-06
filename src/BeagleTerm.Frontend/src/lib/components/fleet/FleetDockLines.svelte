<script lang="ts">
  /**
   * The dock's fleet section: one line per physical host — its state, CPU and memory over the last
   * half hour as sparklines, its agent slots and its runs — and the way into the Fleet panel. A line
   * opens the panel at that host. Everything shown is the daemon's (dockHostLines shapes it); a host
   * is a line, not each of its surfaces, because a Windows box and its WSL distro share one set of
   * cores and memory, and that is what "is basebox overloaded?" asks about.
   *
   * One line each at every dock width: columns give way from the right (runs, then the percents,
   * then the work column, then the memory line) through container queries, and what is hidden stays
   * in the line's name.
   *
   * The work column is the host's builds, tests and CI: what is running by group (B, T, C, O) and what
   * is waiting, with the longest wait. A host with runs has a disclosure that lists them — who each is
   * for, its repository, how long it has run or waited, what it booked. A run that has waited past the
   * daemon's threshold is `stalled` (the shared activity vocabulary): a ring on the host's line and on
   * the run. The daemon groups the runs and decides the stall; this only draws them.
   */
  import { onMount } from 'svelte';
  import type { FleetSnapshot } from '$lib/types/fleet';
  import {
    dockHostLines, dockHostLineLabel, percentText, usageIncomplete, runningGroups, waitingTotal, workText,
    RUN_GROUP_LETTER, type DockHostState, type DockRunRow
  } from '$lib/utils/fleet-dock-lines';
  import { ageText, coresText, memText } from '$lib/utils/fleet-view';
  import FleetSparkline from './FleetSparkline.svelte';
  import StateRing from '../StateRing.svelte';
  import HostRows from '../hosts/HostRows.svelte';
  import { machineViews, type HostGroupView } from '../hosts/host-rows';
  import { hostResourcesStore } from '$lib/stores/host-resources.svelte';
  import { hostViews } from './fleet-host-view';

  interface Props {
    snapshot: FleetSnapshot | null;
    /** Opens the Fleet panel, at a host when one is given. */
    onOpen: (host?: string) => void;
  }

  let { snapshot, onOpen }: Props = $props();

  const lines = $derived(dockHostLines(snapshot));
  /** Each host's rows (a WSL/Windows pair, containers), shown under its line when there is more than one row or any container. */
  const views = $derived(hostViews(snapshot, machineViews(hostResourcesStore.reply)));
  function pairOf(host: string): HostGroupView | undefined {
    const v = views.find((x) => x.id === host);
    return v && (v.rows.length > 1 || v.rows.some((r) => r.containers)) ? v : undefined;
  }

  /** Hosts whose runs are listed. */
  let open = $state<Set<string>>(new Set());
  /** The clock the waits and elapsed times are drawn against. */
  let now = $state(Date.now());

  onMount(() => {
    const tick = setInterval(() => { now = Date.now(); }, 5_000);
    const stopHosts = hostResourcesStore.start();
    return () => {
      clearInterval(tick);
      stopHosts();
    };
  });

  function toggle(host: string) {
    const next = new Set(open);
    if (next.has(host)) next.delete(host);
    else next.add(host);
    open = next;
  }

  function costText(r: DockRunRow): string {
    const parts: string[] = [];
    if (r.cores !== null) parts.push(`${coresText(r.cores)}c`);
    if (r.memMb !== null) parts.push(memText(r.memMb));
    return parts.join(' ');
  }

  function whenText(r: DockRunRow): string {
    const age = ageText(r.since, now);
    return r.state === 'waiting' ? `waiting ${age || '–'}` : age;
  }

  /** A shape per state, so a state never rests on its colour alone. */
  const MARK: Record<DockHostState, string> = { ok: '●', stale: '◐', unreachable: '✕', 'no-tman': '–', unknown: '○' };
  const STATE_WORD: Record<DockHostState, string> = {
    ok: 'ok', stale: 'stale', unreachable: 'unreachable', 'no-tman': 'no tman', unknown: 'not polled yet'
  };
</script>

<div class="fleet-lines" data-testid="dock-fleet-lines">
  <div class="title-row">
    <button type="button" class="title" onclick={() => onOpen()} data-testid="dock-fleet-open"
      aria-label="Open the Fleet panel" title="Open the Fleet panel: machines, bookings, agents and leases across the fleet">Fleet <span aria-hidden="true">›</span></button>
  </div>
  {#if lines.length > 0}
    <!-- Same grid template (--fleet-cols / --fleet-areas) as every .line, so a heading sits over its column. -->
    <div class="head" data-testid="dock-fleet-head" aria-hidden="true">
      <span class="col cpu" data-col="cpu">cpu</span>
      <span class="col mem" data-col="mem">mem</span>
      <span class="col work" data-col="work" title="Agents (A), builds (B), tests (T), CI (C) and other runs (O) running; +waiting and the longest wait">work</span>
      <span class="col runs" data-col="runs" title="Runs running · waiting">runs</span>
    </div>
  {/if}
  {#if lines.length === 0}
    <div class="none" data-testid="dock-fleet-line">No machines yet</div>
  {:else}
    <ul class="lines" aria-label="Fleet hosts">
      {#each lines as line (line.name)}
        {@const label = dockHostLineLabel(line, now)}
        {@const partial = usageIncomplete(line)}
        {@const expanded = open.has(line.name) && line.runs.length > 0}
        {@const waiting = waitingTotal(line.work)}
        <li class="host-item">
          <div class="host-row">
          {#if line.runs.length > 0}
            <button type="button" class="expand" data-testid="dock-fleet-expand" aria-expanded={expanded}
              aria-label="{expanded ? 'Hide' : 'Show'} the runs on {line.name}" title="{expanded ? 'Hide' : 'Show'} the runs on {line.name}"
              onclick={() => toggle(line.name)}>{expanded ? '▾' : '▸'}</button>
          {:else}
            <span class="expand-space" aria-hidden="true"></span>
          {/if}
          <button type="button" class="line" data-testid="dock-fleet-host" data-host={line.name} data-state={line.state}
            data-attention={line.work?.attention ?? ''}
            aria-label="{label}. Open the Fleet panel at {line.name}" title={label} onclick={() => onOpen(line.name)}>
            <span class="mark state-{line.state}" aria-hidden="true">{MARK[line.state]}</span>
            <span class="id"><span class="name">{line.name}</span>
            {#if line.work?.attention === 'stalled'}
              <span class="ring-dot" data-testid="dock-fleet-stalled" aria-hidden="true">
                <StateRing state="stalled" announce={false} label="A run has waited longer than {line.work.stalledAfterMinutes} minutes" />
              </span>
            {/if}
            {#if line.state !== 'ok'}<span class="state-word state-{line.state}">{STATE_WORD[line.state]}</span>{/if}</span>
            {#if line.usage}
              <span class="col cpu" data-col="cpu">
                <FleetSparkline values={line.usage.cpu} label="CPU" now={line.usage.cpuNow} {partial} />
                <span class="pct" class:partial>{percentText(line.usage.cpuNow)}{#if partial}<span class="star" data-testid="dock-fleet-partial">*</span>{/if}</span>
              </span>
              <span class="col mem" data-col="mem">
                <FleetSparkline values={line.usage.mem} label="Memory" now={line.usage.memNow} {partial} />
                <span class="pct" class:partial>{percentText(line.usage.memNow)}{#if partial}<span class="star">*</span>{/if}</span>
              </span>
            {:else}
              <span class="col cpu nodata" data-col="cpu"></span>
              <span class="col mem nodata" data-col="mem"></span>
            {/if}
            <span class="col work" data-col="work">
              {#if line.agents?.used}<span class="g g-agent" title="Agents running (they share the machine's pool with every other run)"><span aria-hidden="true">A</span><span data-testid="dock-fleet-agents">{line.agents.used}</span></span>{/if}
              <span class="work-runs" data-testid="dock-fleet-work" title={workText(line.work, now)}>
                {#each runningGroups(line.work) as [group, n] (group)}<span class="g g-{group}">{RUN_GROUP_LETTER[group]}{n}</span>{/each}
                {#if waiting > 0}<span class="waiting" data-testid="dock-fleet-waiting">+{waiting}{#if line.work?.oldestWaitSince !== undefined}&nbsp;{ageText(line.work.oldestWaitSince, now)}{/if}</span>{/if}
              </span>
            </span>
            <span class="col runs" data-col="runs" data-testid="dock-fleet-runs">{line.running}{#if line.waiting > 0}<span class="waiting">·{line.waiting}</span>{/if}</span>
          </button>
          </div>
          {#if pairOf(line.name)}
            <div class="pair" data-testid="dock-fleet-pair">
              <HostRows group={pairOf(line.name)!} {now} compact />
            </div>
          {/if}
          {#if expanded}
            <ul class="run-list" data-testid="dock-fleet-runlist" aria-label="Runs on {line.name}">
              {#each line.runs as r (r.id)}
                <li class="run" data-testid="dock-fleet-run" data-run={r.id} data-state={r.state} data-group={r.group}
                  data-attention={r.attention ?? ''}
                  title="{r.label}{r.repo ? ` · ${r.repo}` : ''} · {r.group} on {r.machine} · {whenText(r)}{costText(r) ? ` · booked ${costText(r)}` : ''}{r.attention ? ' · waiting longer than the threshold' : ''}">
                  {#if r.attention}
                    <span class="ring-dot" aria-hidden="true"><StateRing state="stalled" announce={false} /></span>
                  {/if}
                  <span class="g g-{r.group}" aria-hidden="true">{RUN_GROUP_LETTER[r.group]}</span>
                  <span class="run-label">{r.label}</span>
                  {#if r.repo}<span class="repo">{r.repo}</span>{/if}
                  <span class="when" class:waiting={r.state === 'waiting'}>{whenText(r)}</span>
                  <span class="cost">{costText(r)}</span>
                </li>
              {/each}
            </ul>
          {/if}
        </li>
      {/each}
    </ul>
  {/if}
</div>

<style>
  .pair {
    margin: 0 0 2px 18px;
  }

  .fleet-lines {
    container-type: inline-size;
    font-size: 11px;
  }

  /*
   * ONE column definition for the heading row and every host line: both are grids over the same
   * --fleet-cols / --fleet-areas, so a heading cannot drift from its column. The head is inset by the
   * expand button (14px) plus the line's own padding (4px) to start where a line's grid starts, and
   * the line's mark column is an empty area in the head. Container queries below swap the two variables.
   */
  .fleet-lines {
    --fleet-gap: 6px;
    --fleet-cols: 9px minmax(3em, 1fr) 67px 67px 96px 28px;
    --fleet-areas: 'mark id cpu mem work runs';
  }

  .head,
  .line {
    display: grid;
    grid-template-columns: var(--fleet-cols);
    grid-template-areas: var(--fleet-areas);
    align-items: center;
    column-gap: var(--fleet-gap);
    min-width: 0;
    white-space: nowrap;
  }

  .head {
    padding: 0 4px 2px 18px;
  }

  .title-row {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 0 4px 2px 18px;
  }

  .id {
    grid-area: id;
    display: flex;
    align-items: center;
    gap: 6px;
    min-width: 0;
  }

  .host-row {
    display: flex;
    align-items: center;
    min-width: 0;
  }

  .expand,
  .expand-space {
    flex: none;
    width: 14px;
  }

  .expand {
    background: none;
    border: none;
    color: var(--fg-muted);
    cursor: pointer;
    font-size: 9px;
    padding: 0;
    line-height: 1;
  }

  .expand:hover { color: inherit; }
  .expand:focus-visible { outline: 1px solid var(--accent); outline-offset: -1px; }

  .ring-dot {
    position: relative;
    display: inline-block;
    flex: none;
    width: 9px;
    height: 9px;
    border-radius: 50%;
  }

  .g {
    font-variant-numeric: tabular-nums;
    font-size: 10px;
    padding: 0 2px;
    border-radius: 2px;
    background: var(--bg-hover, rgba(255, 255, 255, 0.06));
  }

  .run-list {
    list-style: none;
    margin: 0 0 2px;
    padding: 0 4px 0 18px;
  }

  .run {
    display: flex;
    align-items: center;
    gap: 5px;
    min-width: 0;
    white-space: nowrap;
    padding: 1px 0;
    font-size: 10px;
  }

  .run-label {
    flex: 1 1 auto;
    min-width: 2em;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .repo {
    flex: 0 1 auto;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    color: var(--fg-muted);
  }

  .when, .cost {
    flex: none;
    font-variant-numeric: tabular-nums;
    color: var(--fg-muted);
  }
  .when.waiting { color: var(--tx-warn); }

  /* The title is the way in: a button styled as the heading, with a hover and a focus ring. */
  .title {
    background: none;
    border: none;
    border-radius: 3px;
    padding: 0 4px;
    margin-left: -4px;
    font: inherit;
    font-size: 10px;
    text-transform: uppercase;
    letter-spacing: 0.05em;
    color: var(--fg-muted);
    cursor: pointer;
  }
  .title:hover { color: inherit; background-color: var(--bg-hover, rgba(255, 255, 255, 0.06)); }
  .title:focus-visible { outline: 1px solid var(--accent); outline-offset: 1px; }

  .head .col {
    font-size: 9px;
    color: var(--fg-muted);
  }

  .lines {
    list-style: none;
    margin: 0;
    padding: 0;
  }

  .line {
    width: 100%;
    background: none;
    border: none;
    border-radius: 3px;
    color: inherit;
    font: inherit;
    text-align: left;
    padding: 2px 4px;
    cursor: pointer;
  }

  .line:hover { background-color: var(--bg-hover, rgba(255, 255, 255, 0.06)); }
  .line:focus-visible { outline: 1px solid var(--accent); outline-offset: -1px; }

  .mark { grid-area: mark; width: 9px; font-size: 9px; text-align: center; }
  .name {
    flex: 0 1 auto;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .state-word { flex: none; font-size: 10px; }
  .state-ok { color: var(--tx-done); }
  .state-stale { color: var(--tx-warn); }
  .state-unreachable { color: var(--tx-error); }
  .state-no-tman, .state-unknown { color: var(--text-muted); }

  /* Every column is a grid area; numeric ones right-align, heading and value alike. */
  .col { display: inline-flex; align-items: center; justify-content: flex-end; gap: 3px; min-width: 0; }
  .col.cpu { grid-area: cpu; }
  .col.mem { grid-area: mem; }
    .col.work { grid-area: work; justify-content: flex-start; gap: 2px; overflow: hidden; }
  .col.runs { grid-area: runs; }
  .pct {
    min-width: 28px;
    text-align: right;
    font-variant-numeric: tabular-nums;
    color: var(--fg-muted);
  }
  .runs, .g-agent { font-variant-numeric: tabular-nums; }
  .work-runs { display: inline-flex; gap: 2px; min-width: 0; align-items: center; }
  /* The figure leaves out unbooked load on a surface tman cannot measure: the tooltip says which. */
  .star { color: var(--tx-warn); }
  .waiting { color: var(--tx-warn); }

  .none { padding: 2px 4px; color: var(--fg-muted); }

  /*
   * Narrower docks. The NUMBERS are what a host line is for, so the sparklines give way first, then
   * the less important columns from the right; cpu and mem percentages are never hidden or squeezed
   * (their columns size to the figure, not to a sparkline).
   */
  @container (max-width: 399px) {
    .head, .line { --fleet-cols: 9px minmax(3em, 1fr) 34px 34px 96px 28px; }
    .col :global(.spark) { display: none; }
  }
  @container (max-width: 329px) {
    .head, .line {
      --fleet-cols: 9px minmax(3em, 1fr) 34px 34px 96px;
      --fleet-areas: 'mark id cpu mem work';
    }
    .runs { display: none; }
  }
  @container (max-width: 289px) {
    .head, .line {
      --fleet-cols: 9px minmax(3em, 1fr) 34px 34px;
      --fleet-areas: 'mark id cpu mem';
    }
    .work, .cost { display: none; }
  }
  @container (max-width: 239px) {
    .repo { display: none; }
  }

  @media (forced-colors: active) {
    .line:focus-visible { outline-color: Highlight; }
  }
</style>
