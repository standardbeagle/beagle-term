<script lang="ts">
  // host-display: names its own machines (a registry's machine names, not connection addresses).
  /**
   * The Fleet panel's efficiency view: the fleet's builds, tests and CI per day — runs as bars, the p90
   * queue wait as a line — the daemon's trend verdict, and a row per host (runs a day, cpu-hours, median
   * and p90 wait, how busy the whole machine is now, how much of its cores tman's runs used, how far its bookings overstate that, and its outcomes:
   * fleet faults — the fleet's own failures — apart from verdicts, failing tests that are the work's result and a
   * success for the fleet, drawn in a neutral colour). Asked of the daemon as `fleet:stats`, which
   * computes every figure from its hourly run history (FleetRunStats.cs); this only draws the answer. The space freed on
   * the disks is each connected host's own count (`cleanup:list`), summed here over the same days.
   */
  import { calendarDay, upTo } from '$lib/utils/formats.svelte';
  import { onMount } from 'svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import { diskCleanupStore } from '$lib/stores/disk-cleanup.svelte';
  import { formatBytes } from '../widgets/network-grid';
  import type { FleetRunStats } from '$lib/types/fleet';
  import { TREND_TEXT, ageText, busyText, causesText, faultsText, ratioText, shareText, statsChart, waitText } from '$lib/utils/fleet-view';

  interface Props {
    /** Days to show, ending today. */
    days?: number;
  }

  let { days = 14 }: Props = $props();

  let stats = $state<FleetRunStats | null>(null);
  let error = $state<string | null>(null);
  let loading = $state(true);
  let destroyed = false;

  const WIDTH = 280;
  const HEIGHT = 56;

  async function load() {
    loading = true;
    const outcome = await tryRequest<FleetRunStats>('fleet:stats', { days });
    if (destroyed) return;
    loading = false;
    if (!outcome.ok) { error = outcome.error.message; return; }
    const value = outcome.value;
    // An answer without days (an older daemon, a relay that dropped it) is said, never drawn half.
    if (!value || !Array.isArray(value.hosts) || !value.fleet || !Array.isArray(value.fleet.days) || !value.trend) {
      error = 'the daemon sent no run history';
      return;
    }
    error = null;
    stats = value;
  }

  onMount(() => {
    void load();
    const stop = diskCleanupStore.start();
    return () => {
      destroyed = true;
      stop();
    };
  });

  const chart = $derived(stats ? statsChart(stats.fleet.days, WIDTH, HEIGHT) : null);
  /** The machines whose latest runs may not be in the figures: why, when the daemon knows, and how old what is counted is. */
  const missing = $derived((stats?.collection ?? []).filter((c) => c.behind || c.error).map((c) => {
    const age = c.collectedAt ? `last read ${ageText(c.collectedAt, stats!.at)} ago` : 'never read';
    return `${c.machine} (${c.error ? `${c.error}; ` : ''}${age})`;
  }));

  const busy = $derived(stats?.fleet.busy);
  const today = $derived(stats?.fleet.days.at(-1));
  const leftOut = $derived((stats?.hosts ?? []).filter((h) => h.leftOut).map((h) => `${h.host} (${h.leftOut})`));

  const freed = $derived(stats ? diskCleanupStore.freedSince(stats.at - stats.days * 86_400_000) : []);

  const freedByAge = $derived(freed.reduce((sum, h) => sum + h.byAge, 0));
  const countByAge = $derived(freed.reduce((sum, h) => sum + h.countByAge, 0));

  function perDay(n: number, of: number): string {
    return of > 0 ? upTo(n / of, 1) : '0';
  }
</script>

