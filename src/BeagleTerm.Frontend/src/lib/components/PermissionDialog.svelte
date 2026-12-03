<script lang="ts">
  import { onMount } from 'svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import type { ClaudePermissionRequest } from '$lib/utils/claude-messages';

  interface Props {
    request: ClaudePermissionRequest;
    onApprove: () => void;
    onDeny: () => void;
  }

  let { request, onApprove, onDeny }: Props = $props();

  let approveRef: HTMLButtonElement;

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key === 'Escape') {
      onDeny();
    } else if (event.key === 'Enter') {
      onApprove();
    }
  }

  onMount(() => {
    // It appeared on its own: it takes the keyboard unless the user is typing somewhere, and then
    // waits to be clicked or reached with the jump-to-blocked shortcut (center-focus claimDialog).
    // Enter anywhere in it approves, so a keystroke meant for something else must never land here.
    centerFocus.claimDialog(approveRef);
    const asked = approveRef;
    return () => centerFocus.releaseDialog(asked);
  });
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="permission-overlay" onkeydown={handleKeyDown} role="dialog" aria-label="Permission request" tabindex="-1">
  <div class="permission-card">
    <h2>Permission Request</h2>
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
    <div class="actions">
      <button type="button" class="deny-btn" onclick={onDeny}>Deny</button>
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

  .permission-card {
    background-color: var(--surface-raised);
    border: 1px solid var(--category-accent);
    border-radius: 8px;
    padding: 24px 32px;
    max-width: 450px;
    width: 90%;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  h2 {
    margin: 0 0 16px;
    font-size: 1.1em;
    font-weight: 600;
    color: var(--category-accent);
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

  .actions {
    display: flex;
    justify-content: flex-end;
    gap: 8px;
    margin-top: 20px;
  }

  .deny-btn, .approve-btn {
    padding: 6px 16px;
    border-radius: 4px;
    font-size: 0.9em;
    cursor: pointer;
    border: 1px solid var(--border);
  }

  .deny-btn {
    background-color: transparent;
    color: var(--text-primary);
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
