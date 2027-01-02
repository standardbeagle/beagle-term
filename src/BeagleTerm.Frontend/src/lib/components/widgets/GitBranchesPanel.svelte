<script lang="ts">
  /** The Branches tab of a git status panel: its branches, what can be done with one, and a form for a new one. */
  import type { createGitBranches } from './git-branches.svelte';

  interface Props {
    branches: ReturnType<typeof createGitBranches>;
    connected: boolean;
    /** A repository operation is running. */
    operating: boolean;
    /** The act that waits for its second press (git-ops.ts ConfirmGate). */
    armed: string | null;
    /** Open another panel on the same repository. */
    onSpawn?: (kind: string, args: Record<string, string> | null) => void;
    onMerge: (name: string) => void;
    onRebase: (name: string) => void;
    onOpenForm: () => void;
    onCreate: () => Promise<void>;
  }

  let { branches, connected, operating, armed, onSpawn, onMerge, onRebase, onOpenForm, onCreate }: Props = $props();
</script>

<div class="panel branches-panel">
  <div class="panel-toolbar">
    <button type="button" class="toolbar-btn" onclick={branches.refresh} disabled={branches.loading || !connected}>
      &#x21BB; Refresh
    </button>
    <label class="toolbar-toggle">
      <input
        type="checkbox"
        bind:checked={branches.showRemote}
        onchange={() => branches.refresh()}
      />
      Remote
    </label>
    <button type="button" class="toolbar-btn" onclick={() => (branches.formOpen ? (branches.formOpen = false) : onOpenForm())} disabled={!connected}>
      + New branch
    </button>
  </div>
  {#if branches.formOpen}
    <form class="branch-form" onsubmit={(e) => { e.preventDefault(); void onCreate(); }}>
      <input type="text" bind:this={branches.nameInput} bind:value={branches.newName} placeholder="Branch name"
        aria-label="New branch name" aria-invalid={!!branches.newProblem} disabled={operating}
        onkeydown={(e) => { if (e.key === 'Escape') branches.formOpen = false; }} />
      <input type="text" bind:value={branches.newBase} placeholder="from HEAD" aria-label="Start point" disabled={operating} />
      <button type="submit" class="toolbar-btn" disabled={operating || !branches.newName.trim() || !!branches.newProblem}>Create</button>
    </form>
    {#if branches.newProblem}<div class="field-problem">{branches.newProblem}</div>{/if}
  {/if}
  {#if branches.loading}
    <div class="panel-loading">Loading branches...</div>
  {:else}
    {#if branches.local.length > 0}
      <div class="branch-section">
        <div class="branch-section-label">Local</div>
        {#each branches.local as b}
          <div class="branch-row" class:current={b.isCurrent}>
            <span class="branch-indicator">{b.isCurrent ? '*' : ' '}</span>
            <span class="branch-row-name">{b.name}</span>
            {#if b.trackingBranch}
              <span class="branch-tracking">{b.trackingBranch}</span>
            {/if}
            {#if b.ahead > 0}
              <span class="sync-badge ahead small">&uarr;{b.ahead}</span>
            {/if}
            {#if b.behind > 0}
              <span class="sync-badge behind small">&darr;{b.behind}</span>
            {/if}
            {#if b.lastCommitSubject}
              <span class="branch-commit-subject" title={b.lastCommitSubject}>{b.lastCommitSubject}</span>
            {/if}
            {#if !b.isCurrent}
              {@render branchActions(b.name)}
            {/if}
          </div>
        {/each}
      </div>
    {/if}
    {#if branches.showRemote && branches.remote.length > 0}
      <div class="branch-section">
        <div class="branch-section-label">Remote</div>
        {#each branches.remote as b}
          <div class="branch-row remote">
            <span class="branch-indicator">&nbsp;</span>
            <span class="branch-row-name">{b.name}</span>
            {#if b.lastCommitSubject}
              <span class="branch-commit-subject" title={b.lastCommitSubject}>{b.lastCommitSubject}</span>
            {/if}
            {@render branchActions(b.name)}
          </div>
        {/each}
      </div>
    {/if}
  {/if}
</div>

{#snippet branchActions(name: string)}
  <span class="branch-actions">
    {#if onSpawn}
      <button type="button" class="row-btn" disabled={!connected} onclick={() => onSpawn('gitHistory', { onto: name })}
        title="See what a rebase onto {name} would do, without changing anything">
        Preview rebase
      </button>
    {/if}
    <button type="button" class="row-btn" disabled={!connected || operating} onclick={() => onMerge(name)}
      title="Merge {name} into the current branch">
      {armed === `merge:${name}` ? 'Confirm merge' : 'Merge'}
    </button>
    <button type="button" class="row-btn" disabled={!connected || operating} onclick={() => onRebase(name)}
      title="Rebase the current branch onto {name}">
      {armed === `rebase:${name}` ? 'Confirm rebase' : 'Rebase onto'}
    </button>
  </span>
{/snippet}

<style>
  .branch-form {
    display: flex;
    gap: 6px;
    align-items: center;
    padding: 4px 0;
  }
  .branch-form input[type='text'] {
    flex: 1 1 auto;
    min-width: 0;
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    font: inherit;
    font-size: calc(11 * var(--px));
    padding: 2px 6px;
  }
  .branch-form input[aria-invalid='true'] {
    border-color: var(--accent-red, #d66);
  }
  .field-problem {
    color: var(--accent-red, #d66);
    font-size: calc(11 * var(--px));
  }
  .branch-actions {
    display: inline-flex;
    gap: 4px;
    margin-left: auto;
    flex: 0 0 auto;
  }
  /* Faded, never visibility: hidden: a hidden button cannot take focus, so no key could reach it. */
  .branch-actions {
    opacity: 0;
  }
  .branch-row:hover .branch-actions,
  .branch-row:focus-within .branch-actions {
    opacity: 1;
  }
  @media (hover: none) {
    .branch-actions {
      opacity: 1;
    }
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

  .sync-badge {
    font-size: 0.75em;
    padding: 1px 5px;
    border-radius: 3px;
    font-weight: 500;
    white-space: nowrap;
    flex-shrink: 0;
  }

  .sync-badge.ahead {
    background-color: color-mix(in srgb, var(--intent-success) 15%, var(--bg-tertiary));
    color: var(--intent-success);
  }

  .sync-badge.behind {
    background-color: color-mix(in srgb, var(--intent-error) 15%, var(--bg-tertiary));
    color: var(--intent-error);
  }

  .sync-badge.small {
    font-size: 0.7em;
    padding: 0 4px;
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

  .toolbar-toggle {
    display: flex;
    align-items: center;
    gap: 4px;
    font-size: 0.85em;
    color: var(--fg-muted);
    cursor: pointer;
    margin-left: auto;
  }

  .toolbar-toggle input {
    accent-color: var(--accent);
    cursor: pointer;
  }

  .panel-loading {
    padding: 16px;
    text-align: center;
    color: var(--fg-muted);
    font-style: italic;
  }

  /* -- Branches panel ------------------------- */
  .branch-section {
    padding-bottom: 4px;
  }

  .branch-section + .branch-section {
    border-top: 1px solid var(--border-color);
  }

  .branch-section-label {
    padding: 4px 12px 2px;
    font-size: 0.8em;
    font-weight: 600;
    color: var(--fg-muted);
    text-transform: uppercase;
    letter-spacing: 0.05em;
  }

  .branch-row {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 4px 12px;
    transition: background-color 0.1s;
    overflow: hidden;
  }

  .branch-row:hover {
    background-color: var(--bg-hover);
  }

  .branch-row.current {
    background-color: color-mix(in srgb, var(--accent) 6%, var(--bg-secondary));
  }

  .branch-indicator {
    width: 1em;
    text-align: center;
    color: var(--intent-success);
    font-weight: 600;
    flex-shrink: 0;
  }

  .branch-row-name {
    font-weight: 500;
    color: var(--fg-primary);
    white-space: nowrap;
    flex-shrink: 0;
  }

  .branch-row.remote .branch-row-name {
    color: var(--fg-secondary);
  }

  .branch-tracking {
    font-size: 0.85em;
    color: var(--fg-muted);
    white-space: nowrap;
    flex-shrink: 0;
  }

  .branch-commit-subject {
    font-size: 0.85em;
    color: var(--fg-muted);
    margin-left: auto;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    min-width: 0;
  }
</style>
