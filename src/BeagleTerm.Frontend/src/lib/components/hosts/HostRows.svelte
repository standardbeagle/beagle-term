<script lang="ts">
  /**
   * One physical machine as a tree: a line for the MACHINE — its total measured use against its cap, its status
   * icons (overload, IO, drive space; hidden when all is well) — and, when open, a line per work target under
   * it (this computer and its WSL distros, a remote box and its distro, a container that is itself a work
   * target), joined by the tree's guide lines. Each child shows its use against its share, what it booked, its
   * own icons, and whether it is over its share or unknown. A machine with one work target is one line.
   *
   * Open or closed is remembered per machine (hostTreeStore); nobody's choice means the place's default
   * (`treeOpen`). A closed machine still shows every child's icons, bubbled up, and a flag when anything under
   * it wants a look (`groupAttention`). Supporting containers are never here: they are the machine's details
   * (HostDetails), reached through `onDetails`.
   */
  import type { Snippet } from 'svelte';
  import {
    capText, coresLabel, diskFreeView, groupAttention, indicators, measureText, memLabel, treeOpen, useOfShareText,
    type HostGroupView, type HostRowView, type IndicatorView
  } from './host-rows';
  import { hostTreeStore, type HostTreePlace } from '$lib/stores/host-tree.svelte';

  interface Props {
    group: HostGroupView;
    now: number;
    place?: HostTreePlace;
    /** Opens the machine's details screen (its volumes, disks, supporting containers). */
    onDetails?: (group: HostGroupView) => void;
    /** Anything a caller adds under a child line. */
    extra?: Snippet<[HostRowView]>;
  }

  let { group, now, place = 'panel', onDetails, extra }: Props = $props();

  const branching = $derived(group.rows.length > 1);
  const open = $derived(branching && treeOpen(place, hostTreeStore.choice(place, group.id)));
  const attention = $derived(groupAttention(group));
  const single = $derived(branching ? undefined : group.rows[0]);
  const machineIcons = $derived(indicators(group.alerts));

  function toggle() {
    hostTreeStore.set(place, group.id, !open);
  }

  function bookedText(r: HostRowView): string {
    return r.booked ? `booked ${coresLabel(r.booked.cores)} cores · ${memLabel(r.booked.memMb)}` : '';
  }

  function attentionText(): string {
    const why: string[] = [];
    if (group.imbalanced) why.push(`${group.rows.filter((r) => (r.over?.length ?? 0) > 0).map((r) => r.name).join(', ')} over its share`);
    const unknown = group.rows.filter((r) => !r.silent && r.measured.state === 'unknown').map((r) => r.name);
    if (unknown.length > 0) why.push(`${unknown.join(', ')}: use unknown`);
    for (const a of group.alerts) why.push(a.reason);
    return why.join('; ');
  }
</script>

