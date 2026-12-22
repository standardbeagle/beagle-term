<script lang="ts">
  import type { FileEntry } from './git-status';

  interface Props {
    stagedFiles: FileEntry[];
    unstagedFiles: FileEntry[];
    untrackedFiles: FileEntry[];
    stagedCount: number;
    unstagedCount: number;
    untrackedCount: number;
    selectedFile: { path: string; zone: 'staged' | 'unstaged' | 'untracked' } | null;
    onSelectFile: (path: string, zone: 'staged' | 'unstaged' | 'untracked') => void;
    onStageFile: (path: string) => void;
    onUnstageFile: (path: string) => void;
    onStageAll: () => void;
    onUnstageAll: () => void;
    /** True while the hosting panel is frozen: staging must not touch the repository. */
    disabled?: boolean;
  }

  let {
    stagedFiles,
    unstagedFiles,
    untrackedFiles,
    stagedCount,
    unstagedCount,
    untrackedCount,
    selectedFile,
    onSelectFile,
    onStageFile,
    onUnstageFile,
    onStageAll,
    onUnstageAll,
    disabled = false,
  }: Props = $props();

  let stagedExpanded = $state(true);
  let unstagedExpanded = $state(true);
  let untrackedExpanded = $state(true);
</script>

<!-- Staged zone -->
<div class="zone staged-zone">
    <!-- Only the mutating controls are disabled while frozen. Selecting a file and expanding a
         zone still work, because a frozen panel is meant to stay browsable. -->
  <div class="zone-header-row">
    <button type="button" class="zone-header" onclick={() => stagedExpanded = !stagedExpanded} aria-expanded={stagedExpanded}>
      <span class="zone-chevron">{stagedExpanded ? '\u25BC' : '\u25B6'}</span>
      <span class="zone-label">Staged</span>
      <span class="zone-badge staged-badge">{stagedCount}</span>
    </button>
    {#if stagedCount > 0}
      <button type="button" class="zone-action" {disabled} onclick={() => onUnstageAll()} title="Unstage all">
        &minus; all
      </button>
    {/if}
  </div>
  {#if stagedExpanded && stagedCount > 0}
    <div class="zone-files">
      {#each stagedFiles as file}
        <div
          class="file-row"
          class:selected={selectedFile?.path === file.path && selectedFile?.zone === 'staged'}
        >
          <button type="button" class="file-name" onclick={() => onSelectFile(file.path, 'staged')}>
            <span class="file-state" title={file.state}>{file.state.charAt(0)}</span>
            <span class="file-path">{file.path}</span>
          </button>
          <button type="button" class="file-action unstage-btn" {disabled} onclick={() => onUnstageFile(file.path)} title="Unstage" aria-label="Unstage {file.path}">
            &minus;
          </button>
        </div>
      {/each}
    </div>
  {/if}
</div>

<!-- Unstaged zone -->
<div class="zone unstaged-zone">
  <div class="zone-header-row">
    <button type="button" class="zone-header" onclick={() => unstagedExpanded = !unstagedExpanded} aria-expanded={unstagedExpanded}>
      <span class="zone-chevron">{unstagedExpanded ? '\u25BC' : '\u25B6'}</span>
      <span class="zone-label">Unstaged</span>
      <span class="zone-badge unstaged-badge">{unstagedCount}</span>
    </button>
    {#if unstagedCount + untrackedCount > 0}
      <button type="button" class="zone-action" {disabled} onclick={() => onStageAll()} title="Stage all changes">
        + all
      </button>
    {/if}
  </div>
  {#if unstagedExpanded && unstagedCount > 0}
    <div class="zone-files">
      {#each unstagedFiles as file}
        <div
          class="file-row"
          class:selected={selectedFile?.path === file.path && selectedFile?.zone === 'unstaged'}
        >
          <button type="button" class="file-name" onclick={() => onSelectFile(file.path, 'unstaged')}>
            <span class="file-state" title={file.state}>{file.state.charAt(0)}</span>
            <span class="file-path">{file.path}</span>
          </button>
          <button type="button" class="file-action stage-btn" {disabled} onclick={() => onStageFile(file.path)} title="Stage" aria-label="Stage {file.path}">
            +
          </button>
        </div>
      {/each}
    </div>
  {/if}
</div>

<!-- Untracked zone -->
<div class="zone untracked-zone">
  <button type="button" class="zone-header" onclick={() => untrackedExpanded = !untrackedExpanded} aria-expanded={untrackedExpanded}>
    <span class="zone-chevron">{untrackedExpanded ? '\u25BC' : '\u25B6'}</span>
    <span class="zone-label">Untracked</span>
    <span class="zone-badge untracked-badge">{untrackedCount}</span>
  </button>
  {#if untrackedExpanded && untrackedCount > 0}
    <div class="zone-files">
      {#each untrackedFiles as file}
        <div
          class="file-row"
          class:selected={selectedFile?.path === file.path && selectedFile?.zone === 'untracked'}
        >
          <button type="button" class="file-name" onclick={() => onSelectFile(file.path, 'untracked')}>
            <span class="file-state">?</span>
            <span class="file-path">{file.path}</span>
          </button>
          <button type="button" class="file-action stage-btn" {disabled} onclick={() => onStageFile(file.path)} title="Stage" aria-label="Stage {file.path}">
            +
          </button>
        </div>
      {/each}
    </div>
  {/if}
</div>

<style>
  .zone {
    border-bottom: 1px solid var(--border-color);
  }

  .zone:last-of-type {
    border-bottom: none;
  }

  .zone-header-row {
    display: flex;
    align-items: center;
  }

  .zone-header {
    flex: 1;
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
    padding: 6px 12px;
    background: transparent;
    border: none;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: 1em;
    cursor: pointer;
    text-align: left;
    transition: background-color 0.1s;
  }

  .zone-header:hover {
    background-color: var(--bg-hover);
  }

  .zone-chevron {
    font-size: 0.7em;
    color: var(--fg-muted);
    width: 1em;
    text-align: center;
  }

  .zone-label {
    font-weight: 500;
  }

  .zone-badge {
    font-size: 0.75em;
    padding: 1px 6px;
    border-radius: 8px;
    font-weight: 500;
  }

  .zone-action {
    flex-shrink: 0;
    margin-right: 12px;
    padding: 1px 6px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-muted);
    font-size: 0.8em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.1s;
  }

  .zone-action:hover {
    color: var(--fg-primary);
    border-color: var(--fg-muted);
  }

  .staged-badge {
    background-color: color-mix(in srgb, var(--intent-success) 15%, var(--bg-tertiary));
    color: var(--intent-success);
  }

  .unstaged-badge {
    background-color: color-mix(in srgb, var(--intent-warning) 15%, var(--bg-tertiary));
    color: var(--intent-warning);
  }

  .untracked-badge {
    background-color: var(--bg-tertiary);
    color: var(--fg-muted);
  }

  .staged-zone .zone-header {
    border-left: 3px solid var(--intent-success);
  }

  .unstaged-zone .zone-header {
    border-left: 3px solid var(--intent-warning);
  }

  .untracked-zone .zone-header {
    border-left: 3px solid var(--text-subtle);
  }

  .zone-files {
    padding: 0 12px 6px 12px;
  }

  .file-row {
    display: flex;
    align-items: center;
    gap: 4px;
    padding: 2px 4px;
    border-radius: 3px;
    transition: background-color 0.1s;
  }

  .file-row:hover {
    background-color: var(--bg-hover);
  }

  .file-row.selected {
    background-color: color-mix(in srgb, var(--accent) 10%, var(--bg-secondary));
  }

  .file-name {
    display: flex;
    align-items: center;
    gap: 6px;
    flex: 1;
    background: transparent;
    border: none;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: 1em;
    cursor: pointer;
    text-align: left;
    padding: 0;
    overflow: hidden;
  }

  .file-state {
    flex-shrink: 0;
    width: 1.5em;
    text-align: center;
    font-weight: 600;
    color: var(--fg-muted);
  }

  .staged-zone .file-state {
    color: var(--intent-success);
  }

  .unstaged-zone .file-state {
    color: var(--intent-warning);
  }

  .file-path {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .file-action {
    flex-shrink: 0;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 20px;
    height: 20px;
    padding: 0;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    background: var(--bg-tertiary);
    color: var(--fg-secondary);
    font-size: 1em;
    font-weight: 600;
    cursor: pointer;
    opacity: 0;
    transition: opacity 0.1s, background-color 0.1s;
  }

  .file-row:hover .file-action {
    opacity: 1;
  }

  .stage-btn:hover {
    background-color: color-mix(in srgb, var(--intent-success) 20%, var(--bg-tertiary));
    border-color: var(--intent-success);
    color: var(--intent-success);
  }

  .unstage-btn:hover {
    background-color: color-mix(in srgb, var(--intent-error) 20%, var(--bg-tertiary));
    border-color: var(--intent-error);
    color: var(--intent-error);
  }
</style>
