<script lang="ts">
  /**
   * The worktrees and branches each connected host's session server removes once their work is merged: the switch and the limit per
   * host, which ones go next and why the others stay, and the removed ones, to bring back. The daemon decides all of it.
   */
  import { onMount } from 'svelte';
  import { clock, count } from '$lib/utils/formats.svelte';
  import { mergedCleanupStore } from '$lib/stores/merged-cleanup.svelte';
  import type { MergedCleanupMode, MergedCleanupRecord, MergedCleanupVerdict } from '$lib/types/merged-cleanup';

  interface Props {
    now: number;
    /** Shows a refusal; null clears it. */
    onNotice: (text: string | null) => void;
  }
  let { now, onNotice }: Props = $props();

  const MODES: { value: MergedCleanupMode; label: string }[] = [
    { value: 'off', label: 'Off' },
    { value: 'report', label: 'Only report' },
    { value: 'auto', label: 'Remove' }
  ];
  const VERDICTS: Record<MergedCleanupVerdict, string> = { due: 'goes next', stays: 'stays', unproven: "can't be told" };
  const STATES: Record<MergedCleanupRecord['state'], string> = { going: 'being removed since', gone: 'removed', broughtBack: 'brought back; removed' };

  const hosts = $derived(mergedCleanupStore.hosts.filter((h) => h.error || h.result?.supported));
  let busy = $state<string | null>(null);
  let destroyed = false;

  onMount(() => {
    const stop = mergedCleanupStore.start();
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
    void act(hostKey, () => mergedCleanupStore.set(hostKey, { limit }));
  }

  const nameOf = (path: string) => path.split(/[\\/]/).at(-1) ?? path;
  const placeOf = (x: { repository: string; worktree?: string | null }) => (x.worktree ? `${x.worktree} (worktree)` : x.repository);
</script>

{#if hosts.length > 0}
  <section aria-labelledby="merged-cleanup-title" data-testid="merged-cleanup">
    <h3 id="merged-cleanup-title">Worktrees and branches of merged work</h3>
    {#each hosts as h (h.hostKey)}
      {@const r = h.result}
      <article class="host" data-testid="merged-cleanup-host" data-host={h.hostKey} aria-label="Merged work on {h.label}">
        {#if r}
          {@const judged = Object.values(r.counts).reduce((sum, n) => sum + n, 0)}
          <div class="head">
            <span class="name">{h.label}</span>
            <label>Once merged
              <select data-testid="merged-cleanup-mode" value={r.mode} disabled={r.pinned || busy === h.hostKey}
                title={r.pinned ? "Set by the server's BEAGLE_MERGED_CLEANUP" : undefined}
                onchange={(e) => { const mode = e.currentTarget.value as MergedCleanupMode; void act(h.hostKey, () => mergedCleanupStore.set(h.hostKey, { mode })); }}>
                {#each MODES as m (m.value)}<option value={m.value}>{m.label}</option>{/each}
              </select>
            </label>
            <label>at most
              <input type="number" min="1" max="500" data-testid="merged-cleanup-limit" value={r.limit} disabled={busy === h.hostKey}
                onchange={(e) => setLimit(h.hostKey, r.limit, e.currentTarget)} />
              at a time
            </label>
          </div>
          {#if r.items.length > 0}
            <details>
              <summary>{count(judged)} merged and still there{judged > r.items.length ? `, ${count(r.items.length)} shown` : ''}</summary>
              <ul>
                {#each r.items as i (`${i.repository}\n${i.branch}\n${i.worktree ?? ''}`)}
                  <li data-testid="merged-cleanup-item" data-verdict={i.verdict}>
                    <span class="name" title={placeOf(i)}>{i.branch}</span>
                    <span class="muted">{nameOf(i.repository)}, {VERDICTS[i.verdict]}: {i.why}</span>
                  </li>
                {/each}
              </ul>
            </details>
          {/if}
          {#if r.records.length > 0}
            <details>
              <summary>{count(r.records.length)} removed; each can be brought back for {count(r.keptDays)} days</summary>
              <ul>
                {#each r.records as x (x.id)}
                  <li data-testid="merged-cleanup-record" data-state={x.state}>
                    <span class="name" title={placeOf(x)}>{x.branch}</span>
                    <span class="muted">{nameOf(x.repository)}, {STATES[x.state]} {clock(x.at, now)}{x.notPushedBack ? '; its copy on the remote is not back' : ''}</span>
                    {#if x.state === 'gone' || x.notPushedBack}
                      <button type="button" disabled={busy === h.hostKey} aria-label={x.notPushedBack ? `Push ${x.branch} again` : `Bring ${x.branch} back`}
                        onclick={() => act(h.hostKey, () => mergedCleanupStore.undo(h.hostKey, x.id))}>{x.notPushedBack ? 'Push again' : 'Bring back'}</button>
                    {/if}
                  </li>
                {/each}
              </ul>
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