{#snippet icons(list: IndicatorView[])}
  {#each list as i (i.kind)}
    <span class="icon icon-{i.kind} level-{i.level}" data-testid="host-indicator" data-kind={i.kind} data-level={i.level}
      title={i.label} aria-label={i.label} role="img">{i.glyph}</span>
  {/each}
{/snippet}

{#snippet disk(r: HostRowView)}
  {@const d = diskFreeView(r.volumes)}
  {#if d}
    <span class="disk level-{d.level}" data-testid="host-row-disk" data-level={d.level} title={d.title}>{d.text}</span>
  {/if}
{/snippet}

<div class="host-tree" class:attention data-testid="host-group" data-host-group={group.name} data-open={open || undefined}
  data-attention={attention || undefined}>
  <div class="machine" data-testid="host-machine">
    {#if branching}
      <button type="button" class="toggle" data-testid="host-toggle" aria-expanded={open}
        aria-label="{open ? 'Hide' : 'Show'} the hosts on {group.name}" onclick={toggle}>{open ? '▾' : '▸'}</button>
    {/if}
    <span class="name">{group.name}</span>
    {#if single?.tag}<span class="badge">{single.tag}</span>{/if}
    {#if single && single.state !== 'ok'}<span class="state" class:calm={single.silent} data-testid="host-row-state">{single.stateText ?? single.state}</span>{/if}
    <span class="measured" class:unknown={group.total.state === 'unknown'} class:partial={group.total.state === 'partial'}
      data-testid="host-total" data-total-state={group.total.state}
      title={group.total.reason ?? group.total.source ?? ''}>{measureText(group.total, now)}</span>
    {#if capText(group)}<span class="muted cap">of {capText(group)}</span>{/if}
    {#if single}{@render disk(single)}{/if}
    {@render icons(machineIcons)}
    {#if attention && !open}<span class="flag" data-testid="host-flag" title={attentionText()} aria-label={attentionText()} role="img">!</span>{/if}
    {#if onDetails}
      <button type="button" class="details" data-testid="host-details-open" onclick={() => onDetails(group)}
        aria-label="Details of {group.name}">Details ›</button>
    {/if}
  </div>
  {#if single}
    {#if single.error}<p class="error" class:calm={single.silent} data-testid="host-row-error">{single.error}</p>{/if}
    {#if single.booked || single.share}<p class="muted sub">{bookedText(single)}</p>{/if}
  {/if}
  {#if open}
    <ul class="tree" aria-label="Hosts on {group.name}">
      {#each group.rows as r (r.id)}
        {@const over = (r.over?.length ?? 0) > 0}
        <li class="row" class:over class:down={r.state !== 'ok'} data-testid="host-row" data-row={r.id} data-state={r.state}
          data-measured={r.measured.state} data-over={over || undefined}>
          <div class="line">
            <span class="name">{r.name}</span>
            {#if r.tag}<span class="badge">{r.tag}</span>{/if}
            {#if r.state !== 'ok'}<span class="state" class:calm={r.silent} data-testid="host-row-state">{r.stateText ?? r.state}</span>{/if}
            <span class="measured" class:unknown={r.measured.state === 'unknown'} class:stale={r.measured.state === 'stale'}
              data-testid="host-row-measured" title={r.measured.reason ?? r.measured.source ?? ''}>{r.measured.state === 'unknown' ? measureText(r.measured, now) : useOfShareText(r) + (r.measured.secondhand ? ' (secondhand)' : '') + (r.measured.state === 'stale' ? ' (stale)' : '')}</span>
            {#if r.share}<span class="muted" data-testid="host-row-share">share {Math.round(r.share.fraction * 100)}%</span>{/if}
            {#if r.booked}<span class="muted" data-testid="host-row-booked">{bookedText(r)}</span>{/if}
            {#if over}<span class="over-badge" data-testid="host-row-over">over its share ({r.over!.join(', ')})</span>{/if}
            {@render disk(r)}
            {@render icons(indicators(r.alerts))}
          </div>
          {#if r.error}<p class="error" class:calm={r.silent} data-testid="host-row-error">{r.error}</p>{/if}
          {#if r.measured.state === 'unknown' && r.measured.reason && !r.error}<p class="why">{r.measured.reason}</p>{/if}
          {#if r.measured.background}<p class="why" data-testid="host-row-background">background (unbooked) {coresLabel(r.measured.background.cores)} cores · {memLabel(r.measured.background.memMb)}</p>{/if}
          {#if r.peerError}<p class="error" data-testid="host-row-peer-error">cannot read its sibling's bookings: {r.peerError}</p>{/if}
          {#if r.measured.secondhand && r.measured.detail}<p class="why" data-testid="host-row-secondhand">read secondhand: {r.measured.detail}</p>{/if}
          {#if r.peerNote}<p class="why" data-testid="host-row-peer-note">sees its sibling secondhand: {r.peerNote}</p>{/if}
          {@render extra?.(r)}
        </li>
      {/each}
    </ul>
  {/if}
</div>

<style>
  .host-tree {
    display: flex;
    flex-direction: column;
    gap: 2px;
    font-size: var(--fs-meta);
    min-width: 0;
  }

  .machine,
  .line {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 2px 8px;
    min-width: 0;
  }

  .toggle,
  .details {
    background: none;
    border: none;
    padding: 0;
    color: var(--text-muted);
    font: inherit;
    cursor: pointer;
  }

  .details {
    margin-left: auto;
  }

  .toggle:focus-visible,
  .details:focus-visible {
    outline: 2px solid var(--focus-ring);
  }

  /* The tree is the connector: children hang off a guide line, each with its own branch. */
  .tree {
    list-style: none;
    margin: 0 0 0 5px;
    padding: 0 0 0 12px;
    border-left: 1px solid var(--border-strong);
  }

  .attention .tree {
    border-left-color: var(--intent-warning);
  }

  .row {
    position: relative;
    padding: 2px 0;
    min-width: 0;
  }

  .row::before {
    content: '';
    position: absolute;
    left: -12px;
    top: 0.75em;
    width: 9px;
    border-top: 1px solid var(--border-strong);
  }

  .row:last-child::after {
    /* Stop the guide line at the last branch. */
    content: '';
    position: absolute;
    left: -13px;
    top: calc(0.75em + 1px);
    bottom: 0;
    width: 2px;
    background: var(--surface-raised);
  }

  .name {
    font-weight: 600;
    overflow-wrap: anywhere;
  }

  .badge {
    border: 1px solid var(--border);
    border-radius: 3px;
    padding: 0 4px;
    color: var(--text-muted);
  }

  .state,
  .error {
    color: var(--tx-error);
  }

  .state.calm,
  .error.calm {
    color: var(--text-muted);
  }

  .measured {
    font-variant-numeric: tabular-nums;
  }

  .measured.unknown,
  .measured.stale,
  .measured.partial {
    color: var(--text-subtle);
    font-style: italic;
  }

  .muted,
  .why {
    color: var(--text-subtle);
  }

  .why,
  .error,
  .sub {
    margin: 0;
  }

  .over-badge,
  .flag {
    color: var(--intent-warning);
    font-weight: 600;
  }

  .icon {
    font-weight: 700;
  }

  .disk {
    color: var(--text-subtle);
    font-variant-numeric: tabular-nums;
  }

  .disk.level-warning {
    color: var(--intent-warning);
    font-weight: 600;
  }

  .disk.level-error {
    color: var(--tx-error);
    font-weight: 600;
  }

  .icon.level-warning {
    color: var(--intent-warning);
  }

  .icon.level-error {
    color: var(--tx-error);
  }
</style>
