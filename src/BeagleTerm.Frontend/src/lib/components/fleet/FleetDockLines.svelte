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
   * A machine with several work targets (a WSL distro and the Windows beside it, an assignable container) is
   * a tree: closed, it is its one line — the machine's TOTAL use (system-wide, or its targets summed: `≥` and
   * a `?` when that is partial, `–?` when unknown), coloured and flagged `!` when a target is over its share or
   * unknown, with every target's status icons bubbled up. Open, a line per target follows in the same columns
   * (its use against its share, its own work and runs), hung off the tree's guide line. Open or closed is
   * remembered per machine; the dock starts closed. Status icons (overload ▲, IO ⇅, drive space ◧) sit in the
   * line and are hidden when all is well — no extra lines.
   *
   * The work column is the host's builds, tests and CI: what is running by group (B, T, C, O) and what
   * is waiting, with the longest wait. A host with runs has a disclosure that lists them — who each is
   * for, its repository, how long it has run or waited, what it booked. A run that has waited past the
   * daemon's threshold is `stalled` (the shared activity vocabulary): a ring on the host's line and on
   * the run. The daemon groups the runs and decides the stall; this only draws them.
   */
  import { upTo } from '$lib/utils/formats.svelte';
  import { onMount } from 'svelte';
  import type { FleetSnapshot } from '$lib/types/fleet';
  import {
    dockHostLines, dockHostLineLabel, dockStateText, dockSideLineLabel, useText, usageIncomplete, runningGroups, waitingTotal, workText,
    RUN_GROUP_LETTER, type DockHostState, type DockRunRow, type DockHostLine, type DockSideLine
  } from '$lib/utils/fleet-dock-lines';
  import type { FleetHostRuns, FleetUsageSeries } from '$lib/types/fleet';
  import { machineViews, groupAttention, indicators, treeOpen, type HostGroupView, type HostRowView, type IndicatorView } from '../hosts/host-rows';
  import { hostResourcesStore } from '$lib/stores/host-resources.svelte';
  import { fleetAllocationStore } from '$lib/stores/fleet-allocation.svelte';
  import { hostTreeStore } from '$lib/stores/host-tree.svelte';
  import { hostViews } from './fleet-host-view';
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
  /** Each machine as BeagleTerm and the fleet see it together: its total, its work targets, their alerts. */
  const views = $derived(hostViews(snapshot, machineViews(hostResourcesStore.reply)));
  const viewOf = (host: string): HostGroupView | undefined => views.find((v) => v.id === host);

  /** What one dock line draws in its columns. */
  interface Cells {
    usage: FleetUsageSeries | null;
    partial: boolean;
    agents: { used: number; budget: number } | null;
    work: FleetHostRuns | null;
    running: number;
    waiting: number;
    /** The CPU and memory figures as text, replacing the series' own percents (a total, a child's use of its share). */
    cpuText?: string;
    memText?: string;
    over: string[];
  }

  /** A child of an open machine: a work target, with its own work when the fleet books it. */
  interface Child {
    id: string;
    name: string;
    state: DockHostState;
    row: HostRowView | undefined;
    side: DockSideLine | undefined;
  }

  function asDockState(s: string | undefined): DockHostState {
    return s === 'ok' || s === 'stale' || s === 'unreachable' || s === 'asleep' || s === 'no-tman' ? s : 'unknown';
  }

  /** A machine's work targets: the merged view's rows (BeagleTerm's and the fleet's), else the snapshot's surfaces. */
  function childrenOf(line: DockHostLine, view: HostGroupView | undefined): Child[] {
    if (view && view.rows.length > 1)
      return view.rows.map((r) => ({ id: r.id, name: r.name, state: asDockState(r.state), row: r, side: line.sides.find((x) => x.name === r.id) }));
    return line.sides.map((side) => ({ id: side.name, name: side.name, state: side.state, row: undefined, side }));
  }

  const pct = (part: number | undefined, whole: number | undefined) =>
    part !== undefined && whole ? `${Math.round((100 * part) / whole)}%` : undefined;

  /** The machine line's figures: its total against its cap when it has several targets, the series otherwise. */
  function machineCells(l: DockHostLine, view: HostGroupView | undefined, branching: boolean): Cells {
    const c: Cells = { usage: l.usage, partial: usageIncomplete(l), agents: l.agents, work: l.work, running: l.running, waiting: l.waiting, over: [] };
    if (!branching || !view) return c;
    const t = view.total;
    if (t.state === 'unknown') return { ...c, cpuText: '–', memText: '–' };
    const floor = t.state === 'partial' ? '≥' : '';
    return { ...c, partial: false, cpuText: floor + (pct(t.cores, view.capCores) ?? '–'), memText: floor + (pct(t.memMb, view.capMemMb) ?? '–') };
  }

  /** "4.2/5" — a child's use against its share (or its own capacity), never a zero for what is unknown. */
  function childCells(ch: Child): Cells {
    const s = ch.side;
    const r = ch.row;
    const m = r?.measured;
    const known = m && m.state !== 'unknown';
    const gb = (mb: number) => `${upTo(mb / 1024, 1)}G`;
    const cpuText = !known || m!.cores === undefined ? '?' : `${upTo(m!.cores, 1)}${r!.share?.cores !== undefined ? `/${upTo(r!.share.cores, 1)}` : 'c'}`;
    const memText = !known || m!.memMb === undefined ? '?' : `${gb(m!.memMb)}${r!.share?.memMb !== undefined ? `/${gb(r!.share.memMb)}` : ''}`;
    return {
      usage: r ? null : (s?.usage ?? null), partial: s?.bookedOnly ?? false, agents: s?.agents ?? null, work: s?.work ?? null,
      running: s?.running ?? 0, waiting: s?.waiting ?? 0, cpuText: r ? cpuText : undefined, memText: r ? memText : undefined,
      over: r?.over ?? s?.over ?? []
    };
  }

  function childLabel(ch: Child, line: DockHostLine): string {
    if (ch.side) return dockSideLineLabel(ch.side, line, now) + (ch.row ? alertWords(ch.row.alerts) : '');
    const r = ch.row!;
    return `${r.name}, ${r.state}, on ${line.name}, ${r.measured.state === 'unknown' ? 'use unknown' : `using ${childCells(ch).cpuText} cores, ${childCells(ch).memText} memory`}${alertWords(r.alerts)}`;
  }

  function alertWords(alerts: { reason: string }[]): string {
    return alerts.length > 0 ? `. ${alerts.map((a) => a.reason).join('; ')}` : '';
  }

  function machineLabel(line: DockHostLine, view: HostGroupView | undefined, branching: boolean): string {
    let text = dockHostLineLabel(line, now);
    if (branching && view) {
      text += `. Total ${view.total.state}: ${view.total.state === 'unknown' ? 'unknown' : `${machineCells(line, view, true).cpuText} CPU, ${machineCells(line, view, true).memText} memory`}${view.total.missing?.length ? ` (${view.total.missing.join(', ')} unknown)` : ''}`;
      if (view.imbalanced) text += '. Out of balance: a host is over its share';
    }
    if (view) text += alertWords(view.alerts);
    return text;
  }

  /** Runs listed, by `<host>` for a one-target machine or `<host>/<target>` for a child. */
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

  function toggle(key: string) {
    const next = new Set(open);
    if (next.has(key)) next.delete(key);
    else next.add(key);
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
  const MARK: Record<DockHostState, string> = { ok: '●', stale: '◐', unreachable: '✕', asleep: '☾', 'no-tman': '–', unknown: '○' };
  const STATE_WORD: Record<DockHostState, string> = {
    ok: 'ok', stale: 'stale', unreachable: 'unreachable', asleep: 'asleep', 'no-tman': 'no tman', unknown: 'not polled yet'
  };
</script>

{#snippet runsExpander(key: string, label: string, count: number)}
  {#if count > 0}
    {@const expanded = open.has(key)}
    <button type="button" class="expand" data-testid="dock-fleet-expand" aria-expanded={expanded}
      aria-label="{expanded ? 'Hide' : 'Show'} the runs on {label}" title="{expanded ? 'Hide' : 'Show'} the runs on {label}"
      onclick={() => toggle(key)}>{expanded ? '▾' : '▸'}</button>
  {:else}
    <span class="expand-space" aria-hidden="true"></span>
  {/if}
{/snippet}

{#snippet icons(list: IndicatorView[])}
  {#each list as i (i.kind)}
    <span class="icon icon-{i.kind} level-{i.level}" data-testid="dock-fleet-indicator" data-kind={i.kind} data-level={i.level} title={i.label}>{i.glyph}</span>
  {/each}
{/snippet}

{#snippet runList(runs: DockRunRow[], label: string)}
  <ul class="run-list" data-testid="dock-fleet-runlist" aria-label="Runs on {label}">
    {#each runs as r (r.id)}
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
{/snippet}

{#snippet cells(c: Cells, gone = false)}
  {@const waiting = waitingTotal(c.work)}
  {#if gone}
    <!-- It says nothing of its use: its name and how long it has been gone take these columns. -->
  {:else if c.cpuText !== undefined}
    <span class="col cpu" data-col="cpu">
      {#if c.usage}<FleetSparkline values={c.usage.cpu} label="CPU" now={c.usage.cpuNow} partial={c.partial} bookedOnly={c.usage.bookedOnly} />{/if}
      <span class="pct" class:over={c.over.includes('cores')} data-testid="dock-fleet-cpu">{c.cpuText}</span>
    </span>
    <span class="col mem" data-col="mem">
      {#if c.usage}<FleetSparkline values={c.usage.mem} label="Memory" now={c.usage.memNow} partial={c.partial} bookedOnly={c.usage.bookedOnly} />{/if}
      <span class="pct" class:over={c.over.includes('mem')} data-testid="dock-fleet-mem">{c.memText}</span>
    </span>
  {:else if c.usage}
    <span class="col cpu" data-col="cpu">
      <FleetSparkline values={c.usage.cpu} label="CPU" now={c.usage.cpuNow} partial={c.partial} bookedOnly={c.usage.bookedOnly} />
      <span class="pct" class:partial={c.partial} class:over={c.over.includes('cores')}>{useText(c.usage.cpuNow, c.usage.bookedOnly)}{#if c.partial}<span class="star" data-testid="dock-fleet-partial">*</span>{/if}</span>
    </span>
    <span class="col mem" data-col="mem">
      <FleetSparkline values={c.usage.mem} label="Memory" now={c.usage.memNow} partial={c.partial} bookedOnly={c.usage.bookedOnly} />
      <span class="pct" class:partial={c.partial} class:over={c.over.includes('mem')}>{useText(c.usage.memNow, c.usage.bookedOnly)}{#if c.partial}<span class="star">*</span>{/if}</span>
    </span>
  {:else}
    <span class="col cpu nodata" data-col="cpu"></span>
    <span class="col mem nodata" data-col="mem"></span>
  {/if}
  <span class="col work" data-col="work">
    {#if c.agents?.used}<span class="g g-agent" title="Agents running (they share the machine's pool with every other run)"><span aria-hidden="true">A</span><span data-testid="dock-fleet-agents">{c.agents.used}</span></span>{/if}
    <span class="work-runs" data-testid="dock-fleet-work" title={workText(c.work, now)}>
      {#each runningGroups(c.work) as [group, n] (group)}<span class="g g-{group}">{RUN_GROUP_LETTER[group]}{n}</span>{/each}
      {#if waiting > 0}<span class="waiting" data-testid="dock-fleet-waiting">+{waiting}{#if c.work?.oldestWaitSince !== undefined}&nbsp;{ageText(c.work.oldestWaitSince, now)}{/if}</span>{/if}
    </span>
  </span>
  <span class="col runs" data-col="runs" data-testid="dock-fleet-runs">{c.running}{#if c.waiting > 0}<span class="waiting">·{c.waiting}</span>{/if}</span>
{/snippet}

<div class="fleet-lines" data-testid="dock-fleet-lines">
  <div class="title-row">
    <button type="button" class="title" onclick={() => onOpen()} data-testid="dock-fleet-open"
      aria-label="Open the Fleet panel" title="Open the Fleet panel: machines, bookings, agents and leases across the fleet">Fleet <span aria-hidden="true">›</span></button>
  </div>
  {#if fleetAllocationStore.unanswered}
    <div class="not-current" role="status" data-testid="dock-fleet-not-current" title={fleetAllocationStore.unanswered.error}>
      not current: no answer for {ageText(fleetAllocationStore.unanswered.since, Math.max(now, fleetAllocationStore.unanswered.since))}
    </div>
  {/if}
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
        {@const view = viewOf(line.name)}
        {@const kids = childrenOf(line, view)}
        {@const branching = kids.length > 1}
        {@const treeIsOpen = branching && treeOpen('dock', hostTreeStore.choice('dock', line.name))}
        {@const attention = (view ? groupAttention(view) : false) || line.imbalanced}
        {@const total = view?.total.state}
        {@const label = machineLabel(line, view, branching)}
        <li class="host-item" class:branching data-testid="dock-fleet-machine" data-host={line.name} data-open={treeIsOpen || undefined}>
          <div class="host-row">
            {#if branching}
              <button type="button" class="expand tree-toggle" data-testid="dock-fleet-tree" aria-expanded={treeIsOpen}
                aria-label="{treeIsOpen ? 'Hide' : 'Show'} the hosts on {line.name}" title="{treeIsOpen ? 'Hide' : 'Show'} the hosts on {line.name}"
                onclick={() => hostTreeStore.set('dock', line.name, !treeIsOpen)}>{treeIsOpen ? '▾' : '▸'}</button>
            {:else}
              {@render runsExpander(line.name, line.name, line.runs.length)}
            {/if}
            <button type="button" class="line" class:attention class:gone={!branching && line.state === 'unreachable'} data-testid="dock-fleet-host" data-host={line.name} data-state={line.state}
              data-attention={line.work?.attention ?? ''} data-flagged={attention || undefined} data-total={total ?? ''}
              aria-label="{label}. Open the Fleet panel at {line.name}" title={label} onclick={() => onOpen(line.name)}>
              <span class="mark state-{line.state}" class:silent={line.silent} aria-hidden="true">{MARK[line.state]}</span>
              <span class="id"><span class="name">{line.name}</span>
              {#if branching && (total === 'partial' || total === 'unknown')}<span class="unknown-mark" data-testid="dock-fleet-unknown" aria-hidden="true">?</span>{/if}
              {#if attention && branching && !treeIsOpen}<span class="flag" data-testid="dock-fleet-flag" aria-hidden="true">!</span>{/if}
              {@render icons(indicators(view?.alerts ?? []))}
              {#if line.work?.attention === 'stalled'}
                <span class="ring-dot" data-testid="dock-fleet-stalled" aria-hidden="true">
                  <StateRing state="stalled" announce={false} label="A run has waited longer than {line.work.stalledAfterMinutes} minutes" />
                </span>
              {/if}
              {#if line.state !== 'ok'}<span class="state-word state-{line.state}" class:silent={line.silent}>{line.downSince !== null ? dockStateText(line, now) : STATE_WORD[line.state]}</span>{/if}</span>
              {@render cells(machineCells(line, view, branching), !branching && line.state === 'unreachable')}
            </button>
          </div>
          {#if !branching && open.has(line.name) && line.runs.length > 0}
            {@render runList(line.runs, line.name)}
          {/if}
          {#if treeIsOpen}
            <ul class="children" aria-label="Hosts on {line.name}">
              {#each kids as ch (ch.id)}
                {@const key = `${line.name}/${ch.id}`}
                {@const runs = line.runs.filter((r) => r.machine === ch.id)}
                {@const c = childCells(ch)}
                {@const childLabelText = childLabel(ch, line)}
                <li class="child" data-testid="dock-fleet-child" data-host={line.name} data-child={ch.id} data-state={ch.state}
                  data-measure={ch.row?.measured.state ?? ch.side?.measure ?? ''} data-over={c.over.length > 0 || undefined}>
                  <div class="host-row">
                    {@render runsExpander(key, ch.name, runs.length)}
                    <button type="button" class="line" class:gone={ch.state === 'unreachable'} data-testid="dock-fleet-side" data-side={ch.id}
                      aria-label="{childLabelText}. Open the Fleet panel at {line.name}" title={childLabelText} onclick={() => onOpen(line.name)}>
                      <span class="mark state-{ch.state}" class:silent={ch.side?.silent} aria-hidden="true">{MARK[ch.state]}</span>
                      <span class="id"><span class="name">{ch.name}</span>
                      {#if (ch.row?.measured.state ?? ch.side?.measure) === 'unknown'}<span class="unknown-mark" aria-hidden="true">?</span>{/if}
                      {@render icons(indicators(ch.row?.alerts ?? []))}
                      {#if ch.state !== 'ok'}<span class="state-word state-{ch.state}" class:silent={ch.side?.silent}>{ch.side && ch.side.downSince !== null ? dockStateText(ch.side, now) : STATE_WORD[ch.state]}</span>{/if}</span>
                      {@render cells(c, ch.state === 'unreachable')}
                    </button>
                  </div>
                  {#if open.has(key) && runs.length > 0}{@render runList(runs, ch.name)}{/if}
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
  /*
   * An open machine's targets hang off a guide line in the gutter: the tree is the connector. The children
   * keep the machine's grid (so every column stays under its heading); the indent is inside the name column.
   */
  .children {
    position: relative;
    list-style: none;
    margin: 0;
    padding: 0;
  }

  .children::before {
    content: '';
    position: absolute;
    left: 3px;
    top: 0;
    bottom: 0.75em;
    border-left: 1px solid var(--border-strong);
  }

  .child {
    position: relative;
  }

  .child::before {
    content: '';
    position: absolute;
    left: 3px;
    top: 0.75em;
    width: 4px;
    border-top: 1px solid var(--border-strong);
  }

  .child .id {
    padding-left: 8px;
  }

  .line.attention .name,
  .flag {
    color: var(--intent-warning);
  }

  .flag {
    font-weight: 700;
  }

  .icon {
    font-weight: 700;
    line-height: 1;
  }

  .icon.level-warning {
    color: var(--intent-warning);
  }

  .icon.level-error {
    color: var(--tx-error);
  }
  .pct.over {
    color: var(--intent-warning);
    font-weight: 600;
  }

  .unknown-mark {
    color: var(--text-subtle);
    font-style: italic;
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
  .line.gone .id { grid-column: id-start / mem-end; }
  .not-current { font-size: 10px; color: var(--tx-warn); padding: 0 4px 2px; }
  .state-ok { color: var(--tx-done); }
  .state-stale { color: var(--tx-warn); }
  .state-unreachable { color: var(--tx-error); }
  /* Off or out of reach is normal, not a fault. */
  .state-unreachable.silent { color: var(--text-muted); }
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
