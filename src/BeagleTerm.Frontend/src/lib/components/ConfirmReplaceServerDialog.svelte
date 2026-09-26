<script lang="ts">
  import type { ServerReplacePrompt } from '$lib/stores/server-replace-prompt.svelte';
  import { focusTrap } from '$lib/utils/focus-trap';

  interface Props {
    prompt: ServerReplacePrompt;
    onReplace: () => void;
    onKeep: () => void;
    onDismiss: () => void;
  }

  let { prompt, onReplace, onKeep, onDismiss }: Props = $props();

  let keepRef: HTMLButtonElement | undefined;

  /**
   * The two questions are not the same decision, so they are not the same sentence.
   *
   * A version mismatch is an upgrade: we know what is running there and it is older. An
   * unrecognized health reply means we could not read what is running there at all — the daemon
   * answered, but not in a shape this build understands — so "replace" ends sessions nobody can
   * enumerate. Saying "an older version" for that case would be a claim we cannot make.
   */
  const unrecognized = $derived(prompt.question === 'UnrecognizedHealth');
  const unreachable = $derived(prompt.question === 'UnreachableRelay');

  /**
   * Seconds the backend will still accept an answer for. Drives the countdown line.
   *
   * Seeded to zero and owned entirely by the effect below, never from `prompt` directly: an
   * initializer that reads a prop captures the FIRST prompt only. The store queues questions and
   * hands this same instance the next one, so a seeded-from-prop counter would show the second
   * question whatever seconds were left on the first.
   */
  let secondsLeft = $state(0);

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key === 'Escape') onDismiss();
  }

  /**
   * One countdown per question, restarted whenever the question changes.
   *
   * The budget is the BACKEND's (payload.timeoutMs), not one of our own. It was hardcoded to the
   * credential prompt's 180s, copied from the password dialog, while ConfirmReplaceAsync gave up
   * at 60s and dropped the requestId — so for two of those three minutes the dialog was on
   * screen, clickable, and answering into nothing. The user clicked Replace, saw the dialog
   * close, and believed they had approved a replacement that never happened. Showing the
   * remaining seconds makes the window visible instead of implicit.
   *
   * Keyed on requestId as well as the budget: two questions can carry the same timeout, and the
   * second one must still get a full, freshly-started countdown and its own self-dismiss rather
   * than inheriting what was left of the first. The teardown runs before every re-run and on
   * destroy, so neither timer can outlive the question it belongs to.
   */
  $effect(() => {
    const { requestId, timeoutMs } = prompt;
    void requestId;

    const deadline = Date.now() + timeoutMs;
    secondsLeft = Math.ceil(timeoutMs / 1000);

    const tick = setInterval(() => {
      secondsLeft = Math.max(0, Math.ceil((deadline - Date.now()) / 1000));
    }, 1000);
    // A non-answer is a refusal on the backend, so the dialog takes itself away rather than
    // sitting on screen answering into a connect that has already given up.
    const timeout = setTimeout(() => onDismiss(), timeoutMs);
    // Focus the safe choice: Replace ends live sessions, Keep does not.
    keepRef?.focus();

    return () => {
      clearInterval(tick);
      clearTimeout(timeout);
    };
  });
</script>

<div
  class="overlay"
  onkeydown={handleKeyDown}
  role="dialog"
  aria-modal="true"
  aria-label="Replace session server"
  tabindex="-1"
  use:focusTrap
>
  <div class="confirm-card">
    <h2>Replace the session server?</h2>
    {#if unrecognized}
      <p class="reason">
        The daemon on this host answered, but its health reply was not understood. Replacing it
        ends its sessions.
      </p>
    {:else if unreachable}
      <p class="reason">
        The daemon on this host is answering on its socket, but the relay to it keeps dying, so
        nothing can be run through it. Restarting it ends its sessions.
      </p>
    {/if}
    <p class="prompt">{prompt.prompt}</p>
    <dl class="versions">
      <div class="row">
        <dt>Host</dt>
        <!-- The connection key VERBATIM, port and all. An SSH key carries the port, and a user
             with two daemons on one machine needs to see which of them is about to be ended. -->
        <dd>{prompt.connectionKey || 'unknown'}</dd>
      </div>
      <div class="row">
        <dt>Running there</dt>
        <dd>{unrecognized ? (prompt.remoteVersion || 'not recognized') : (prompt.remoteVersion || 'unknown')}</dd>
      </div>
      <div class="row">
        <dt>This build</dt>
        <dd>{prompt.localVersion || 'unknown'}</dd>
      </div>
    </dl>
    <p class="warning">
      Replacing it restarts the daemon on {prompt.connectionKey || 'that host'}. Every terminal and
      agent chat it is running right now will be ended. Keeping it leaves those sessions alive on
      the older build.
    </p>
    <p class="countdown" aria-live="polite">
      {secondsLeft}s left to answer — after that the connect keeps the running server.
    </p>
    <div class="actions">
      <button bind:this={keepRef} type="button" class="keep-btn" onclick={onKeep}>Keep running</button>
      <button type="button" class="replace-btn" onclick={onReplace}>Replace</button>
    </div>
  </div>
</div>

<style>
  .reason {
    color: var(--text-secondary);
    margin: 0 0 var(--spacing-sm);
  }

  .overlay {
    position: fixed;
    inset: 0;
    z-index: 2000;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  .confirm-card {
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 24px 32px;
    max-width: 460px;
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
  }

  .versions {
    margin: 0 0 16px;
    font-size: 0.85em;
    font-family: var(--font-mono, monospace);
  }

  .versions .row {
    display: flex;
    gap: 8px;
    padding: 2px 0;
  }

  .versions dt {
    min-width: 110px;
    color: var(--text-muted);
  }

  .versions dd {
    margin: 0;
    color: var(--text-primary);
    overflow-wrap: anywhere;
  }

  .warning {
    margin: 0 0 16px;
    font-size: 0.85em;
    color: var(--text-primary);
    border-left: 3px solid var(--intent-warning);
    padding-left: 10px;
  }

  .countdown {
    margin: 0 0 8px;
    font-size: 0.8em;
    color: var(--text-muted);
  }

  .actions {
    display: flex;
    justify-content: flex-end;
    gap: 8px;
  }

  .keep-btn, .replace-btn {
    padding: 6px 16px;
    border-radius: 4px;
    font-size: 0.9em;
    cursor: pointer;
    border: 1px solid var(--border);
  }

  .keep-btn {
    background-color: transparent;
    color: var(--text-primary);
  }

  .keep-btn:hover {
    background-color: var(--surface-hover);
  }

  .replace-btn {
    background-color: var(--intent-error);
    color: var(--text-on-accent);
    border-color: var(--intent-error);
    font-weight: 500;
  }

  .replace-btn:hover {
    background-color: color-mix(in srgb, var(--intent-error) 85%, white);
  }
</style>
