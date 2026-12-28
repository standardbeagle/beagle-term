<script lang="ts">
  import { onMount } from 'svelte';
  import type { GitClient } from '$lib/stores/git';
  import { normalizeCommitDetail, commitStatLine, fileChangeLabel, type CommitDetailView } from './git-commit-detail';
  import { refillOnChange } from './git-watch';
  import type { OnPanelData } from '$lib/utils/read-order';
  import {
    laneColor,
    classifyRef,
    isMergeCommit,
    formatDate,
    buildNodeRowMap,
    computeRangeStats,
    computeGraphWidth,
    edgePath as utilEdgePath,
    computeVirtualScrollWindow,
    totalHeight as utilTotalHeight,
    offsetIndex,
    isInHighlightedPath as utilIsInHighlightedPath,
    isInRange as utilIsInRange,
    extractDag,
    NODE_RADIUS,
    ROW_HEIGHT,
    LANE_WIDTH,
    LEFT_PAD,
    type DagNode,
    type DagEdge,
  } from './git-dag';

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
    return refillOnChange('gitDag', client, () => data, (next, read) => push(next, read));
  });


  // Data from backend
  const dag = $derived(extractDag(data));
  const nodes = $derived(dag.nodes);
  const edges = $derived(dag.edges);
  const maxColumns = $derived(dag.maxColumns);

  const TEXT_PAD = 12;

  // Virtual scroll state
  let containerEl = $state<HTMLDivElement | null>(null);
  let scrollTop = $state(0);
  let containerHeight = $state(400);

  const overscan = 10;
  const totalHeight = $derived(utilTotalHeight(nodes.length));
  const startIndex = $derived(computeVirtualScrollWindow(scrollTop, containerHeight, nodes.length, overscan).startIndex);
  const endIndex = $derived(computeVirtualScrollWindow(scrollTop, containerHeight, nodes.length, overscan).endIndex);
  const visibleNodes = $derived(nodes.slice(startIndex, endIndex));
  const offsetY = $derived(offsetIndex(startIndex));

  // SVG graph width
  const graphWidth = $derived(computeGraphWidth(maxColumns));

  // Selection state
  let selectedHash = $state<string | null>(null);
  let detailLoading = $state(false);
  let commitDetail = $state<CommitDetailView | null>(null);
  /** Why the selected commit's details could not be shown (failed read, unknown commit). */
  let detailError = $state<string | null>(null);

  // Collapse state for merge ranges
  let collapsedRanges = $state<Set<string>>(new Set());

  // Range selection
  let rangeStart = $state<string | null>(null);
  let rangeEnd = $state<string | null>(null);

  const rangeActive = $derived(rangeStart !== null && rangeEnd !== null);
  const rangeIndices = $derived.by(() => {
    if (!rangeStart || !rangeEnd) return { start: -1, end: -1 };
    const si = nodes.findIndex((n) => n.Hash === rangeStart);
    const ei = nodes.findIndex((n) => n.Hash === rangeEnd);
    return { start: Math.min(si, ei), end: Math.max(si, ei) };
  });
  const rangeStats = $derived.by(() => {
    const { start, end } = rangeIndices;
    return computeRangeStats(nodes, start, end);
  });

  // Highlight path between two selected nodes
  const highlightedHashes = $derived.by(() => {
    if (!rangeStart || !rangeEnd) return new Set<string>();
    const { start, end } = rangeIndices;
    if (start < 0 || end < 0) return new Set<string>();
    return new Set(nodes.slice(start, end + 1).map((n) => n.Hash));
  });

  // Build edge lookup for visible range
  const nodeRowMap = $derived.by(() => buildNodeRowMap(nodes));

  function isInHighlightedPath(hash: string): boolean {
    return utilIsInHighlightedPath(hash, highlightedHashes);
  }

  function isInRange(index: number): boolean {
    if (!rangeActive) return false;
    const { start, end } = rangeIndices;
    return utilIsInRange(index, start, end, nodes.length);
  }

  // Event handlers
  function handleNodeClick(node: DagNode, event: MouseEvent) {
    if (event.shiftKey && selectedHash) {
      // Range selection with shift-click
      rangeStart = selectedHash;
      rangeEnd = node.Hash;
      return;
    }

    if (selectedHash === node.Hash) {
      selectedHash = null;
      commitDetail = null;
      rangeStart = null;
      rangeEnd = null;
      return;
    }

    selectedHash = node.Hash;
    rangeStart = null;
    rangeEnd = null;
    commitDetail = null;
    void loadCommitDetail(node.Hash);
  }

  /**
   * Fetch one commit against the panel repository. The reply is matched by correlation id, so two
   * DAG panels on two repositories no longer answer each other: `git:commitDetailData` used to be
   * a broadcast that every open widget consumed and filtered only by hash.
   */
  async function loadCommitDetail(hash: string): Promise<void> {
    detailError = null;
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


  function toggleCollapse(hash: string) {
    const next = new Set(collapsedRanges);
    if (next.has(hash)) {
      next.delete(hash);
    } else {
      next.add(hash);
    }
    collapsedRanges = next;
  }

  function handleScroll() {
    if (containerEl) {
      scrollTop = containerEl.scrollTop;
    }
  }

  // Build SVG path for an edge within the visible window
  function edgePath(edge: DagEdge): string | null {
    return utilEdgePath(edge, nodes, nodeRowMap);
  }

  // Filter edges to only those touching visible rows
  const visibleEdges = $derived.by(() => {
    const rowMap = nodeRowMap;
    return edges.filter((e) => {
      const fromRow = rowMap.get(e.From);
      const toRow = rowMap.get(e.To);
      if (fromRow === undefined || toRow === undefined) return false;
      const minRow = Math.min(fromRow, toRow);
      const maxRow = Math.max(fromRow, toRow);
      return maxRow >= startIndex && minRow <= endIndex;
    });
  });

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
</script>

<div class="widget git-dag">
  <div class="dag-header">
    <span class="dag-title">Commit Graph</span>
    <span class="dag-count">{nodes.length} commits</span>
    {#if rangeActive && rangeStats}
      <span class="dag-range-stats">
        {rangeStats?.commits} selected, {rangeStats?.authors} author{rangeStats?.authors !== 1 ? 's' : ''}
      </span>
    {/if}
  </div>

  <div class="dag-body">
    <div
      class="dag-scroll-container"
      bind:this={containerEl}
      onscroll={handleScroll}
    >
      <div class="dag-scroll-content" style="height: {totalHeight}px;">
        <div class="dag-visible-window" style="transform: translateY({offsetY}px);">
          <!-- SVG layer for edges and nodes -->
          <svg
            class="dag-graph-svg"
            width={graphWidth}
            height={(endIndex - startIndex) * ROW_HEIGHT}
            aria-hidden="true"
          >
            <!-- Edges -->
            {#each visibleEdges as edge}
              {@const path = edgePath(edge)}
              {#if path}
                {@const rowMap = nodeRowMap}
                {@const fromNode = nodes[rowMap.get(edge.From) ?? 0]}
                <path
                  d={path}
                  fill="none"
                  stroke={laneColor(fromNode.Column)}
                  stroke-width="1.5"
                  opacity={highlightedHashes.size > 0
                    ? (highlightedHashes.has(edge.From) && highlightedHashes.has(edge.To) ? 1 : 0.2)
                    : 0.6}
                  style="transform: translateY({-offsetY}px);"
                />
              {/if}
            {/each}

            <!-- Nodes -->
            {#each visibleNodes as node, i}
              {@const rowIndex = startIndex + i}
              {@const cx = LEFT_PAD + node.Column * LANE_WIDTH}
              {@const cy = i * ROW_HEIGHT + ROW_HEIGHT / 2}
              <circle
                cx={cx}
                cy={cy}
                r={isMergeCommit(node) ? NODE_RADIUS + 1 : NODE_RADIUS}
                fill={selectedHash === node.Hash ? 'var(--text-primary)' : laneColor(node.Column)}
                stroke={laneColor(node.Column)}
                stroke-width={selectedHash === node.Hash ? 2 : (isInRange(rowIndex) ? 2 : 1)}
                opacity={highlightedHashes.size > 0
                  ? (isInHighlightedPath(node.Hash) ? 1 : 0.3)
                  : 1}
                class="dag-node"
              />
            {/each}
          </svg>

          <!-- Text labels layer -->
          <div class="dag-labels" style="left: {graphWidth + TEXT_PAD}px;">
            {#each visibleNodes as node, i}
              {@const rowIndex = startIndex + i}
              <div
                class="dag-row"
                class:selected={selectedHash === node.Hash}
                class:in-range={isInRange(rowIndex)}
                class:dimmed={highlightedHashes.size > 0 && !isInHighlightedPath(node.Hash)}
                style="height: {ROW_HEIGHT}px;"
              >
                <button
                  type="button"
                  class="dag-row-btn"
                  onclick={(e: MouseEvent) => handleNodeClick(node, e)}
                  aria-pressed={selectedHash === node.Hash}
                >
                  <span class="dag-hash">{node.ShortHash}</span>
                  {#if node.Refs.length > 0}
                    <span class="dag-refs">
                      {#each node.Refs as ref}
                        {@const classified = classifyRef(ref)}
                        <span class="dag-ref dag-ref-{classified.type}">{classified.label}</span>
                      {/each}
                    </span>
                  {/if}
                  <span class="dag-subject">{node.Subject}</span>
                  <span class="dag-meta">
                    <span class="dag-author">{node.Author}</span>
                    <span class="dag-date">{formatDate(node.AuthorDate)}</span>
                  </span>
                </button>
                {#if isMergeCommit(node)}
                  <button
                    type="button"
                    class="dag-collapse-btn"
                    onclick={(e: MouseEvent) => { e.stopPropagation(); toggleCollapse(node.Hash); }}
                    title={collapsedRanges.has(node.Hash) ? 'Expand merge' : 'Collapse merge'}
                    aria-label={collapsedRanges.has(node.Hash) ? 'Expand merge' : 'Collapse merge'}
                  >
                    {collapsedRanges.has(node.Hash) ? '\u25B6' : '\u25BC'}
                  </button>
                {/if}
              </div>
            {/each}
          </div>
        </div>
      </div>
    </div>

    <!-- Commit detail panel -->
    {#if selectedHash}
      <div class="dag-detail-panel">
        {#if detailLoading}
          <div class="dag-detail-loading">Loading commit details...</div>
        {:else if commitDetail}
          <div class="dag-detail-content">
            <div class="dag-detail-header">
              <span class="dag-detail-hash">{commitDetail.hash.slice(0, 12)}</span>
              <button data-panel-close
                type="button"
                class="dag-detail-close"
                aria-label="Close commit details"
                onclick={() => { selectedHash = null; commitDetail = null; }}
              >&times;</button>
            </div>
            <div class="dag-detail-subject">{commitDetail.subject}</div>
            <div class="dag-detail-meta">
              <span class="dag-detail-author">{commitDetail.author}</span>
              {#if commitDetail.authorEmail}
                <span class="dag-detail-email">&lt;{commitDetail.authorEmail}&gt;</span>
              {/if}
              <span class="dag-detail-date">{formatDate(commitDetail.authorDate)}</span>
            </div>
            {#if commitDetail.body}
              <pre class="dag-detail-body">{commitDetail.body}</pre>
            {/if}
            <div class="dag-detail-stat">{commitStatLine(commitDetail)}</div>
            {#if commitDetail.files && commitDetail.files.length > 0}
              <div class="dag-detail-files">
                <div class="dag-detail-files-title">Changed files ({commitDetail.files.length})</div>
                {#each commitDetail.files as file}
                  <div class="dag-detail-file">
                    <span class="dag-detail-file-state">{fileChangeLabel(file)}</span>
                    <span class="dag-detail-file-path">{file.path}</span>
                  </div>
                {/each}
              </div>
            {/if}
          </div>
        {:else if detailError}
          <div class="dag-detail-loading dag-detail-error" role="alert">{detailError}</div>
        {:else}
          <div class="dag-detail-loading">
            Click a commit to view details
          </div>
        {/if}
      </div>
    {/if}
  </div>

  {#if rangeActive && rangeStats}
    <div class="dag-range-summary">
      <span class="dag-range-count">{rangeStats?.commits} commits selected</span>
      <span class="dag-range-authors">
        by {rangeStats?.authorList?.join(', ')}
      </span>
    </div>
  {/if}
</div>

<style>
  .git-dag {
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background-color: var(--bg-secondary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    overflow: hidden;
    display: flex;
    flex-direction: column;
  }

  .dag-header {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 12px;
    border-bottom: 1px solid var(--border-color);
    background-color: var(--bg-tertiary);
  }

  .dag-title {
    font-weight: 600;
    color: var(--fg-primary);
  }

  .dag-count {
    font-size: 0.85em;
    color: var(--fg-muted);
    margin-left: auto;
  }

  .dag-range-stats {
    font-size: 0.8em;
    padding: 1px 6px;
    border-radius: 3px;
    background-color: color-mix(in srgb, var(--accent) 15%, var(--bg-tertiary));
    color: var(--accent);
  }

  .dag-body {
    display: flex;
    flex: 1;
    min-height: 0;
  }

  .dag-scroll-container {
    flex: 1;
    overflow-y: auto;
    overflow-x: auto;
    min-height: 200px;
    max-height: 500px;
  }

  .dag-scroll-content {
    position: relative;
    min-width: fit-content;
  }

  .dag-visible-window {
    position: relative;
    display: flex;
  }

  .dag-graph-svg {
    flex-shrink: 0;
  }

  .dag-labels {
    position: absolute;
    top: 0;
    right: 0;
    display: flex;
    flex-direction: column;
  }

  .dag-row {
    display: flex;
    align-items: center;
    white-space: nowrap;
    transition: background-color 0.1s;
  }

  .dag-row:hover {
    background-color: var(--bg-hover);
  }

  .dag-row-btn {
    display: flex;
    align-items: center;
    gap: 6px;
    flex: 1;
    padding: 0 12px 0 0;
    background: transparent;
    border: none;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: 1em;
    cursor: pointer;
    text-align: left;
    white-space: nowrap;
    height: 100%;
    overflow: hidden;
  }

  .dag-row.selected {
    background-color: color-mix(in srgb, var(--accent) 10%, var(--bg-secondary));
  }

  .dag-row.in-range {
    background-color: color-mix(in srgb, var(--accent) 6%, var(--bg-secondary));
  }

  .dag-row.dimmed {
    opacity: 0.35;
  }

  .dag-hash {
    color: var(--intent-warning);
    flex-shrink: 0;
    width: 7ch;
  }

  .dag-refs {
    display: inline-flex;
    gap: 3px;
    flex-shrink: 0;
  }

  .dag-ref {
    font-size: 0.8em;
    padding: 0 4px;
    border-radius: 3px;
    font-weight: 500;
    line-height: 1.5;
  }

  .dag-ref-branch {
    background-color: color-mix(in srgb, var(--intent-success) 15%, var(--bg-tertiary));
    color: var(--intent-success);
    border: 1px solid color-mix(in srgb, var(--intent-success) 30%, transparent);
  }

  .dag-ref-tag {
    background-color: color-mix(in srgb, var(--intent-warning) 15%, var(--bg-tertiary));
    color: var(--intent-warning);
    border: 1px solid color-mix(in srgb, var(--intent-warning) 30%, transparent);
  }

  .dag-ref-remote {
    background-color: color-mix(in srgb, var(--accent) 10%, var(--bg-tertiary));
    color: var(--fg-muted);
    border: 1px solid color-mix(in srgb, var(--accent) 20%, transparent);
  }

  .dag-subject {
    flex: 1;
    overflow: hidden;
    text-overflow: ellipsis;
    color: var(--fg-primary);
  }

  .dag-meta {
    display: inline-flex;
    gap: 8px;
    flex-shrink: 0;
    margin-left: auto;
  }

  .dag-author {
    color: var(--fg-secondary);
    max-width: 12ch;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .dag-date {
    color: var(--fg-muted);
    min-width: 6ch;
    text-align: right;
  }

  .dag-collapse-btn {
    flex-shrink: 0;
    background: transparent;
    border: none;
    color: var(--fg-muted);
    font-size: 0.7em;
    cursor: pointer;
    padding: 0 2px;
    line-height: 1;
  }

  .dag-collapse-btn:hover {
    color: var(--fg-primary);
  }

  .dag-node {
    cursor: pointer;
  }

  /* Detail panel */
  .dag-detail-panel {
    width: 280px;
    flex-shrink: 0;
    border-left: 1px solid var(--border-color);
    overflow-y: auto;
    max-height: 500px;
  }

  .dag-detail-loading {
    padding: 12px;
    text-align: center;
    color: var(--fg-muted);
    font-style: italic;
  }

  .dag-detail-content {
    padding: 8px 12px;
  }

  .dag-detail-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    margin-bottom: 6px;
  }

  .dag-detail-hash {
    font-weight: 600;
    color: var(--intent-warning);
  }

  .dag-detail-close {
    background: transparent;
    border: none;
    color: var(--fg-muted);
    cursor: pointer;
    font-size: 1.2em;
    padding: 0 4px;
    line-height: 1;
  }

  .dag-detail-close:hover {
    color: var(--fg-primary);
  }

  .dag-detail-subject {
    font-weight: 500;
    color: var(--fg-primary);
    margin-bottom: 6px;
    word-break: break-word;
  }

  .dag-detail-meta {
    display: flex;
    flex-wrap: wrap;
    gap: 4px;
    font-size: 0.9em;
    color: var(--fg-secondary);
    margin-bottom: 8px;
  }

  .dag-detail-email {
    color: var(--fg-muted);
  }

  .dag-detail-date {
    color: var(--fg-muted);
  }

  .dag-detail-body {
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

  .dag-detail-stat {
    font-size: 0.85em;
    color: var(--fg-muted);
    margin-bottom: 8px;
  }

  .dag-detail-files {
    border-top: 1px solid var(--border-color);
    padding-top: 6px;
  }

  .dag-detail-files-title {
    font-weight: 500;
    color: var(--fg-secondary);
    margin-bottom: 4px;
    font-size: 0.9em;
  }

  .dag-detail-file {
    display: flex;
    gap: 6px;
    padding: 1px 0;
    font-size: 0.9em;
  }

  .dag-detail-file-state {
    flex-shrink: 0;
    width: 1.5em;
    text-align: center;
    font-weight: 600;
    color: var(--fg-muted);
  }

  .dag-detail-file-path {
    color: var(--fg-secondary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  /* Range summary footer */
  .dag-range-summary {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 4px 12px;
    border-top: 1px solid var(--border-color);
    background-color: var(--bg-tertiary);
    font-size: 0.85em;
  }

  .dag-range-count {
    font-weight: 500;
    color: var(--fg-primary);
  }

  .dag-range-authors {
    color: var(--fg-muted);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
</style>
