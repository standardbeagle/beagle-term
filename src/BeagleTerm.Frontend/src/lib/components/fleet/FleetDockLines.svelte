<script lang="ts">
  /**
   * The dock's fleet section: one line per physical host — its state, CPU and memory over the last
   * half hour as sparklines, its agent slots and its runs — and the way into the Fleet panel. A line
   * opens the panel at that host. Everything shown is the daemon's (dockHostLines shapes it); a host
   * is a line, not each of its surfaces, because a Windows box and its WSL distro share one set of
   * cores and memory, and that is what "is basebox overloaded?" asks about.
   *
   * One line each at every dock width: columns give way from the right (runs, then the percents,
   * then the memory line) through container queries, and what is hidden stays in the line's name.
   */
  import type { FleetSnapshot } from '$lib/types/fleet';
  import { dockHostLines, dockHostLineLabel, percentText, usageIncomplete, type DockHostState } from '$lib/utils/fleet-dock-lines';
  import FleetSparkline from './FleetSparkline.svelte';

  interface Props {
    snapshot: FleetSnapshot | null;
    /** Opens the Fleet panel, at a host when one is given. */
    onOpen: (host?: string) => void;
  }

  let { snapshot, onOpen }: Props = $props();

  const lines = $derived(dockHostLines(snapshot));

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
        {@const label = dockHostLineLabel(line)}
        {@const partial = usageIncomplete(line)}
        <li>
          <button type="button" class="line" data-testid="dock-fleet-host" data-host={line.name} data-state={line.state}
            aria-label="{label}. Open the Fleet panel at {line.name}" title={label} onclick={() => onOpen(line.name)}>
            <span class="mark state-{line.state}" aria-hidden="true">{MARK[line.state]}</span>
            <span class="name">{line.name}</span>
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
            <span class="col runs" data-testid="dock-fleet-runs">{line.running}{#if line.waiting > 0}<span class="waiting">·{line.waiting}</span>{/if}</span>
          </button>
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
    padding: 0 4px 2px;
  }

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
  @container (max-width: 290px) {
    .runs { display: none; }
  }
  @container (max-width: 250px) {
    .pct { display: none; }
    .cpu, .mem { width: 36px; }
  }
  @container (max-width: 200px) {
    .mem, .agents { display: none; }
  }

  @media (forced-colors: active) {
    .line:focus-visible { outline-color: Highlight; }
  }
</style>