<section class="stats" data-testid="fleet-stats" aria-label="Builds, tests and CI over time">
  <div class="head">
    <h3>Efficiency</h3>
    {#if stats}<span class="range">{calendarDay(stats.from)} – {calendarDay(stats.to)}</span>{/if}
    <button type="button" class="refresh" onclick={() => void load()} disabled={loading}>Refresh</button>
  </div>
  {#if error}
    <p class="note" role="status">Could not read the run history: {error}</p>
  {:else if !stats}
    <p class="note">Reading the run history…</p>
  {:else}
    {#if busy}
      <p class="busy" data-testid="fleet-stats-busy" data-state={busy.state}>
        Busy now: <strong>{busyText(busy)}</strong>{#if busy.state === 'measured'}{` (${upTo(busy.cores ?? 0, 1)} of ${busy.capacityCores} cores, Windows and WSL together${busy.at ? `, read ${ageText(busy.at, stats.at)} ago` : ''})`}{/if}
        <span class="detail">— tman's runs today, on average: {shareText(today?.utilisation)}{today?.underWayRuns ? `, ${today.underWayRuns} under way included` : ''}</span>
      </p>
      {#if busy.reason}<p class="note" data-testid="fleet-stats-busy-unknown">Not known now: {busy.reason}</p>{/if}
      {#if leftOut.length > 0}<p class="note" data-testid="fleet-stats-left-out">Not in the share: {leftOut.join('; ')}</p>{/if}
      {#if today?.underWayUnmeasured}
        <p class="note" data-testid="fleet-stats-under-way-unmeasured">{today.underWayUnmeasured} more under way whose CPU tman cannot see: in “Busy now”, not in today's average.</p>
      {/if}
    {/if}
    {#if missing.length > 0}
      <p class="missing" role="status" data-testid="fleet-stats-missing">Missing recent work: {missing.join('; ')}</p>
    {/if}
    <p class="trend" data-testid="fleet-stats-trend" data-verdict={stats.trend.verdict}>
      {TREND_TEXT[stats.trend.verdict] ?? stats.trend.verdict}
      {#if stats.trend.runsPerDayBefore !== undefined && stats.trend.runsPerDayRecent !== undefined}
        <span class="detail">— runs a day {stats.trend.runsPerDayBefore} → {stats.trend.runsPerDayRecent},
          p90 wait {waitText(stats.trend.waitP90Before)} → {waitText(stats.trend.waitP90Recent)}
          (last {stats.trend.windowDays} complete days against the {stats.trend.windowDays} before)</span>
      {/if}
    </p>
    {#if chart}
      <svg class="chart" viewBox="0 0 {WIDTH} {HEIGHT}" width={WIDTH} height={HEIGHT} role="img" data-testid="fleet-stats-chart"
        aria-label="Runs a day, up to {chart.maxRuns}, with the p90 queue wait, up to {waitText(chart.maxWait)}">
        {#each chart.bars as b (b.date)}
          <rect class="bar" x={b.x} y={b.y} width={b.width} height={b.height}><title>{calendarDay(b.date)}: {b.runs} runs</title></rect>
        {/each}
        {#if chart.waitPath}<path class="wait" d={chart.waitPath} />{/if}
      </svg>
      <div class="legend"><span class="key bar-key"></span>runs a day <span class="key wait-key"></span>p90 queue wait</div>
    {/if}
    <table class="hosts" data-testid="fleet-stats-hosts">
      <thead>
        <tr><th>Host</th><th>Runs/day</th><th>CPU-h</th><th>p50</th><th>p90</th><th title="The whole machine's processors now, Windows and WSL together">Now</th><th title="CPU used by tman's runs, of the host's cores, on average over these days">Used</th><th title="Booked core-hours over the CPU-hours that ran: how far bookings overstate use">Booked</th><th title="The fleet's own failures: queue timeouts, limits, lost runs, missing tools, a harness that could not judge, runs cancelled by the system. +N?: failures from before runs were classified, not split.">Fleet faults</th><th title="Failing tests, lint or builds: the work's result. The fleet did its job.">Verdicts</th><th title="Ended while still queued: moved, withdrawn or its caller gone.">Cancelled</th></tr>
      </thead>
      <tbody>
        {#each [...stats.hosts, stats.fleet] as h, i (i === stats.hosts.length ? "\u0000fleet" : h.host)}
          <tr data-testid="fleet-stats-host" data-host={h.host} class:total={h === stats.fleet}>
            <td>{h === stats.fleet ? 'All hosts' : h.host}</td>
            <td>{perDay(h.total.runs, stats.days)}</td>
            <td>{h.total.cpuHours}</td>
            <td>{waitText(h.total.waitP50Seconds)}</td>
            <td>{waitText(h.total.waitP90Seconds)}</td>
            <td data-testid="fleet-stats-now" title={h.busy?.reason}>{busyText(h.busy)}</td>
            <td>{shareText(h.total.utilisation)}</td>
            <td>{ratioText(h.total.bookedOverUsedCores)}</td>
            <td class="faults" class:has-faults={(h.total.fleetFaults ?? 0) > 0} data-testid="fleet-stats-faults"
              title={causesText(h.total.infraCauses) || undefined}>{faultsText(h.total)}{#if h.total.infraFailureRate !== undefined}<span class="rate">{` (${shareText(h.total.infraFailureRate)})`}</span>{/if}</td>
            <td class="verdicts">{h.total.verdicts ?? '–'}</td>
            <td>{h.total.cancelled ?? 0}</td>
          </tr>
        {/each}
      </tbody>
    </table>
    {#if freed.length > 0}
      <p class="note" data-testid="fleet-stats-freed" title={freed.map((h) => `${h.label}: ${formatBytes(h.bytes)}`).join('\n')}>
        Old transcripts and temporary folders: {formatBytes(freed.reduce((sum, h) => sum + h.bytes, 0))} freed in these days on {freed.length === 1 ? freed[0].label : `${freed.length} connected hosts`}.{#if freedByAge > 0 || countByAge > 0}{' '}<span data-testid="fleet-stats-freed-by-age">{formatBytes(freedByAge)} of it by age alone{countByAge > 0 ? ` (${countByAge} ${countByAge === 1 ? 'thing' : 'things'}, each without a handler for its end)` : ''}: whatever made those things neither removed them nor said whose they are.</span>{/if}</p>
    {/if}
    {#if stats.fleet.total.unknown}
      <p class="note" data-testid="fleet-stats-unknown">{stats.fleet.total.unknown} runs ended without an exit status anybody saw: neither passed nor failed.</p>
    {/if}
    {#if stats.fleet.total.unmeasuredRuns}
      <p class="note" data-testid="fleet-stats-unmeasured">{stats.fleet.total.unmeasuredCoreHours} of the {stats.fleet.total.bookedCoreHours} booked core-hours are {stats.fleet.total.unmeasuredRuns}
        runs whose CPU tman cannot see (Windows jobs booked from WSL): not in Used or Booked.</p>
    {/if}
    {#if stats.fleet.total.otherMayBeHolds}
      <p class="note" data-testid="fleet-stats-holds">Up to {stats.fleet.total.otherMayBeHolds} of the {stats.fleet.total.runs} runs may be containers' holds, not work: hours counted before those were left out.</p>
    {/if}
    <p class="note">{stats.storedHours} hours of history, kept {stats.retentionDays} days.</p>
  {/if}
</section>

<style>
  .stats { font-size: var(--fs-meta, 11px); }
  .head { display: flex; align-items: baseline; gap: 8px; }
  h3 { margin: 0; font-size: 12px; }
  .range { color: var(--fg-muted); flex: 1; }
  .refresh {
    background: none;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
    font-size: 10px;
    padding: 1px 6px;
  }
  .trend, .busy { margin: 4px 0; }
  .missing { margin: 4px 0; color: var(--tx-warn, #d4a017); overflow-wrap: anywhere; }
  .detail { color: var(--fg-muted); }
  .chart { display: block; max-width: 100%; }
  .bar { fill: color-mix(in srgb, var(--accent-blue, #4a8fe7) 60%, transparent); }
  .wait { fill: none; stroke: var(--tx-warn, #d4a017); stroke-width: 1.5; }
  .legend { display: flex; align-items: center; gap: 4px; color: var(--fg-muted); font-size: 10px; }
  .key { display: inline-block; width: 10px; height: 6px; margin-left: 6px; }
  .bar-key { background: color-mix(in srgb, var(--accent-blue, #4a8fe7) 60%, transparent); }
  .wait-key { height: 2px; background: var(--tx-warn, #d4a017); }
  .hosts { border-collapse: collapse; margin-top: 6px; width: 100%; }
  .hosts th, .hosts td { text-align: right; padding: 1px 6px; font-variant-numeric: tabular-nums; }
  .hosts th:first-child, .hosts td:first-child { text-align: left; }
  .hosts th { color: var(--fg-muted); font-weight: normal; }
  .total td { border-top: 1px solid var(--border-color); }
  .note { color: var(--fg-muted); margin: 4px 0; }
  /* Only the fleet's own failures are a warning; verdicts are the work's result and stay neutral. */
  .has-faults { color: var(--tx-warn, #d4a017); }
  .rate, .verdicts { color: var(--fg-muted); }
</style>
