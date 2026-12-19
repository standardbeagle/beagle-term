<script lang="ts">
  /**
   * "What's new": the changes between the build the phone last ran and this one (`changelog.ts`), newest first.
   * New things and fixes lead; everything else (chores, tests, CI, docs) is folded under Other. Opened from the
   * "Updated" chip or from Settings › App version; never on its own.
   */
  import { onMount } from 'svelte';
  import BottomSheet from './BottomSheet.svelte';
  import { changesBetween, grouped, type Change, type Changelog, type Selection } from '../changelog';

  interface Props {
    from: string | null;
    to: string | null;
    load: () => Promise<Changelog | null>;
    onclose: () => void;
  }

  let { from, to, load, onclose }: Props = $props();

  let selection = $state<Selection | null>(null);
  let failed = $state(false);

  onMount(() => {
    load()
      .then((log) => {
        if (!log) failed = true;
        else selection = changesBetween(log, from, to);
      })
      .catch(() => (failed = true));
  });

  const groups = $derived(selection ? grouped(selection.entries) : null);

  function day(iso: string): string {
    const d = new Date(iso);
    return Number.isNaN(d.getTime()) ? '' : d.toLocaleDateString(undefined, { month: 'short', day: 'numeric' });
  }
</script>

{#snippet item(c: Change)}
  <li class="change">
    <span class="text">{#if c.scope}<span class="scope">{c.scope}</span>{/if}{c.text}</span>
    <span class="meta">{#if c.pr}#{c.pr} · {/if}{day(c.date)}</span>
  </li>
{/snippet}

<BottomSheet title="What's new" {onclose} testid="mobile-whats-new">
  {#if failed}
    <p class="muted" role="status">Could not get the list of changes from your computer.</p>
  {:else if !selection || !groups}
    <p class="muted" role="status">Loading…</p>
  {:else if selection.kind === 'same' || selection.entries.length === 0}
    <p class="muted" role="status" data-testid="mobile-whats-new-empty">No changes since the version you had.</p>
  {:else}
    {#if selection.kind === 'latest'}
      <p class="note" data-testid="mobile-whats-new-note">
        The version you had is not in this list, so these are the latest changes.
      </p>
    {/if}
    {#if groups.feat.length}
      <section class="group" data-group="feat">
        <h3>New</h3>
        <ul data-testid="mobile-whats-new-feat">{#each groups.feat as c, i (i)}{@render item(c)}{/each}</ul>
      </section>
    {/if}
    {#if groups.fix.length}
      <section class="group" data-group="fix">
        <h3>Fixes</h3>
        <ul data-testid="mobile-whats-new-fix">{#each groups.fix as c, i (i)}{@render item(c)}{/each}</ul>
      </section>
    {/if}
    {#if groups.other.length}
      <details class="group other" data-group="other">
        <summary>Other ({groups.other.length})</summary>
        <ul data-testid="mobile-whats-new-other">{#each groups.other as c, i (i)}{@render item(c)}{/each}</ul>
      </details>
    {/if}
  {/if}
</BottomSheet>

<style>
  .group {
    display: flex;
    flex-direction: column;
    gap: 6px;
    margin-bottom: 16px;
  }

  h3,
  summary {
    font-size: 13px;
    font-weight: 650;
    letter-spacing: 0.04em;
    text-transform: uppercase;
    color: var(--text-muted);
  }

  summary {
    min-height: 44px;
    display: flex;
    align-items: center;
  }

  ul {
    list-style: none;
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  .change {
    display: flex;
    flex-direction: column;
    gap: 2px;
    font-size: 15px;
  }

  .group:not(.other) .change .text {
    font-weight: 600;
  }

  .scope {
    display: inline-block;
    margin-right: 6px;
    padding: 0 6px;
    border-radius: 6px;
    font-size: 12px;
    font-weight: 600;
    background: var(--surface-overlay);
    color: var(--text-muted);
  }

  .meta,
  .muted,
  .note {
    color: var(--text-muted);
    font-size: 13px;
  }

  .note {
    margin-bottom: 12px;
  }
</style>
