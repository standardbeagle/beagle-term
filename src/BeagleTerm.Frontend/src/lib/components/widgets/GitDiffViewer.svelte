<script lang="ts">
  import { getDiffLineClass, type DiffHunk } from './git-status';

  interface Props {
    selectedFile: { path: string; zone: 'staged' | 'unstaged' | 'untracked' } | null;
    diffLoading: boolean;
    diffHunks: DiffHunk[];
    diffContent: string;
    onToggleHunkSelection: (index: number) => void;
    onStageHunk: (hunk: DiffHunk) => void;
  }

  let {
    selectedFile,
    diffLoading,
    diffHunks,
    diffContent,
    onToggleHunkSelection,
    onStageHunk,
  }: Props = $props();
</script>

{#if selectedFile && selectedFile.zone !== 'untracked'}
  <div class="diff-panel">
    <div class="diff-header">
      <span class="diff-file-path">{selectedFile.path}</span>
      <span class="diff-zone-label">{selectedFile.zone === 'staged' ? 'staged' : 'working tree'}</span>
    </div>
    {#if diffLoading}
      <div class="diff-loading">Loading diff...</div>
    {:else if diffHunks.length > 0}
      <div class="diff-content">
        {#each diffHunks as hunk, i}
          <div class="diff-hunk">
            <div class="hunk-header">
              <label class="hunk-checkbox">
                <input
                  type="checkbox"
                  checked={hunk.selected}
                  onchange={() => onToggleHunkSelection(i)}
                />
                <span class="hunk-range">{hunk.header}</span>
              </label>
              {#if selectedFile.zone === 'unstaged' && hunk.selected}
                <button type="button" class="hunk-stage-btn" onclick={() => onStageHunk(hunk)} title="Stage this hunk">
                  Stage hunk
                </button>
              {/if}
            </div>
            <pre class="hunk-lines">{#each hunk.lines as line}<span class={getDiffLineClass(line)}>{line}</span>{'\n'}{/each}</pre>
          </div>
        {/each}
      </div>
    {:else if diffContent === ''}
      <div class="diff-empty">No diff available</div>
    {/if}
  </div>
{/if}

<style>
  .diff-panel {
    border-top: 1px solid var(--border-color);
    max-height: 300px;
    overflow-y: auto;
  }

  .diff-header {
    display: flex;
    justify-content: space-between;
    align-items: center;
    padding: 6px 12px;
    background-color: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
    position: sticky;
    top: 0;
  }

  .diff-file-path {
    font-weight: 500;
    color: var(--fg-primary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .diff-zone-label {
    font-size: 0.8em;
    color: var(--fg-muted);
    flex-shrink: 0;
    margin-left: 8px;
  }

  .diff-loading,
  .diff-empty {
    padding: 12px;
    text-align: center;
    color: var(--fg-muted);
    font-style: italic;
  }

  .diff-content {
    font-family: var(--font-mono);
    font-size: 0.9em;
  }

  .diff-hunk {
    border-bottom: 1px solid var(--border-color);
  }

  .diff-hunk:last-child {
    border-bottom: none;
  }

  .hunk-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 4px 12px;
    background-color: color-mix(in srgb, var(--accent) 8%, var(--bg-secondary));
    border-bottom: 1px solid var(--border-color);
  }

  .hunk-checkbox {
    display: flex;
    align-items: center;
    gap: 6px;
    cursor: pointer;
    overflow: hidden;
  }

  .hunk-checkbox input[type="checkbox"] {
    cursor: pointer;
    accent-color: var(--accent);
  }

  .hunk-range {
    font-size: 0.85em;
    color: var(--accent);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .hunk-stage-btn {
    flex-shrink: 0;
    padding: 2px 8px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.8em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.1s;
  }

  .hunk-stage-btn:hover {
    background-color: color-mix(in srgb, var(--intent-success) 15%, var(--bg-tertiary));
    border-color: var(--intent-success);
    color: var(--intent-success);
  }

  .hunk-lines {
    margin: 0;
    padding: 0 12px;
    white-space: pre-wrap;
    word-break: break-word;
    line-height: 1.4;
  }

  :global(.diff-add) {
    background-color: var(--diff-added-bg);
    color: var(--fg-primary);
  }

  :global(.diff-del) {
    background-color: var(--diff-removed-bg);
    color: var(--fg-primary);
  }

  :global(.diff-ctx) {
    color: var(--fg-secondary);
  }
</style>
