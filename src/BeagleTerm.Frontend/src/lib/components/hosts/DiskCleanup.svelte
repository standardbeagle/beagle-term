<script lang="ts">
  /**
   * The old transcripts and temporary folders each connected host's session server cleans up: the switch and the limit per host,
   * what a pass would do now and why each stays, and the trimmed transcripts, to put back. The daemon decides all of it.
   */
  import { onMount } from 'svelte';
  import { clock, count, upTo } from '$lib/utils/formats.svelte';
  import { formatBytes } from '../widgets/network-grid';
  import { cleanupOf, diskCleanupStore } from '$lib/stores/disk-cleanup.svelte';
  import type { DiskCleanupItem, DiskCleanupMode, DiskCleanupRecord, DiskCleanupVerdict, HostDiskCleanup } from '$lib/types/disk-cleanup';

  interface Props {
    now: number;
    /** Shows a refusal; null clears it. */
    onNotice: (text: string | null) => void;
  }
  let { now, onNotice }: Props = $props();

  const MODES: { value: DiskCleanupMode; label: string }[] = [
    { value: 'off', label: 'Off' },
    { value: 'report', label: 'Only report' },
    { value: 'auto', label: 'Clean up' }
  ];
  const VERDICTS: Record<DiskCleanupVerdict, string> = {
    due: 'would be cleaned up', early: 'not old enough', stays: 'stays', unproven: "can't be told"
  };

  const hosts = $derived(diskCleanupStore.hosts.filter((h) => h.error || cleanupOf(h)));
  let busy = $state<string | null>(null);
  let destroyed = false;

  onMount(() => {
    const stop = diskCleanupStore.start();
    return () => {
      destroyed = true;
      stop();
    };
  });

  async function act(hostKey: string, what: () => Promise<string | null>) {
    busy = hostKey;
    onNotice(null);
    const refused = await what();
    if (destroyed) return;
    busy = null;
    onNotice(refused);
  }

  function setLimit(hostKey: string, was: number, input: HTMLInputElement) {
    const limit = input.valueAsNumber;
    if (!Number.isInteger(limit) || limit < 1) {
      input.value = String(was);
      return;
    }
    void act(hostKey, () => diskCleanupStore.set(hostKey, { limit }));
  }

  const judged = (r: HostDiskCleanup) => Object.values(r.counts).reduce((sum, n) => sum + n, 0);
  const nameOf = (path: string) => path.slice(path.lastIndexOf('/') + 1);
  /** Trimmed ones can be put back; a step that was cut off says why. */
  const open = (r: HostDiskCleanup) => r.records.filter((x) => x.state === 'trimmed' || x.state === 'planned' || x.state === 'puttingBack').toReversed();
  const stateText = (x: DiskCleanupRecord) =>
    `${x.state === 'trimmed' ? 'trimmed' : x.state === 'planned' ? 'being cleaned up since' : 'being put back since'} ${clock(x.changedAt, now)}`;
</script>

