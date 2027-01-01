<!-- The bar's lines above the prompt: the last command failed, and the question before a program starts after that. -->
<script lang="ts">
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';
  import type { LastCommand } from './last-command.svelte';

  let { last, onCleared }: { last: LastCommand; onCleared: () => void } = $props();
  const clearErrorKey = keybindingsStore.getKeysForAction('command:clear-error');
</script>

{#if last.lastFailure}
  <!-- Not colour alone: an icon with a spoken label, and words saying what failed (and for a cd, where the shell is). -->
  <div class="failed-row">
  <button type="button" class="failed-line" data-testid="command-failed" data-failure-kind={last.lastFailure.kind}
    title={last.lastFailure.kind === 'folder-change' ? last.lastFailure.cwd : 'Show the failed command'}
    onclick={last.showFailedBlock}>
    <svg class="failed-icon" role="img" aria-label="Warning" viewBox="0 0 16 16" width="14" height="14">
      <path d="M8 1.5 15 14.5H1z" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linejoin="round" />
      <path d="M8 6v4" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
      <circle cx="8" cy="12.25" r="0.9" fill="currentColor" />
    </svg>
    <span class="failed-text" role="status">{last.lastFailureText}</span>
  </button>
  <button type="button" class="failed-clear" data-testid="command-failed-clear" aria-label="Clear this error" aria-keyshortcuts="Escape"
    title={`Clear this error (${clearErrorKey}). The command and its output stay.`}
    onmousedown={(e) => e.preventDefault()}
    onclick={() => { last.clearFailure(); onCleared(); }}>
    <svg viewBox="0 0 10 10" width="10" height="10" aria-hidden="true"><path d="M2 2l6 6M8 2l-6 6" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" /></svg>
  </button>
  </div>
{/if}
{#if last.launchConfirm}
  <!-- The daemon's question before a program starts right after a failed folder change (LaunchAfterFailedCd). -->
  <div class="launch-confirm" role="alertdialog" aria-labelledby="launch-confirm-text" data-testid="launch-confirm"
    data-execution-id={last.launchConfirm.executionId}>
    <span class="launch-confirm-text" id="launch-confirm-text" title={last.launchConfirm.cwd}>{last.launchConfirmWords}</span>
    <button type="button" class="launch-confirm-start" data-testid="launch-confirm-start"
      title="Start it here (Enter)" onclick={last.startLaunch}>Start here</button>
    <button type="button" class="launch-confirm-cancel" data-testid="launch-confirm-cancel"
      title="Do not start it (Esc)" onclick={last.cancelLaunch}
      onkeydown={(e) => { if (e.key === 'Escape') { e.preventDefault(); last.cancelLaunch(); } }}>Cancel</button>
  </div>
{/if}

<style>
  .failed-row { flex-basis: 100%; display: flex; align-items: center; gap: 6px; min-width: 0; }
  .failed-clear {
    flex: none;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 22px;
    height: 22px;
    margin: -2px 0;
    padding: 0;
    border: 0;
    border-radius: 4px;
    background: none;
    color: var(--fg-secondary);
    cursor: pointer;
  }
  .failed-clear:hover { background: var(--bg-hover); color: var(--text-primary); }
  .failed-clear:focus-visible { outline: 1px solid var(--intent-warning); outline-offset: 0; }
  @media (pointer: coarse) { .failed-clear { width: 44px; height: 44px; margin: -6px 0; } }
  :global([data-input-mode='touch']) .failed-clear { width: 44px; height: 44px; margin: -6px 0; }
  .failed-line {
    flex: 0 1 auto;
    margin-right: auto;
    display: flex;
    align-items: center;
    gap: 6px;
    min-width: 0;
    padding: 0;
    border: 0;
    background: none;
    color: var(--text-primary);
    font: inherit;
    font-size: 0.85em;
    line-height: 1.4;
    text-align: left;
    cursor: pointer;
  }
  .failed-line:hover .failed-text { text-decoration: underline; }
  .failed-line:focus-visible { outline: 1px solid var(--intent-warning); outline-offset: 2px; }
  .failed-icon { flex-shrink: 0; color: var(--intent-warning); }
  /* The launch question sits on its own line above the prompt, like the failed line, with Start as the default. */
  .launch-confirm {
    flex-basis: 100%;
    display: flex;
    align-items: center;
    gap: 8px;
    min-width: 0;
    font-size: 0.85em;
    line-height: 1.4;
    color: var(--text-primary);
  }
  .launch-confirm-text {
    flex: 1 1 auto;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-weight: 600;
  }
  .launch-confirm button {
    flex-shrink: 0;
    padding: 1px 10px;
    border-radius: 4px;
    border: 1px solid var(--border-strong);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    cursor: pointer;
  }
  /* Very narrow: the question has a line of its own above its buttons, which go under each other when they must. */
  :global(.stacked-twice) .launch-confirm { flex-wrap: wrap; }
  :global(.stacked-twice) .launch-confirm-text { flex-basis: 100%; }
  .launch-confirm button:hover { background: var(--surface-hover); }
  .launch-confirm button:focus-visible { outline: 1px solid var(--border-focus); outline-offset: 1px; }
  .launch-confirm .launch-confirm-start {
    border-color: var(--intent-warning);
    font-weight: 600;
  }
  .failed-text {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-weight: 600;
  }
</style>
