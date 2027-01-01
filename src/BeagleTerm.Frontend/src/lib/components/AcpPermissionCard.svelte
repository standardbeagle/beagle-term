<script lang="ts">
  /** What an `/acp` agent asks leave for, with the answers the agent offers. Its questions are AcpQuestionCard's. */
  import type { AcpPermissionPrompt } from '$lib/stores/acp-chat-state.svelte';
  import type { AcpPrompts } from '$lib/stores/acp-prompts.svelte';
  import { notDeliveredWord } from '$lib/stores/given-list.svelte';

  import { showControls } from '$lib/utils/control-marks';
  import { changeBetween } from '$lib/utils/proposed-change';
  import ProposedChange from './ai/ProposedChange.svelte';

  interface Props {
    asked: AcpPermissionPrompt;
    prompts: AcpPrompts;
    /** The subagent that asks, when it is not the chat's own agent. */
    askedBy?: string | null;
    /** Tells the agent something, as a message of the user's. */
    onTell?: (message: string) => void;
  }
  let { asked, prompts, askedBy = null, onTell }: Props = $props();

  const says = (kind: string | undefined) => (kind?.startsWith('reject') ? 'deny' : kind === 'allow_always' ? 'always' : 'allow');
  const refusal = $derived(asked.options.find((o) => o.kind === 'reject_once') ?? asked.options.find((o) => o.kind?.startsWith('reject')));
  const agentsAlways = $derived(asked.options.filter((o) => o.kind === 'allow_always'));

  let explaining = $state(false);
  let reason = $state('');

  /** ACP's answer has no room for a reason: it follows the no, as a message. */
  function denyWithReason() {
    const why = reason.trim();
    if (!refusal || !why) return;
    // Read first: once it is answered, the next request is asked about.
    const message = `I denied “${asked.title.slice(0, 200)}”: ${why}`;
    if (prompts.respondPermission(refusal.optionId)) onTell?.(message);
  }
  const focus = (el: HTMLElement) => el.focus();
</script>

<div class="acp-permission-card">
  {#if askedBy}<div class="by" data-testid="acp-permission-asked-by">Asked by a subagent: <strong>{showControls(askedBy)}</strong></div>{/if}
  <div class="acp-permission-title">{showControls((asked.review?.reason ? asked.review.subject : null) ?? asked.title)}</div>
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
  {#if asked.review?.reason}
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
  {#if asked.review?.canRemember || agentsAlways.length}
    <dl class="scopes" data-testid="acp-permission-scope">
      {#if asked.review?.canRemember}
        <div><dt>Always allow in this project:</dt> <dd>BeagleTerm answers for you from now on, in this project only, and only for exactly
          {#if asked.review.subject}<code>{showControls(asked.review.subject)}</code>{:else}this{/if}. Take it back in Settings › Shell.</dd></div>
      {/if}
      {#each agentsAlways as opt (opt.optionId)}
        <div><dt>{showControls(opt.name ?? opt.optionId)}:</dt> <dd>the agent's own, and the agent decides what it covers.</dd></div>
      {/each}
    </dl>
  {/if}
  {#if explaining}
    <textarea class="reason" rows="2" bind:value={reason} use:focus data-testid="acp-deny-reason-text" aria-label="Why not, or what should the agent do instead?"
      placeholder="Why not, or what should the agent do instead? It is sent as a message after the denial."></textarea>
  {/if}
  <div class="acp-permission-options">
    {#each asked.options as opt (opt.optionId)}
      <button type="button" class="acp-option-btn {says(opt.kind)}" onclick={() => prompts.respondPermission(opt.optionId)}>
        {showControls(opt.name ?? opt.optionId)}
      </button>
    {/each}
    {#if refusal && onTell}
      {#if explaining}
        <button type="button" class="acp-option-btn deny" data-testid="acp-deny-with-reason" disabled={!reason.trim()} onclick={denyWithReason}>Deny with this reason</button>
      {:else}
        <button type="button" class="acp-option-btn deny" data-testid="acp-deny-explain" data-answers-nothing onclick={() => (explaining = true)}>Deny with a reason…</button>
      {/if}
    {/if}
    {#if asked.review?.canRemember}
      <button type="button" class="acp-option-btn always" data-testid="acp-review-always" disabled={prompts.remembering}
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
  .acp-option-btn.always, .acp-option-btn.deny { background-color: transparent; box-shadow: inset 0 0 0 1px currentColor; }
  .acp-option-btn.always { color: var(--tx-done); }
  .acp-option-btn.deny { color: var(--tx-error); }
  .acp-option-btn:disabled { opacity: 0.5; cursor: default; }
  .by { font-size: 0.85em; overflow-wrap: anywhere; }
  .scopes { margin: 0; font-size: 0.8em; color: var(--fg-secondary); overflow-wrap: anywhere; }
  .scopes dt { display: inline; font-weight: 600; }
  .scopes dd { display: inline; margin: 0; }
  .scopes code { white-space: pre-wrap; }
  .reason { box-sizing: border-box; width: 100%; max-height: 200px; resize: vertical; font: inherit; font-size: 0.85em; }
  .acp-option-btn.cancel,
  .acp-option-btn.dismiss { background-color: var(--bg-tertiary); color: var(--fg-secondary); }
  .acp-review-reason { font-size: 0.85em; padding: 0.35rem 0.5rem; border-left: 3px solid var(--border-color); background: var(--bg-tertiary); }
  .acp-review-reason.risky { border-left-color: var(--intent-warning); }
  .acp-permission-failure { font-size: 0.8em; color: var(--tx-error); }
  :global(.acp-option-btn:hover) { filter: brightness(1.1); }
</style>
