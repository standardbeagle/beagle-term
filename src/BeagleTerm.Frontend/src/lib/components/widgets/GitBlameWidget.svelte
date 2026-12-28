<script lang="ts">
  import When from '$lib/components/When.svelte';
  import { onMount } from 'svelte';
  import { inputMode } from '$lib/stores/input-mode.svelte';
  import type { GitClient } from '$lib/stores/git';
  import { normalizeCommitDetail, commitStatLine, fileChangeLabel, type CommitDetailView } from './git-commit-detail';
  import { refillOnChange } from './git-watch';
  import type { OnPanelData } from '$lib/utils/read-order';
  import {
    type BlameLine,
    extractCommitDates,
    computeDateRange,
    heatColor,
    authorColor,
    computeBlockStarts,
    isBlockStart,
    isBlockEnd,
    formatRelativeDate,
    formatDate,
    tooltipText,
    computeVirtualScroll,
    lineNumberWidth,
    getVisibleLines,
    extractBlameLines,
    isUncommittedHash,
  } from './git-blame';

  interface Props {
    data: Record<string, unknown>;
    /** Session-bound RPC surface. Carries the panel repository binding; frozen clients no-op. */
    client: GitClient;
    /** False while the hosting panel is frozen. */
    connected?: boolean;
    /** Hand a refreshed payload back to the panel, which owns `data`. */
    onData?: OnPanelData;
    /** Re-derive on repository changes (off when another widget already watches). */
    autoRefresh?: boolean;
  }

  let { data, client, connected = true, onData, autoRefresh = true }: Props = $props();

  // Follow the repository: re-derive this panel when HEAD, the index or a ref moves.
  $effect(() => {
    if (!connected || !autoRefresh || !onData) return;
    const push = onData;
    return refillOnChange('gitBlame', client, () => data, (next, read) => push(next, read));
  });


  // Data from backend
  const filePath = $derived((data.Path as string) ?? '');
  const lines = $derived(extractBlameLines(data.Lines));
  const authors = $derived(
    data.Authors && typeof data.Authors === 'object' && !Array.isArray(data.Authors)
      ? (data.Authors as Record<string, number>)
      : {}
  );

  // Layout constants
  /** The gutter of a line is a button: a finger's row is as tall as one (`--tap`, global.css). */
  const rowHeight = $derived(inputMode.touch ? 24 : 20);
  const GUTTER_WIDTH = 220;
  const OVERSCAN = 20;

  // Virtual scroll state
  let containerEl = $state<HTMLDivElement | null>(null);
  let scrollTop = $state(0);
  let containerHeight = $state(400);

  const scrollState = $derived(
    computeVirtualScroll(lines, scrollTop, containerHeight, rowHeight, OVERSCAN)
  );
  const totalHeight = $derived(scrollState.totalHeight);
  const startIndex = $derived(scrollState.startIndex);
  const endIndex = $derived(scrollState.endIndex);
  const visibleLines = $derived(getVisibleLines(lines, startIndex, endIndex));
  const offsetY = $derived(scrollState.offsetY);

  // Selection state
  let selectedHash = $state<string | null>(null);
  let detailLoading = $state(false);
  let commitDetail = $state<CommitDetailView | null>(null);
  /** Why the selected commit's details could not be shown (failed read, unknown commit). */
  let detailError = $state<string | null>(null);

  // Compute unique commits with date range for heat map
  const commitDates = $derived(extractCommitDates(lines));
  const dateRange = $derived(computeDateRange(commitDates));

  // Block boundaries for commit grouping
  const blockStarts = $derived(computeBlockStarts(lines));

  // Line number width for alignment
  const lnWidth = $derived(lineNumberWidth(lines.length));

  // Event handlers
  function handleLineClick(line: BlameLine) {
    if (selectedHash === line.Hash) {
      selectedHash = null;
      commitDetail = null;
      return;
    }
    selectedHash = line.Hash;
    commitDetail = null;
    void loadCommitDetail(line.Hash);
  }

  /**
   * Fetch one commit against the panel repository. Matched by correlation id, so a blame panel on
   * one repo cannot be filled in by a reply meant for another that happens to share a hash prefix.
   */
  async function loadCommitDetail(hash: string): Promise<void> {
    detailError = null;
    // Working-tree lines carry git's all-zero hash; asking for that commit can only fail.
    if (isUncommittedHash(hash)) {
      detailError = 'Not committed yet.';
      return;
    }
    // A frozen panel still lets the user browse what it already has; it just stops fetching more.
    if (!connected) {
      detailError = 'This panel is disconnected.';
      return;
    }
    detailLoading = true;
    const outcome = await client.call<Record<string, unknown>>('git:commitDetail', { hash });
    // The selection may have moved on while the request was in flight.
    if (selectedHash !== hash) return;
    detailLoading = false;
    if (!outcome.ok) {
      // A failure used to fall through to the "click a commit" placeholder, under a selected row.
      if (outcome.error.code !== 'aborted') detailError = outcome.error.message;
      return;
    }
    commitDetail = normalizeCommitDetail(outcome.value);
    if (!commitDetail) detailError = 'No details for this commit.';
  }


  function handleScroll() {
    if (containerEl) {
      scrollTop = containerEl.scrollTop;
    }
  }

  function closeDetail() {
    selectedHash = null;
    commitDetail = null;
  }

  onMount(() => {
    if (containerEl) {
      containerHeight = containerEl.clientHeight;
    }
  });

  // Track container resize
  $effect(() => {
    if (!containerEl) return;
    const observer = new ResizeObserver((entries) => {
      for (const entry of entries) {
        containerHeight = entry.contentRect.height;
      }
    });
    observer.observe(containerEl);
    return () => observer.disconnect();
  });

  // Author count for header
  const authorCount = $derived(Object.keys(authors).length);
