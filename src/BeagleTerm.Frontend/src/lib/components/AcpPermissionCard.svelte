<script lang="ts">
  /** What an `/acp` agent asks leave for, with the answers the agent offers. Its questions are AcpQuestionCard's. */
  import type { AcpPermissionPrompt } from '$lib/stores/acp-chat-state.svelte';
  import type { AcpPrompts } from '$lib/stores/acp-prompts.svelte';
  import { notDeliveredWord } from '$lib/stores/given-list.svelte';

  import { showControls } from '$lib/utils/control-marks';
  import { changeBetween } from '$lib/utils/proposed-change';
  import ProposedChange from './ai/ProposedChange.svelte';

  let { asked, prompts }: { asked: AcpPermissionPrompt; prompts: AcpPrompts } = $props();
</script>

<div class="acp-permission-card">
  <div class="acp-permission-title">{showControls(asked.review?.subject ?? asked.title)}</div>
  {#if asked.changes}
    <div class="acp-permission-changes" data-testid="acp-permission-changes">
      {#each asked.changes as { path, before, after }, i (i)}
        <div class="path">{showControls(path)}</div>
        <!-- ACP does not say whether these are the whole file, so they get no line numbers. -->
        <ProposedChange change={changeBetween(before, after, before === null ? 'New file' : '', false)} />
      {:else}
        <p class="none">The agent did not send what it would change.</p>
      {/each}
    </div>
  {/if}
  {#if asked.review}
    <div class="acp-review-reason" class:risky={asked.review.risky} data-testid="acp-review-reason">
      BeagleTerm asks because: <strong>{asked.review.reason}</strong>
    </div>
  {/if}
  {#if asked.failure}
    <!-- The last answer did not land. Answer again, or Dismiss to drop the card locally. -->
    <div class="acp-permission-failure" role="alert" data-testid="acp-permission-failure">
      {notDeliveredWord(asked.failure)}
    </div>
  {/if}
  <div class="acp-permission-options">
    {#each asked.options as opt (opt.optionId)}
      <button type="button" class="acp-option-btn" onclick={() => prompts.respondPermission(opt.optionId)}>
        {opt.name ?? opt.optionId}
      </button>
    {/each}
    {#if asked.review?.canRemember}
      <button type="button" class="acp-option-btn" data-testid="acp-review-always" disabled={prompts.remembering}
        title="Allow exactly this, in this project, without asking again"
        onclick={() => void prompts.remember(asked.requestId, 'allow')}>Always allow in this project</button>
    {/if}
    <button type="button" class="acp-option-btn cancel" onclick={() => prompts.respondPermission(null)}>
      Cancel
    </button>
    {#if asked.failure}
      <button
        type="button"
        class="acp-option-btn dismiss"
        data-testid="acp-permission-dismiss"
        title="Close this prompt without answering"
        onclick={prompts.dismissPermission}
      >Dismiss</button>
    {/if}
  </div>
</div>

<style>
  .acp-permission-card { display: flex; flex-direction: column; gap: var(--spacing-sm); width: 100%; }
  /* A terminal's question names its folder and variables on lines of their own, and all of it is readable. */
  .acp-permission-title { font-size: 0.85em; color: var(--fg-secondary); white-space: pre-wrap; overflow-wrap: anywhere; max-height: 40vh; overflow-y: auto; }
  .acp-permission-changes { max-height: 40vh; overflow-y: auto; font-size: 0.9em; }
  .path { font-family: var(--font-mono); overflow-wrap: anywhere; }
  .none { margin: 0; color: var(--fg-secondary); }
  .acp-permission-options { display: flex; flex-wrap: wrap; gap: var(--spacing-sm); }
  /* The chat's own row under the messages has one of these buttons too (AcpChat). */
  :global(.acp-option-btn) {
    padding: 6px 14px;
    background-color: var(--intent-success, var(--accent-green));
    border: none;
    border-radius: 4px;
    color: var(--bg-primary);
    font-size: 0.85em;
    font-weight: 500;
    cursor: pointer;
  }
  .acp-option-btn.cancel,
  .acp-option-btn.dismiss { background-color: var(--bg-tertiary); color: var(--fg-secondary); }
  .acp-review-reason { font-size: 0.85em; padding: 0.35rem 0.5rem; border-left: 3px solid var(--border-color); background: var(--bg-tertiary); }
  .acp-review-reason.risky { border-left-color: var(--intent-warning); }
  .acp-permission-failure { font-size: 0.8em; color: var(--intent-error); }
  :global(.acp-option-btn:hover) { filter: brightness(1.1); }
</style>
