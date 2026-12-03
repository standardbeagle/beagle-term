<script lang="ts">
  import { onMount, untrack } from 'svelte';
  import { clipboardPrompt } from '$lib/stores/clipboard-prompt.svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';

  const req = $derived(clipboardPrompt.current);
  let denyButton: HTMLButtonElement | undefined = $state();

  onMount(() => {
    function onKey(event: KeyboardEvent) {
      // Only while a question is on screen. This component is always mounted and listens in the
      // capture phase, so an unconditional handler swallowed EVERY Escape in the app — no dialog,
      // picker or overlay could be closed from the keyboard.
      if (event.key === 'Escape' && clipboardPrompt.current) {
        event.preventDefault();
        event.stopPropagation();
        clipboardPrompt.answer(false);
      }
    }
    window.addEventListener('keydown', onKey, { capture: true });
    // Closed without an answer (the app is going away) counts as a refusal.
    return () => {
      window.removeEventListener('keydown', onKey, { capture: true });
      clipboardPrompt.answer(false);
    };
  });

  // Deny holds focus, so a stray Enter or space refuses rather than grants — and only when the
  // user is not typing: the program asking is usually the one in the terminal they are typing
  // into, and every keystroke after the question appeared would have gone to the prompt
  // (center-focus claimDialog). Escape answers it from anywhere (above).
  $effect(() => {
    if (!req || !denyButton) return;
    const asked = denyButton;
    untrack(() => centerFocus.claimDialog(asked));
    return () => centerFocus.releaseDialog(asked);
  });
</script>

{#if req}
  <div class="scrim">
    <div class="dialog" role="alertdialog" aria-modal="true" aria-labelledby="cp-title" aria-describedby="cp-desc">
      <h3 id="cp-title">
        {req.kind === 'read' ? 'A program wants to read your clipboard' : 'A program wants to set your clipboard'}
      </h3>
      <p id="cp-desc">
        {#if req.kind === 'read'}
          It may be on a remote machine. Anything you have copied, including passwords, would be
          sent to it.
        {:else}
          It asked to replace what you have copied with this:
        {/if}
      </p>
      {#if req.kind === 'write'}
        <pre class="preview">{req.preview}{req.truncated ? '…' : ''}</pre>
      {/if}
      <div class="actions">
        <button type="button" bind:this={denyButton} onclick={() => clipboardPrompt.answer(false)}>Deny</button>
        <button type="button" class="allow" onclick={() => clipboardPrompt.answer(true)}>Allow once</button>
      </div>
      <p class="hint">Change the default in Settings &rsaquo; Privacy.</p>
    </div>
  </div>
{/if}

<style>
  .scrim {
    position: fixed;
    inset: 0;
    z-index: 1100;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }
  .dialog {
    width: min(480px, 92vw);
    padding: 20px;
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    box-shadow: 0 8px 32px var(--scrim-overlay);
    color: var(--text-primary);
  }
  h3 { margin: 0 0 8px; font-size: 1.05em; }
  p { margin: 0 0 12px; color: var(--text-muted, var(--text-primary)); font-size: 0.9em; }
  .hint { margin: 12px 0 0; color: var(--text-subtle); font-size: 0.8em; }
  .preview {
    max-height: 180px;
    overflow: auto;
    margin: 0 0 12px;
    padding: 8px;
    white-space: pre-wrap;
    word-break: break-all;
    background-color: var(--surface-base);
    border: 1px solid var(--border);
    border-radius: 4px;
    font-family: var(--font-mono, monospace);
    font-size: 0.85em;
  }
  .actions { display: flex; justify-content: flex-end; gap: 8px; }
  button {
    padding: 6px 14px;
    background: transparent;
    border: 1px solid var(--border);
    border-radius: 5px;
    color: var(--text-primary);
    cursor: pointer;
  }
  button:hover { background-color: var(--bg-hover); }
  button.allow { background-color: var(--accent); border-color: var(--accent); color: var(--text-on-accent); }
</style>