{#snippet item(i: DiskCleanupItem)}
  <li data-testid="disk-cleanup-item" data-verdict={i.verdict}>
    <span class="name" title={i.path}>{nameOf(i.path)}</span>
    <span class="muted">{VERDICTS[i.verdict]}{i.bytes > 0 ? ` (${formatBytes(i.bytes)})` : ''}: {i.why}</span>
  </li>
{/snippet}

{#if hosts.length > 0}
  <section aria-labelledby="disk-cleanup-title" data-testid="disk-cleanup">
    <h3 id="disk-cleanup-title">Old transcripts and temporary folders</h3>
    {#each hosts as h (h.hostKey)}
      {@const r = cleanupOf(h)}
      <article class="host" data-testid="disk-cleanup-host" data-host={h.hostKey} aria-label="Disk clean-up on {h.label}">
        {#if r}
          {@const due = r.counts.due ?? 0}
          {@const undoable = open(r)}
          <div class="head">
            <span class="name">{h.label}</span>
            <label>When old
              <select data-testid="disk-cleanup-mode" value={r.mode} disabled={r.pinned || busy === h.hostKey}
                title={r.pinned ? "Set by the server's BEAGLE_DISK_CLEANUP" : undefined}
                onchange={(e) => { const mode = e.currentTarget.value as DiskCleanupMode; void act(h.hostKey, () => diskCleanupStore.set(h.hostKey, { mode })); }}>
                {#each MODES as m (m.value)}<option value={m.value}>{m.label}</option>{/each}
              </select>
            </label>
            <label>at most
              <input type="number" min="1" max="500" data-testid="disk-cleanup-limit" value={r.limit} disabled={busy === h.hostKey}
                onchange={(e) => setLimit(h.hostKey, r.limit, e.currentTarget)} />
              at a time
            </label>
            {#if due > 0}
              <button type="button" data-testid="disk-cleanup-now" disabled={busy === h.hostKey}
                onclick={() => act(h.hostKey, () => diskCleanupStore.run(h.hostKey))}>Clean up {count(Math.min(due, r.limit))} now</button>
              <span class="muted">{formatBytes(r.dueBytes)} in {count(due)}</span>
            {/if}
            {#if r.freed > 0}<span class="muted" data-testid="disk-cleanup-freed">{formatBytes(r.freed)} freed so far</span>{/if}
          </div>
          {#if r.problem}<p class="problem" role="status">{r.problem}</p>{/if}
          {#if r.goesOn}<p class="stop muted">Still looking at the disk…</p>{/if}
          {#if undoable.length > 0}
            <details>
              <summary>{count(undoable.length)} can be put back or go on; an original is kept for {upTo(r.originalHours, 1)} hours</summary>
              <ul>
                {#each undoable as x (x.id)}
                  <li data-testid="disk-cleanup-record" data-state={x.state}>
                    <span class="name" title={x.path}>{nameOf(x.path)}</span>
                    <span class="muted">{stateText(x)}{x.problem ? `; ${x.problem}` : ''}</span>
                    {#if x.state === 'trimmed'}
                      <button type="button" disabled={busy === h.hostKey} aria-label="Put {nameOf(x.path)} back"
                        onclick={() => act(h.hostKey, () => diskCleanupStore.undo(h.hostKey, x.id))}>Put back</button>
                    {/if}
                  </li>
                {/each}
              </ul>
            </details>
          {/if}
          {#if r.items.length > 0}
            <details>
              <summary>{count(judged(r))} looked at{judged(r) > r.items.length ? `, ${count(r.items.length)} shown` : ''}</summary>
              <ul>{#each r.items as i (i.path)}{@render item(i)}{/each}</ul>
            </details>
          {/if}
        {:else}
          <p class="stop"><span class="name">{h.label}</span> <span class="muted">{h.error}</span></p>
        {/if}
      </article>
    {/each}
  </section>
{/if}

<style>
  h3 {
    margin: 0 0 6px;
    font-size: var(--fs-label);
    font-weight: 600;
    text-transform: uppercase;
    letter-spacing: 0.05em;
    color: var(--text-muted);
  }
  .host { padding: 4px 0; font-size: var(--fs-meta); }
  .head, .stop { display: flex; flex-wrap: wrap; align-items: center; gap: 2px 12px; margin: 0; padding: 2px 0; }
  .name { font-weight: 600; }
  .muted, summary, label { color: var(--text-muted); }
  .problem { margin: 0; color: var(--tx-warn); }
  ul { list-style: none; margin: 0; padding: 0 0 0 12px; }
  li { display: flex; flex-wrap: wrap; gap: 2px 10px; padding: 1px 0; }
  select, input, button {
    background: var(--surface-raised); border: 1px solid var(--border-strong); border-radius: 4px;
    color: var(--text-primary); font: inherit; padding: 1px 6px;
  }
  input { width: 4.5em; }
  button { background: none; cursor: pointer; }
  button:hover:not(:disabled) { background: var(--surface-hover); }
  button:disabled, select:disabled, input:disabled { opacity: 0.5; cursor: default; }
  select:focus-visible, input:focus-visible, button:focus-visible, summary:focus-visible {
    outline: 2px solid var(--focus-ring); outline-offset: 1px;
  }
</style>
