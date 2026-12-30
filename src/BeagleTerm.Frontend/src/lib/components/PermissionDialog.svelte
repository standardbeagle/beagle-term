<script lang="ts">
  import { onMount } from 'svelte';
  import { keepClear } from '$lib/actions/clear-of-entry';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { placeQuestion, type QuestionPlacement } from '$lib/utils/question-placement';
  import { describeGrants, type ClaudePermissionRequest } from '$lib/utils/claude-messages';

  interface Props {
    request: ClaudePermissionRequest;
    /** The subagent that asks, when it is not the agent of the chat itself. */
    askedBy?: string;
    onApprove: () => void;
    /** Allow, and the same again for the rest of this session (shown only when the CLI suggests a rule). */
    onAlwaysAllow?: () => void;
    onDeny: () => void;
    /** Why the last answer to it was not sent; then it can also be closed without one ({@link onDismiss}). */
    failure?: string | null;
    onDismiss?: () => void;
  }

  let { request, askedBy, onApprove, onAlwaysAllow, onDeny, failure = null, onDismiss }: Props = $props();
  const grants = $derived(request.sessionGrants ? describeGrants(request.sessionGrants) : '');

  let approveRef: HTMLButtonElement;
  let rootRef: HTMLDivElement;
  // In place until the chat is known to be off screen (question-placement.ts owns the rule).
  let placement = $state<QuestionPlacement>('in-place');

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key === 'Escape') {
      if (failure && onDismiss) onDismiss();
      else onDeny();
    } else if (event.key === 'Enter') {
      onApprove();
    }
  }

  onMount(() => {
    // On screen, the chat's ring is the signal and the card waits at the bottom of the chat for the
    // user to come to it: nothing takes the keyboard. Off screen it is a dialog, and takes the
    // keyboard unless the user is typing somewhere (center-focus claimDialog). Enter anywhere in it
    // approves, so a keystroke meant for something else must never land here.
    placement = placeQuestion(rootRef.parentElement?.closest('.ai-chat') ?? rootRef.parentElement);
    if (placement === 'in-place') return;
    centerFocus.claimDialog(approveRef);
    const asked = approveRef;
    return () => centerFocus.releaseDialog(asked);
  });
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="permission-overlay" class:in-place={placement === 'in-place'} bind:this={rootRef} data-placement={placement}
  onkeydown={handleKeyDown} role={placement === 'dialog' ? 'dialog' : 'group'} aria-label="Permission request" tabindex="-1">
  <div class="permission-card" use:keepClear>
    <h2>Permission Request</h2>
    <div class="request">
      {#if askedBy}
        <div class="tool-info" data-testid="permission-asked-by">
          <span class="tool-label">Subagent:</span>
          <span>{askedBy}</span>
        </div>
      {/if}
      <div class="tool-info">
        <span class="tool-label">Tool:</span>
        <span class="tool-name">{request.tool}</span>
      </div>
      {#if request.path}
        <div class="tool-info">
          <span class="tool-label">Path:</span>
          <span class="tool-path">{request.path}</span>
        </div>
      {/if}
      {#if request.description}
        <p class="description">{request.description}</p>
      {/if}
    </div>
    {#if failure}<p class="not-sent" role="alert" data-testid="permission-failure">{failure}</p>{/if}
    <div class="actions">
      {#if failure && onDismiss}
        <button data-panel-close type="button" class="deny-btn" data-testid="permission-dismiss" title="Close this without answering" onclick={onDismiss}>Dismiss</button>
      {/if}
      <button type="button" class="deny-btn" onclick={onDeny}>Deny</button>
      {#if onAlwaysAllow && grants}
        <button type="button" class="always-btn" data-testid="permission-always"
          title={`Allow ${grants} without asking again until this Claude session ends`}
          onclick={onAlwaysAllow}>Always allow</button>
      {/if}
      <button type="button" class="approve-btn" bind:this={approveRef} onclick={onApprove}>Approve</button>
    </div>
  </div>
</div>

<style>
  .permission-overlay {
    position: absolute;
    inset: 0;
    z-index: 10;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  /* In place: a card docked at the bottom of the chat, over nothing (see QuestionDialog). */
  .permission-overlay.in-place {
    inset: auto 0 0 0;
    align-items: stretch;
    box-sizing: border-box;
    max-height: min(100%, max(100vh - 180px, 18em));
    padding: 8px;
    background-color: transparent;
  }

  .permission-overlay.in-place .permission-card {
    max-width: none;
    width: 100%;
    padding: 12px min(16px, 5%);
    box-sizing: border-box;
    border-color: var(--accent-orange);
    box-shadow: 0 -2px 12px var(--scrim-overlay);
  }

  /* Never taller than the chat, nor so tall that a waiting notification has no room above it (placeToasts):
     a long command scrolls, and the buttons stay in view. */
  .permission-card {
    display: flex;
    flex-direction: column;
    box-sizing: border-box;
    max-height: min(100%, max(100vh - 180px, 18em));
    overflow-y: auto;
    background-color: var(--surface-raised);
    border: 1px solid var(--category-accent);
    border-radius: 8px;
    padding: 24px min(32px, 8%);
    max-width: 450px;
    width: 90%;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  h2 {
    flex-shrink: 0;
    margin: 0 0 16px;
    font-size: 1.1em;
    font-weight: 600;
    color: var(--category-accent);
  }

  .request {
    min-height: 1.5em;
    overflow-y: auto;
    overflow-wrap: anywhere;
  }

  .tool-info {
    display: flex;
    gap: 8px;
    margin-bottom: 8px;
    font-size: 0.9em;
    font-family: var(--font-mono, monospace);
  }

  .tool-label {
    color: var(--text-muted);
    flex-shrink: 0;
  }

  .tool-name {
    color: var(--intent-warning);
    font-weight: 600;
  }

  .tool-path {
    color: var(--text-primary);
    word-break: break-all;
  }

  .description {
    margin: 12px 0 0;
    font-size: 0.9em;
    color: var(--text-primary);
    line-height: 1.4;
  }

  .not-sent {
    flex-shrink: 0;
    margin: 12px 0 0;
    font-size: 0.9em;
    color: var(--intent-warning);
  }

  .actions {
    display: flex;
    flex-shrink: 0;
    /* In a chat too low for the smallest card the whole card scrolls: under these. */
    position: sticky;
    bottom: 0;
    background-color: var(--surface-raised);
    flex-wrap: wrap;
    justify-content: flex-end;
    gap: 8px;
    margin-top: 20px;
  }

  /* In a pane a few letters wide a button is as wide as the card, not wider: cut at the left it can't be scrolled to. */
  .deny-btn, .approve-btn, .always-btn {
    max-width: 100%;
    padding: 6px min(16px, 5%);
    overflow-wrap: anywhere;
    border-radius: 4px;
    font-size: 0.9em;
    cursor: pointer;
    border: 1px solid var(--border);
  }

  .deny-btn {
    background-color: transparent;
    color: var(--text-primary);
  }

  .always-btn {
    background-color: transparent;
    color: var(--intent-success);
    border-color: var(--intent-success);
  }

  .always-btn:hover {
    background-color: var(--surface-hover);
  }

  .deny-btn:hover {
    background-color: var(--surface-hover);
  }

  .approve-btn {
    background-color: var(--intent-success);
    color: var(--text-on-accent);
    border-color: var(--intent-success);
    font-weight: 500;
  }

  .approve-btn:hover {
    background-color: color-mix(in srgb, var(--intent-success) 85%, white);
  }

  .approve-btn:focus {
    outline: 2px solid var(--focus-ring);
    outline-offset: 2px;
  }
</style>
