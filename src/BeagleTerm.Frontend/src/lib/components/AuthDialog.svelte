<script lang="ts">
  import { onMount } from 'svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { focusTrap } from '$lib/utils/focus-trap';

  interface Props {
    prompt: string;
    requestId: string;
    onSubmit: (requestId: string, credential: string) => void;
    onCancel: (requestId: string) => void;
  }

  let { prompt, requestId, onSubmit, onCancel }: Props = $props();

  let inputRef: HTMLInputElement;
  let value = $state('');

  function handleSubmit(event: Event) {
    event.preventDefault();
    onSubmit(requestId, value);
  }

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key === 'Escape') {
      onCancel(requestId);
    }
  }

  onMount(() => {
    // It appeared on its own: it takes the keyboard unless the user is typing somewhere, and then
    // waits to be clicked or reached with the jump-to-blocked shortcut (center-focus claimDialog).
    centerFocus.claimDialog(inputRef);
    // Auto-cancel on the BACKEND's budget, not a shorter one of our own. The prompter allows a
    // human 180s (CredentialPrompter.DefaultPromptTimeoutMs); cancelling at 60 took the question
    // off the screen while the connect was still waiting for an answer, so a user who was reading
    // the fingerprint lost the connect to a dialog that had already given up on them.
    const timeout = setTimeout(() => onCancel(requestId), 180_000);
    const asked = inputRef;
    return () => { clearTimeout(timeout); centerFocus.releaseDialog(asked); };
  });
</script>

<div class="overlay" onkeydown={handleKeyDown} role="dialog" aria-modal="true" aria-label="Authentication required" tabindex="-1" use:focusTrap>
  <form class="auth-card" onsubmit={handleSubmit}>
    <h2>Authentication Required</h2>
    <p class="prompt">{prompt}</p>
    <input
      bind:this={inputRef}
      bind:value
      type="password"
      class="credential-input"
      placeholder="Enter credential..."
      autocomplete="off"
    />
    <div class="actions">
      <button type="button" class="cancel-btn" onclick={() => onCancel(requestId)}>Cancel</button>
      <button type="submit" class="submit-btn">Connect</button>
    </div>
  </form>
</div>

<style>
  .overlay {
    position: fixed;
    inset: 0;
    z-index: 2000;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  .auth-card {
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 24px 32px;
    max-width: 400px;
    width: 90%;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  h2 {
    margin: 0 0 12px;
    font-size: 1.1em;
    font-weight: 600;
    color: var(--text-primary);
  }

  .prompt {
    margin: 0 0 16px;
    font-size: 0.9em;
    color: var(--text-primary);
    font-family: var(--font-mono, monospace);
  }

  .credential-input {
    width: 100%;
    padding: 8px 12px;
    font-family: var(--font-mono, monospace);
    font-size: 0.95em;
    background-color: var(--surface-base);
    border: 1px solid var(--border);
    border-radius: 4px;
    color: var(--text-primary);
    outline: none;
    box-sizing: border-box;
  }

  .credential-input:focus {
    border-color: var(--accent);
  }

  .actions {
    display: flex;
    justify-content: flex-end;
    gap: 8px;
    margin-top: 16px;
  }

  .cancel-btn, .submit-btn {
    padding: 6px 16px;
    border-radius: 4px;
    font-size: 0.9em;
    cursor: pointer;
    border: 1px solid var(--border);
  }

  .cancel-btn {
    background-color: transparent;
    color: var(--text-primary);
  }

  .cancel-btn:hover {
    background-color: var(--surface-hover);
  }

  .submit-btn {
    background-color: var(--accent);
    color: var(--text-on-accent);
    border-color: var(--accent);
    font-weight: 500;
  }

  .submit-btn:hover {
    background-color: color-mix(in srgb, var(--accent) 85%, white);
  }
</style>
