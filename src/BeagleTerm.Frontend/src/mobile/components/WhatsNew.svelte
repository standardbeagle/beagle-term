<script lang="ts">
  /**
   * "What's new": the changes between the build the phone last ran and this one (`changelog.ts`), newest first.
   * New things and fixes lead; everything else (chores, tests, CI, docs) is folded under Other. Opened from the
   * "Updated" chip or from Settings › App version; never on its own.
   */
  import { onMount } from 'svelte';
  import BottomSheet from './BottomSheet.svelte';
  import { changesBetween, grouped, textRuns, type Change, type Changelog, type Selection } from '../changelog';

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

  function day(iso: string, year = false): string {
    const d = new Date(iso);
    return Number.isNaN(d.getTime())
      ? ''
      : d.toLocaleDateString(undefined, { month: 'short', day: 'numeric', ...(year ? { year: 'numeric' } : {}) });
  }

  /** A commit as the app names builds: its first seven characters. */
  const short = (commit: string | null) => (commit ? commit.slice(0, 7) : null);

  /** The release this sheet describes: the build the phone runs now, when it was made, and how much it brought. */
  const release = $derived.by(() => {
    if (!selection || selection.entries.length === 0) return null;
    const n = selection.entries.length;
    const since = selection.kind === 'between' ? short(from) : null;
    return {
      name: short(to) ?? short(selection.entries[0].c),
      date: day(selection.entries[0].d, true),
      summary: `${n} ${n === 1 ? 'change' : 'changes'}${since ? ` since ${since}` : ''}`
    };
  });
</script>

{#snippet item(c: Change)}
  <li class="change">
    <span class="text">{#if c.scope}<span class="scope">{c.scope}</span>{/if}{#each textRuns(c.text) as run, i (i)}{#if run.code}<code>{run.text}</code>{:else}{run.text}{/if}{/each}</span>
    <span class="meta">{[c.pr ? `#${c.pr}` : '', day(c.date)].filter(Boolean).join(' · ')}</span>
  </li>
{/snippet}

<BottomSheet title="What's new" {onclose} testid="mobile-whats-new">
  <div class="content" data-testid="mobile-whats-new-content">
    {#if failed}
      <p class="muted" role="status">Could not get the list of changes from your computer.</p>
    {:else if !selection || !groups}
      <p class="muted" role="status">Loading…</p>
    {:else if selection.kind === 'same' || selection.entries.length === 0}
      <p class="muted" role="status" data-testid="mobile-whats-new-empty">No changes since the version you had.</p>
    {:else}
      {#if release}
        <header class="release" data-testid="mobile-whats-new-release">
          <h3>Version <code>{release.name}</code></h3>
          <p class="when">{[release.date, release.summary].filter(Boolean).join(' · ')}</p>
        </header>
      {/if}
      {#if selection.kind === 'latest'}
        <p class="note" data-testid="mobile-whats-new-note">
          The version you had is not in this list, so these are the latest changes.
        </p>
      {/if}
      {#if groups.feat.length}
        <section class="group" data-group="feat">
          <h4>New</h4>
          <ul data-testid="mobile-whats-new-feat">{#each groups.feat as c, i (i)}{@render item(c)}{/each}</ul>
        </section>
      {/if}
      {#if groups.fix.length}
        <section class="group" data-group="fix">
          <h4>Fixes</h4>
          <ul data-testid="mobile-whats-new-fix">{#each groups.fix as c, i (i)}{@render item(c)}{/each}</ul>
        </section>
      {/if}
      {#if groups.other.length}
        <details class="group other" data-group="other">
          <summary><h4>Other</h4><span class="count">{groups.other.length}</span></summary>
          <ul data-testid="mobile-whats-new-other">{#each groups.other as c, i (i)}{@render item(c)}{/each}</ul>
        </details>
      {/if}
    {/if}
  </div>
</BottomSheet>

<style>
  /* The sheet's own body has no inset: the content scrolls inside it, clear of the screen's edges and its notch. */
  .content {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    overscroll-behavior: contain;
    padding: 4px calc(16px + env(safe-area-inset-right)) 24px calc(16px + env(safe-area-inset-left));
    line-height: 1.4;
  }

  /* A readable measure when the sheet is as wide as a desktop window. */
  .content > * {
    max-width: 680px;
  }

  .release {
    padding-bottom: 12px;
    border-bottom: 1px solid var(--border);
    margin-bottom: 4px;
  }

  .release h3 {
    font-size: 17px;
    font-weight: 650;
    line-height: 1.25;
    color: var(--text-primary);
  }

  .release h3 code {
    font-size: 15px;
  }

  .when {
    margin-top: 2px;
  }

  .group {
    display: flex;
    flex-direction: column;
    gap: 8px;
    padding-top: 16px;
  }

  h4 {
    font-size: 13px;
    font-weight: 700;
    letter-spacing: 0.05em;
    text-transform: uppercase;
    color: var(--text-primary);
  }

  summary {
    min-height: 44px;
    display: flex;
    align-items: center;
    gap: 8px;
    cursor: pointer;
  }

  .group.other {
    padding-top: 4px;
  }

  /* The fold's own marker (display: flex drops the browser's): its glyph says its state, right while folded, down once
     open. A rotated glyph pointed right while open, as a transform does nothing on an inline pseudo-element. */
  summary::before {
    content: '▸';
    font-size: 12px;
    color: var(--text-muted);
  }

  details[open] > summary::before {
    content: '▾';
  }

  .count {
    font-size: 13px;
    color: var(--text-muted);
  }

  ul {
    list-style: none;
    display: flex;
    flex-direction: column;
    gap: 12px;
  }

  .change {
    display: flex;
    flex-direction: column;
    gap: 2px;
    min-width: 0;
  }

  /* A title is free text: a long path or command wraps rather than pushing the sheet sideways. */
  .text {
    font-size: 15px;
    font-weight: 400;
    color: var(--text-primary);
    overflow-wrap: anywhere;
  }

  code {
    font-family: var(--font-mono, ui-monospace, 'SF Mono', Menlo, Consolas, monospace);
    font-size: 0.9em;
    overflow-wrap: anywhere;
  }

  .text code {
    padding: 0 4px;
    border-radius: 4px;
    background: var(--surface-overlay);
  }

  .scope {
    display: inline-block;
    margin-right: 6px;
    padding: 0 6px;
    border-radius: 6px;
    font-size: 12px;
    font-weight: 600;
    vertical-align: 1px;
    background: var(--surface-overlay);
    color: var(--text-muted);
  }

  .meta,
  .muted,
  .note,
  .when {
    color: var(--text-muted);
    font-size: 13px;
  }

  .note {
    padding-top: 12px;
  }
</style>
