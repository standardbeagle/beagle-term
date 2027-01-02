<script lang="ts">
  /**
   * "What's new…" (≡ menu): the recent changes the running build carries, newest first. New things and fixes lead;
   * everything else (chores, tests, CI, docs) is folded under Other. The list is the build's own
   * (`$lib/utils/changelog`), the same one the phone's "What's new" reads. Opened by the user only, never on its own.
   */
  import { onMount } from 'svelte';
  import { focusTrap } from '$lib/utils/focus-trap';
  import { dateText } from '$lib/utils/formats.svelte';
  import { fetchChangelog, grouped, textRuns, type Change, type Changelog } from '$lib/utils/changelog';

  interface Props {
    onClose: () => void;
    /** Where the list comes from; the build's own file by default. */
    load?: () => Promise<Changelog | null>;
  }
  let { onClose, load = fetchChangelog }: Props = $props();

  let log = $state.raw<Changelog | null>(null);
  let failed = $state(false);
  let listEl: HTMLDivElement | undefined = $state();

  /** Entries with no title only mark a position in the history. */
  const entries = $derived(log?.entries.filter((e) => e.t) ?? []);
  const groups = $derived(grouped(entries));

  onMount(() => {
    // The list has the keys, so the arrows and Page Down scroll it.
    listEl?.focus({ preventScroll: true });
    function onKey(event: KeyboardEvent) {
      if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); onClose(); }
    }
    window.addEventListener('keydown', onKey, { capture: true });
    load().then((l) => { log = l; failed = !l; }, () => { failed = true; });
    return () => window.removeEventListener('keydown', onKey, { capture: true });
  });

  function meta(c: Change): string {
    const at = Date.parse(c.date);
    return [c.pr ? `#${c.pr}` : '', Number.isNaN(at) ? '' : dateText(at)].filter(Boolean).join(' · ');
  }
</script>

{#snippet list(changes: Change[])}
  <ul>
    {#each changes as c, i (i)}
      <li>
        <span class="text">{#if c.scope}<span class="scope">{c.scope}</span>{/if}{#each textRuns(c.text) as run, j (j)}{#if run.code}<code>{run.text}</code>{:else}{run.text}{/if}{/each}</span>
        <span class="muted">{meta(c)}</span>
      </li>
    {/each}
  </ul>
{/snippet}

<div class="overlay" role="dialog" aria-modal="true" aria-labelledby="changelog-title" tabindex="-1" use:focusTrap data-testid="changelog-dialog">
  <div class="card">
    <h2 id="changelog-title">What's new</h2>

    <!-- svelte-ignore a11y_no_noninteractive_tabindex (a scrolled region must be reachable by keyboard) -->
    <div class="list" role="region" aria-label="Recent changes" tabindex="0" bind:this={listEl}>
      {#if failed}
        <p class="muted" role="status" data-testid="changelog-failed">The list of changes could not be loaded.</p>
      {:else if !log}
        <p class="muted" role="status">Loading…</p>
      {:else if entries.length === 0}
        <p class="muted" role="status" data-testid="changelog-empty">This build carries no list of changes.</p>
      {:else}
        {#if groups.feat.length}
          <section data-testid="changelog-feat"><h3>New</h3>{@render list(groups.feat)}</section>
        {/if}
        {#if groups.fix.length}
          <section data-testid="changelog-fix"><h3>Fixes</h3>{@render list(groups.fix)}</section>
        {/if}
        {#if groups.other.length}
          <details data-testid="changelog-other">
            <summary>Other <span class="muted">{groups.other.length}</span></summary>
            {@render list(groups.other)}
          </details>
        {/if}
      {/if}
    </div>

    <div class="actions">
      <button data-panel-close type="button" onclick={onClose} data-testid="changelog-close">Close</button>
    </div>
  </div>
</div>

<style>
  .overlay {
    position: fixed; inset: 0; z-index: 2000;
    display: flex; align-items: center; justify-content: center;
    background-color: var(--scrim-overlay);
  }
  /* The list scrolls; the title and Close stay in view. */
  .card {
    display: flex; flex-direction: column;
    background-color: var(--surface-raised); border: 1px solid var(--border); border-radius: 8px;
    padding: 20px 24px; width: min(640px, 92%); max-height: 80vh;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }
  h2 { margin: 0 0 8px; font-size: 1.1em; font-weight: 600; }
  h3, summary { margin: 0 0 8px; font-size: 0.95em; font-weight: 600; }
  summary { cursor: pointer; }
  .list { flex: 1; min-height: 0; overflow-y: auto; line-height: 1.4; }
  .list:focus-visible { outline: 1px solid var(--accent); outline-offset: 4px; }
  section, details { margin-bottom: 16px; }
  ul { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 8px; }
  li { display: flex; flex-direction: column; }
  /* A title is free text: a long path or command wraps rather than widening the card. */
  .text { overflow-wrap: anywhere; }
  .muted { color: var(--text-muted); font-size: 0.85em; }
  p.muted { margin: 0; }
  code { font-family: var(--font-mono, monospace); font-size: 0.9em; }
  .text code, .scope { padding: 0 4px; border-radius: 4px; background: var(--surface-overlay); }
  .scope { margin-right: 6px; font-size: 0.8em; color: var(--text-muted); }
  .actions { display: flex; justify-content: flex-end; margin-top: 12px; }
  button {
    font: inherit; padding: 6px 14px; border: 1px solid var(--border); border-radius: 4px;
    background: var(--surface-raised); color: inherit; cursor: pointer;
  }
</style>
