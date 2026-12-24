<script lang="ts">
  /**
   * One machine's details: its tree (always open), and per work target what the list leaves out — every
   * volume that matters with what is free, each disk's load, the kernel's pressure, the daemon's alerts in
   * full, and the SUPPORTING containers running there (what runs on a host, not what work is sent to): each
   * with its use and its limit or "no limit", and their total share of the host.
   */
  import { upTo } from '$lib/utils/formats.svelte';
  import HostRows from './HostRows.svelte';
  import { capText, coresLabel, limitText, memLabel, type HostGroupView, type HostRowView } from './host-rows';

  interface Props {
    group: HostGroupView;
    now: number;
    onBack: () => void;
  }

  let { group, now, onBack }: Props = $props();

  const withDetail = $derived(group.rows.filter((r) => r.containers || r.volumes?.length || r.disks?.length || r.pressure || r.alerts.length));

  function pct(part: number, whole: number | undefined): string {
    return whole && whole > 0 ? `${Math.round((100 * part) / whole)}%` : '';
  }

  function shareText(r: HostRowView): string {
    const c = r.containers!;
    const cap = r.capCores ?? group.capCores;
    const mem = r.capMemMb ?? group.capMemMb;
    const cores = `${coresLabel(c.totalCores)} cores${cap ? ` (${pct(c.totalCores, cap)} of ${coresLabel(cap)})` : ''}`;
    const memory = `${memLabel(c.totalMemMb)}${mem ? ` (${pct(c.totalMemMb, mem)} of ${memLabel(mem)})` : ''}`;
    return `${c.items.length} container${c.items.length === 1 ? '' : 's'} use ${cores} · ${memory}`;
  }

  function pressureText(r: HostRowView): string {
    const p = r.pressure!;
    const f = (label: string, v?: number | null) => (typeof v === 'number' ? `${label} ${upTo(v, 1)}` : '');
    return [f('cpu', p.cpuSome), f('memory', p.memorySome), f('memory full', p.memoryFull), f('io', p.ioSome), f('io full', p.ioFull),
      f('run queue', p.processorQueue)].filter(Boolean).join(' · ');
  }
</script>

<section class="host-details" data-testid="host-details" data-host={group.name} aria-label="Details of {group.name}">
  <header>
    <button type="button" class="back" data-testid="host-details-back" onclick={onBack}>‹ All machines</button>
    <h3>{group.name}</h3>
    {#if capText(group)}<span class="muted">{capText(group)}</span>{/if}
  </header>

  <HostRows {group} {now} place="panel" />

  {#each withDetail as r (r.id)}
    <div class="target" data-testid="host-details-target" data-row={r.id}>
      <h4>{r.name}</h4>
      {#if r.alerts.length}
        <ul class="alerts">
          {#each r.alerts as a, i (i)}<li class="level-{a.level}" data-testid="host-details-alert" data-kind={a.kind}>{a.kind}: {a.reason}</li>{/each}
        </ul>
      {/if}
      {#if r.volumes?.length}
        <table class="volumes" data-testid="host-details-volumes">
          <thead><tr><th>volume</th><th>free</th><th>size</th></tr></thead>
          <tbody>
            {#each r.volumes as v (v.mount)}
              <tr class="level-{v.level}" data-testid="host-details-volume" data-level={v.level}>
                <td>{v.mount}</td><td>{memLabel(v.freeMb)} ({pct(v.freeMb, v.totalMb)})</td><td>{memLabel(v.totalMb)}</td>
              </tr>
            {/each}
          </tbody>
        </table>
      {/if}
      {#if r.disks?.length}
        <p class="muted" data-testid="host-details-disks">disks: {r.disks.map((d) => `${d.name} ${typeof d.busyPercent === 'number' ? `${Math.round(d.busyPercent)}% busy` : ''}${typeof d.queue === 'number' ? ` queue ${d.queue}` : ''}`).join(' · ')}</p>
      {/if}
      {#if r.pressure && pressureText(r)}<p class="muted" data-testid="host-details-pressure">pressure (avg60): {pressureText(r)}</p>{/if}
      {#if r.containers}
        <div class="containers" class:flagged={r.containers.flagged} data-testid="host-containers" data-flagged={r.containers.flagged || undefined}>
          <p class="containers-head" data-testid="host-containers-share">Supporting containers ({r.containers.runtime}): {shareText(r)}</p>
          <ul>
            {#each r.containers.items as c (c.id)}
              <li class="container" class:uncapped={c.uncapped} data-testid="host-container" data-uncapped={c.uncapped || undefined}>
                <span class="name">{c.name}</span>
                <span class="muted">{c.cpuCores !== undefined ? `${coresLabel(c.cpuCores)} cores` : 'cpu unknown'} · {c.memMb !== undefined ? memLabel(c.memMb) : 'memory unknown'}</span>
                <span class="limit" class:none={c.uncapped}>{limitText(c)}</span>
              </li>
            {/each}
          </ul>
        </div>
      {/if}
    </div>
  {/each}
</section>

<style>
  .host-details {
    display: flex;
    flex-direction: column;
    gap: 10px;
    font-size: var(--fs-meta);
  }

  header {
    display: flex;
    align-items: baseline;
    gap: 10px;
  }

  h3,
  h4 {
    margin: 0;
  }

  .back {
    background: none;
    border: none;
    padding: 0;
    color: var(--text-muted);
    font: inherit;
    cursor: pointer;
  }

  .back:focus-visible {
    outline: 2px solid var(--focus-ring);
  }

  .target {
    border-top: 1px solid var(--border);
    padding-top: 6px;
  }

  .alerts,
  .containers ul {
    list-style: none;
    margin: 4px 0;
    padding: 0;
  }

  .level-warning {
    color: var(--intent-warning);
  }

  .level-error {
    color: var(--tx-error);
    font-weight: 600;
  }

  .volumes {
    border-collapse: collapse;
    font-variant-numeric: tabular-nums;
  }

  .volumes th,
  .volumes td {
    text-align: left;
    padding: 0 10px 0 0;
  }

  .muted {
    color: var(--text-subtle);
    margin: 0;
  }

  .containers {
    border-left: 1px solid var(--border);
    padding-left: 8px;
  }

  .containers.flagged {
    border-left: 2px solid var(--intent-warning);
  }

  .containers-head {
    margin: 0;
    color: var(--text-muted);
  }

  .containers.flagged .containers-head {
    color: var(--intent-warning);
  }

  .container {
    display: flex;
    flex-wrap: wrap;
    gap: 2px 8px;
  }

  .name {
    font-weight: 600;
  }

  .limit.none {
    color: var(--intent-warning);
    font-weight: 600;
  }
</style>