</script>

<div class="widget git-blame">
  <div class="blame-header">
    <span class="blame-title">Blame</span>
    <span class="blame-path">{filePath}</span>
    <span class="blame-stats">
      {lines.length} lines, {authorCount} author{authorCount !== 1 ? 's' : ''}
    </span>
  </div>

  <div class="blame-body">
    <div
      class="blame-scroll-container"
      bind:this={containerEl}
      onscroll={handleScroll}
    >
      <div class="blame-scroll-content" style="height: {totalHeight}px;">
        <div class="blame-visible-window" style="transform: translateY({offsetY}px);">
          {#each visibleLines as line, i}
            {@const lineIndex = startIndex + i}
            {@const showAnnotation = isBlockStart(lineIndex, blockStarts)}
            {@const blockEnd = isBlockEnd(lineIndex, lines.length, blockStarts)}
            {@const heat = heatColor(line.Hash, commitDates, dateRange)}
            {@const authorBg = authorColor(line.Author)}
            <div
              class="blame-line"
              class:block-start={showAnnotation}
              class:block-end={blockEnd}
              class:selected={selectedHash === line.Hash}
              style="height: {rowHeight}px;"
              title={tooltipText(line)}
            >
              <!-- Gutter: author annotation block -->
              <button
                type="button"
                class="blame-gutter"
                style="width: {GUTTER_WIDTH}px; background-color: {selectedHash === line.Hash ? 'color-mix(in srgb, var(--accent) 15%, ' + heat + ')' : heat};"
                onclick={() => handleLineClick(line)}
                aria-label="Line {line.LineNumber}: commit {line.ShortHash} by {line.Author}"
                aria-pressed={selectedHash === line.Hash}
              >
                {#if showAnnotation}
                  <span class="blame-author" style="border-left: 3px solid {authorBg};">
                    {line.Author}
                  </span>
                  <span class="blame-date"><When at={line.AuthorDate}>{formatRelativeDate(line.AuthorDate)}</When></span>
                {:else}
                  <span class="blame-gutter-empty"></span>
                {/if}
              </button>

              <!-- Line number -->
              <span class="blame-linenum" style="width: {lnWidth + 1}ch;">
                {line.LineNumber}
              </span>

              <!-- Source content -->
              <pre class="blame-content">{line.Content}</pre>
            </div>
          {/each}
        </div>
      </div>
    </div>

    <!-- Commit detail panel -->
    {#if selectedHash}
      <div class="blame-detail-panel">
        {#if detailLoading}
          <div class="blame-detail-loading">Loading commit details...</div>
        {:else if commitDetail}
          <div class="blame-detail-content">
            <div class="blame-detail-header">
              <span class="blame-detail-hash">{commitDetail.hash.slice(0, 12)}</span>
              <button data-panel-close
                type="button"
                class="blame-detail-close"
                aria-label="Close commit details"
                onclick={closeDetail}
              >&times;</button>
            </div>
            <div class="blame-detail-subject">{commitDetail.subject}</div>
            <div class="blame-detail-meta">
              <span class="blame-detail-author">{commitDetail.author}</span>
              {#if commitDetail.authorEmail}
                <span class="blame-detail-email">&lt;{commitDetail.authorEmail}&gt;</span>
              {/if}
              <span class="blame-detail-date">{formatDate(commitDetail.authorDate)}</span>
            </div>
            {#if commitDetail.body}
              <pre class="blame-detail-body">{commitDetail.body}</pre>
            {/if}
            <div class="blame-detail-stat">{commitStatLine(commitDetail)}</div>
            {#if commitDetail.files && commitDetail.files.length > 0}
              <div class="blame-detail-files">
                <div class="blame-detail-files-title">Changed files ({commitDetail.files.length})</div>
                {#each commitDetail.files as file}
                  <div class="blame-detail-file">
                    <span class="blame-detail-file-state">{fileChangeLabel(file)}</span>
                    <span class="blame-detail-file-path">{file.path}</span>
                  </div>
                {/each}
              </div>
            {/if}
          </div>
        {:else if detailError}
          <div class="blame-detail-loading blame-detail-error" role="alert">{detailError}</div>
        {:else}
          <div class="blame-detail-loading">
            Click a blame block to view details
          </div>
        {/if}
      </div>
    {/if}
  </div>
</div>

<style>
  .git-blame {
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background-color: var(--bg-secondary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    overflow: hidden;
    display: flex;
    flex-direction: column;
  }

  .blame-header {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 12px;
    border-bottom: 1px solid var(--border-color);
    background-color: var(--bg-tertiary);
  }

  .blame-title {
    font-weight: 600;
    color: var(--fg-primary);
  }

  .blame-path {
    color: var(--fg-secondary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    flex: 1;
  }

  .blame-stats {
    font-size: 0.85em;
    color: var(--fg-muted);
    flex-shrink: 0;
  }

  .blame-body {
    display: flex;
    flex: 1;
    min-height: 0;
  }

  .blame-scroll-container {
    flex: 1;
    overflow-y: auto;
    overflow-x: auto;
    min-height: 200px;
    max-height: 500px;
  }

  .blame-scroll-content {
    position: relative;
    min-width: fit-content;
  }

  .blame-visible-window {
    position: relative;
  }

  /* Each blame line row */
  .blame-line {
    display: flex;
    align-items: stretch;
    white-space: nowrap;
  }

  .blame-line.selected {
    outline: 1px solid color-mix(in srgb, var(--accent) 40%, transparent);
  }

  /* Gutter button for annotation */
  .blame-gutter {
    display: flex;
    align-items: center;
    gap: 4px;
    flex-shrink: 0;
    padding: 0 6px;
    border: none;
    cursor: pointer;
    text-align: left;
    font-family: var(--font-mono);
    font-size: 1em;
    color: var(--fg-secondary);
    transition: filter 0.1s;
    overflow: hidden;
  }

  .blame-gutter:hover {
    filter: brightness(0.95);
  }

  .blame-author {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    max-width: 14ch;
    padding-left: 4px;
    font-size: 0.9em;
    color: var(--fg-primary);
  }

  .blame-date {
    font-size: 0.85em;
    color: var(--fg-muted);
    margin-left: auto;
    flex-shrink: 0;
  }

  .blame-gutter-empty {
    display: block;
    width: 100%;
  }

  /* Line number */
  .blame-linenum {
    display: inline-flex;
    align-items: center;
    justify-content: flex-end;
    flex-shrink: 0;
    padding: 0 6px 0 4px;
    color: var(--fg-muted);
    user-select: none;
    border-right: 1px solid var(--border-color);
    font-size: 0.9em;
  }

  /* Source code content */
  .blame-content {
    margin: 0;
    padding: 0 8px;
    display: flex;
    align-items: center;
    color: var(--fg-primary);
    white-space: pre;
    tab-size: 4;
    font-size: 1em;
    line-height: 20px;
  }

  /* Block boundary styling */
  .blame-line.block-start .blame-gutter {
    border-top: 1px solid color-mix(in srgb, var(--fg-muted) 20%, transparent);
  }

  .blame-line.block-start .blame-linenum,
  .blame-line.block-start .blame-content {
    border-top: 1px solid color-mix(in srgb, var(--fg-muted) 10%, transparent);
  }

  /* Detail panel */
  .blame-detail-panel {
    width: 280px;
    flex-shrink: 0;
    border-left: 1px solid var(--border-color);
    overflow-y: auto;
    max-height: 500px;
  }

  .blame-detail-loading {
    padding: 12px;
    text-align: center;
    color: var(--fg-muted);
    font-style: italic;
  }

  .blame-detail-content {
    padding: 8px 12px;
  }

  .blame-detail-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    margin-bottom: 6px;
  }

  .blame-detail-hash {
    font-weight: 600;
    color: var(--intent-warning);
  }

  .blame-detail-close {
    background: transparent;
    border: none;
    color: var(--fg-muted);
    cursor: pointer;
    font-size: 1.2em;
    padding: 0 4px;
    line-height: 1;
  }

  .blame-detail-close:hover {
    color: var(--fg-primary);
  }

  .blame-detail-subject {
    font-weight: 500;
    color: var(--fg-primary);
    margin-bottom: 6px;
    word-break: break-word;
  }

  .blame-detail-meta {
    display: flex;
    flex-wrap: wrap;
    gap: 4px;
    font-size: 0.9em;
    color: var(--fg-secondary);
    margin-bottom: 8px;
  }

  .blame-detail-email {
    color: var(--fg-muted);
  }

  .blame-detail-date {
    color: var(--fg-muted);
  }

  .blame-detail-body {
    margin: 0 0 8px 0;
    padding: 6px 8px;
    background-color: var(--bg-primary, var(--bg-tertiary));
    border-radius: 4px;
    font-size: 0.9em;
    color: var(--fg-secondary);
    white-space: pre-wrap;
    word-break: break-word;
    line-height: 1.4;
  }

  .blame-detail-stat {
    font-size: 0.85em;
    color: var(--fg-muted);
    margin-bottom: 8px;
  }

  .blame-detail-files {
    border-top: 1px solid var(--border-color);
    padding-top: 6px;
  }

  .blame-detail-files-title {
    font-weight: 500;
    color: var(--fg-secondary);
    margin-bottom: 4px;
    font-size: 0.9em;
  }

  .blame-detail-file {
    display: flex;
    gap: 6px;
    padding: 1px 0;
    font-size: 0.9em;
  }

  .blame-detail-file-state {
    flex-shrink: 0;
    width: 1.5em;
    text-align: center;
    font-weight: 600;
    color: var(--fg-muted);
  }

  .blame-detail-file-path {
    color: var(--fg-secondary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
</style>
