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

  interface Props {
    snapshot: FleetSnapshot | null;
    /** Opens the Fleet panel, at a host when one is given. */
    onOpen: (host?: string) => void;
  }

  let { snapshot, onOpen }: Props = $props();

  const lines = $derived(dockHostLines(snapshot));

  /** Hosts whose runs are listed. */
  let open = $state<Set<string>>(new Set());
  /** The clock the waits and elapsed times are drawn against. */
  let now = $state(Date.now());

  onMount(() => {
    const tick = setInterval(() => { now = Date.now(); }, 5_000);
    return () => clearInterval(tick);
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
  <div class="head">
    <span class="title">Fleet</span>
    {#if lines.length > 0}
      <span class="col cpu" aria-hidden="true">cpu</span>
      <span class="col mem" aria-hidden="true">mem</span>
      <span class="col agents" aria-hidden="true" title="Agent slots in use of the budget">agt</span>
      <span class="col work" aria-hidden="true" title="Builds (B), tests (T), CI (C) and other runs (O) running; +waiting and the longest wait">work</span>
      <span class="col runs" aria-hidden="true" title="Runs running · waiting">runs</span>
    {/if}
    <button type="button" class="open" onclick={() => onOpen()} data-testid="dock-fleet-open"
      title="Machines, bookings, agents and leases across the fleet">Open</button>
  </div>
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
            <span class="name">{line.name}</span>
            {#if line.work?.attention === 'stalled'}
              <span class="ring-dot" data-testid="dock-fleet-stalled" aria-hidden="true">
                <StateRing state="stalled" announce={false} label="A run has waited longer than {line.work.stalledAfterMinutes} minutes" />
              </span>
            {/if}
            {#if line.state !== 'ok'}<span class="state-word state-{line.state}">{STATE_WORD[line.state]}</span>{/if}
            {#if line.usage}
              <span class="col cpu">
                <FleetSparkline values={line.usage.cpu} label="CPU" now={line.usage.cpuNow} {partial} />
                <span class="pct" class:partial>{percentText(line.usage.cpuNow)}{#if partial}<span class="star" data-testid="dock-fleet-partial">*</span>{/if}</span>
              </span>
              <span class="col mem">
                <FleetSparkline values={line.usage.mem} label="Memory" now={line.usage.memNow} {partial} />
                <span class="pct" class:partial>{percentText(line.usage.memNow)}{#if partial}<span class="star">*</span>{/if}</span>
              </span>
            {:else}
              <span class="col cpu nodata"></span>
              <span class="col mem nodata"></span>
            {/if}
            <span class="col agents" data-testid="dock-fleet-agents">{line.agents ? `${line.agents.used}/${line.agents.budget}` : ''}</span>
            <span class="col work" data-testid="dock-fleet-work" title={workText(line.work, now)}>
              {#each runningGroups(line.work) as [group, n] (group)}<span class="g g-{group}">{RUN_GROUP_LETTER[group]}{n}</span>{/each}
              {#if waiting > 0}<span class="waiting" data-testid="dock-fleet-waiting">+{waiting}{#if line.work?.oldestWaitSince !== undefined}&nbsp;{ageText(line.work.oldestWaitSince, now)}{/if}</span>{/if}
            </span>
            <span class="col runs" data-testid="dock-fleet-runs">{line.running}{#if line.waiting > 0}<span class="waiting">·{line.waiting}</span>{/if}</span>
          </button>
          </div>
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
  .fleet-lines {
    container-type: inline-size;
    font-size: 11px;
  }

  .head,
  .line {
    display: flex;
    align-items: center;
    gap: 6px;
    min-width: 0;
    white-space: nowrap;
  }

  .head {
    padding: 0 4px 2px 18px;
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

  .work { width: 64px; gap: 2px; overflow: hidden; }
  .head .work { justify-content: flex-start; }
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

  .title {
    flex: 1;
    min-width: 0;
    font-size: 10px;
    text-transform: uppercase;
    letter-spacing: 0.05em;
    color: var(--fg-muted);
  }

  .head .col {
    font-size: 9px;
    color: var(--fg-muted);
    text-align: left;
  }

  .open {
    background: none;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
    font-size: 10px;
    padding: 1px 6px;
    opacity: 0.8;
  }

  .open:hover { opacity: 1; background-color: var(--bg-hover, rgba(255, 255, 255, 0.06)); }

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

  .mark { flex: none; width: 9px; font-size: 9px; text-align: center; }
  .name {
    flex: 1 1 auto;
    min-width: 3em;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .state-word { flex: none; font-size: 10px; }
  .state-ok { color: var(--tx-done); }
  .state-stale { color: var(--tx-warn); }
  .state-unreachable { color: var(--tx-error); }
  .state-no-tman, .state-unknown { color: var(--text-muted); }

  /* Fixed columns, the same in the head and every line, so the figures line up. */
  .col { flex: none; display: inline-flex; align-items: center; gap: 3px; }
  .cpu, .mem { width: 67px; }
  .agents { width: 26px; justify-content: flex-end; }
  .runs { width: 28px; justify-content: flex-end; }
  .head .agents, .head .runs { justify-content: flex-end; }
  .pct {
    width: 28px;
    text-align: right;
    font-variant-numeric: tabular-nums;
    color: var(--fg-muted);
  }
  .agents, .runs { font-variant-numeric: tabular-nums; }
  /* The figure leaves out unbooked load on a surface tman cannot measure: the tooltip says which. */
  .star { color: var(--tx-warn); }
  .waiting { color: var(--tx-warn); }

  .none { padding: 2px 4px; color: var(--fg-muted); }

  /* Narrower docks: give way from the right, keeping each host on one line. */
  @container (max-width: 350px) {
    .runs { display: none; }
  }
  @container (max-width: 290px) {
    .pct { display: none; }
    .cpu, .mem { width: 36px; }
  }
  @container (max-width: 240px) {
    .work, .cost { display: none; }
  }
  @container (max-width: 200px) {
    .mem, .agents, .repo { display: none; }
  }

  @media (forced-colors: active) {
    .line:focus-visible { outline-color: Highlight; }
  }
</style>
