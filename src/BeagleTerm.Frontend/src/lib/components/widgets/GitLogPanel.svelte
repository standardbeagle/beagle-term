<script lang="ts">
  /** The Log tab of a git status panel: the last commits, and what the unfolded one holds. */
  import When from '$lib/components/When.svelte';
  import { formatRelativeTime } from './git-status';
  import type { createGitLog } from './git-log.svelte';

  interface Props {
    log: ReturnType<typeof createGitLog>;
    connected: boolean;
    /** A repository operation is running. */
    operating: boolean;
    /** The act that waits for its second press (git-ops.ts ConfirmGate). */
    armed: string | null;
    onCherryPick: (hash: string, shortHash: string) => void;
    onTag: (hash: string) => void;
    onBranchHere: (hash: string) => void;
  }

  let { log, connected, operating, armed, onCherryPick, onTag, onBranchHere }: Props = $props();
</script>

<div class="panel log-panel">
  <div class="panel-toolbar">
    <button type="button" class="toolbar-btn" onclick={log.refresh} disabled={log.loading || !connected}>
      &#x21BB; Refresh
    </button>
  </div>
  {#if log.loading}
    <div class="panel-loading">Loading log...</div>
  {:else if log.entries.length === 0}
    <div class="panel-empty">No commits found</div>
  {:else}
    <div class="log-list">
      {#each log.entries as commit}
        {@const isExpanded = log.expanded === commit.hash}
        {@const detail = log.details.get(commit.hash)}
        {@const isLoading = log.detailLoading === commit.hash}
        <div class="log-entry" class:expanded={isExpanded}>
          <button type="button" class="log-entry-clickable" onclick={() => log.toggle(commit.hash)}>
            <div class="log-entry-header">
              <span class="log-expand-icon">{isExpanded ? '▾' : '▸'}</span>
              <span class="log-hash">{commit.shortHash}</span>
              <span class="log-date"><When at={commit.authorDate}>{formatRelativeTime(commit.authorDate)}</When></span>
            </div>
            <div class="log-subject">{commit.subject}</div>
            <div class="log-author">{commit.author}</div>
          </button>
          {#if isExpanded}
            <div class="log-detail">
              {#if isLoading}
                <div class="log-detail-loading">Loading...</div>
              {:else if detail}
                {#if detail.body}
                  <pre class="log-body">{detail.body}</pre>
                {/if}
                <div class="log-stats-summary">
                  <span class="log-stat-files">{detail.filesChanged} file{detail.filesChanged !== 1 ? 's' : ''}</span>
                  {#if detail.totalInsertions > 0}
                    <span class="log-stat-add">+{detail.totalInsertions}</span>
                  {/if}
                  {#if detail.totalDeletions > 0}
                    <span class="log-stat-del">-{detail.totalDeletions}</span>
                  {/if}
                </div>
                {#if detail.files.length > 0}
                  <div class="log-file-list">
                    {#each detail.files as file}
                      <div class="log-file-row">
                        <span class="log-file-path">{file.path}</span>
                        <span class="log-file-stats">
                          {#if file.isBinary}
                            <span class="log-stat-binary">binary</span>
                          {:else}
                            {#if file.insertions > 0}<span class="log-stat-add">+{file.insertions}</span>{/if}
                            {#if file.deletions > 0}<span class="log-stat-del">-{file.deletions}</span>{/if}
                          {/if}
                        </span>
                      </div>
                    {/each}
                  </div>
                {/if}
                <div class="log-actions">
                  <button type="button" class="row-btn" disabled={!connected || operating}
                    onclick={() => onCherryPick(commit.hash, commit.shortHash)}
                    title="Apply this commit on top of the current branch">
                    {armed === `pick:${commit.hash}` ? 'Confirm cherry-pick' : 'Cherry-pick'}
                  </button>
                  <button type="button" class="row-btn" disabled={!connected} onclick={() => onTag(commit.hash)}>Tag…</button>
                  <button type="button" class="row-btn" disabled={!connected} onclick={() => onBranchHere(commit.hash)}>Branch here…</button>
                </div>
                {#if detail.tags.length > 0 || detail.branches.length > 0}
                  <div class="log-refs">
                    {#each detail.tags as tag}
                      <span class="log-ref-tag">{tag}</span>
                    {/each}
                    {#each detail.branches as br}
                      <span class="log-ref-branch">{br}</span>
                    {/each}
                  </div>
                {/if}
              {/if}
            </div>
          {/if}
        </div>
      {/each}
    </div>
  {/if}
</div>

<style>
  .log-actions {
    display: inline-flex;
    gap: 4px;
    margin-left: auto;
    flex: 0 0 auto;
  }
  .log-actions {
    margin: 4px 0;
  }
  .row-btn {
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    font-size: calc(10 * var(--px));
    padding: 0 6px;
    cursor: pointer;
  }
  .row-btn:disabled {
    opacity: 0.5;
    cursor: default;
  }

  @keyframes fadeIn {
    from { opacity: 0; }
    to { opacity: 1; }
  }

  /* -- Panels --------------------------------- */
  .panel {
    max-height: 420px;
    overflow-y: auto;
  }

  .panel-toolbar {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 12px;
    border-bottom: 1px solid var(--border-color);
    background-color: var(--bg-tertiary);
  }

  .toolbar-btn {
    padding: 2px 8px;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-family: var(--font-mono);
    font-size: 0.85em;
    cursor: pointer;
    transition: all 0.1s;
  }

  .toolbar-btn:hover:not(:disabled) {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  .toolbar-btn:disabled {
    opacity: 0.5;
  }

  .panel-loading,
  .panel-empty {
    padding: 16px;
    text-align: center;
    color: var(--fg-muted);
    font-style: italic;
  }

  /* -- Log panel ------------------------------ */
  .log-list {
    padding: 0;
  }

  .log-entry {
    border-bottom: 1px solid var(--border-color);
    transition: background-color 0.1s;
  }

  .log-entry:last-child {
    border-bottom: none;
  }

  .log-entry.expanded {
    background-color: color-mix(in srgb, var(--accent) 4%, var(--bg-secondary));
  }

  .log-entry-clickable {
    display: block;
    width: 100%;
    padding: 6px 12px;
    background: transparent;
    border: none;
    color: inherit;
    font-family: var(--font-mono);
    font-size: 1em;
    cursor: pointer;
    text-align: left;
    transition: background-color 0.1s;
  }

  .log-entry-clickable:hover {
    background-color: var(--bg-hover);
  }

  .log-entry-header {
    display: flex;
    align-items: center;
    gap: 8px;
  }

  .log-expand-icon {
    font-size: 0.7em;
    color: var(--fg-muted);
    width: 1em;
    text-align: center;
    flex-shrink: 0;
  }

  .log-hash {
    color: var(--accent);
    font-weight: 500;
    flex-shrink: 0;
  }

  .log-date {
    font-size: 0.85em;
    color: var(--fg-muted);
    margin-left: auto;
    flex-shrink: 0;
  }

  .log-subject {
    color: var(--fg-primary);
    margin-top: 2px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .log-author {
    font-size: 0.85em;
    color: var(--fg-muted);
    margin-top: 1px;
  }

  /* -- Expanded commit detail ----------------- */
  .log-detail {
    padding: 4px 12px 8px 28px;
    border-top: 1px solid var(--border-color);
    animation: fadeIn 0.15s ease-out;
  }

  .log-detail-loading {
    padding: 8px 0;
    color: var(--fg-muted);
    font-style: italic;
  }

  .log-body {
    margin: 4px 0 8px;
    padding: 6px 8px;
    background-color: var(--bg-primary);
    border-radius: 3px;
    font-size: 0.9em;
    color: var(--fg-secondary);
    white-space: pre-wrap;
    word-break: break-word;
    line-height: 1.4;
  }

  .log-stats-summary {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 4px 0;
    font-size: 0.85em;
    font-weight: 500;
  }

  .log-stat-files {
    color: var(--fg-secondary);
  }

  .log-stat-add {
    color: var(--diff-added);
  }

  .log-stat-del {
    color: var(--diff-removed);
  }

  .log-stat-binary {
    color: var(--fg-muted);
    font-style: italic;
  }

  .log-file-list {
    max-height: 200px;
    overflow-y: auto;
    margin: 4px 0;
  }

  .log-file-row {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    padding: 2px 4px;
    border-radius: 2px;
    font-size: 0.85em;
    transition: background-color 0.1s;
  }

  .log-file-row:hover {
    background-color: var(--bg-hover);
  }

  .log-file-path {
    color: var(--fg-primary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    min-width: 0;
  }

  .log-file-stats {
    display: flex;
    gap: 6px;
    flex-shrink: 0;
    font-size: 0.9em;
  }

  .log-refs {
    display: flex;
    flex-wrap: wrap;
    gap: 4px;
    margin-top: 6px;
  }

  .log-ref-tag {
    font-size: 0.8em;
    padding: 1px 5px;
    border-radius: 3px;
    background-color: color-mix(in srgb, var(--intent-warning) 15%, var(--bg-tertiary));
    color: var(--intent-warning);
  }

  .log-ref-branch {
    font-size: 0.8em;
    padding: 1px 5px;
    border-radius: 3px;
    background-color: color-mix(in srgb, var(--accent) 15%, var(--bg-tertiary));
    color: var(--accent);
  }
</style>
