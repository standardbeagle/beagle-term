<script lang="ts">
  import { onMount } from 'svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { focusTrap } from '$lib/utils/focus-trap';

  interface Props {
    prompt: string;
    requestId: string;
    /** The host asking, as the backend names it (`hostLabel`, else its connection key). */
    host?: string | null;
    /**
     * The backend can keep this answer (an SSH login password): show "Remember this password",
     * unticked. It is this dialog's own state, so every question starts unticked.
     */
    offerRemember?: boolean;
    /** False when the answer could not be sent: the question is still open, and so is this dialog. */
    onSubmit: (requestId: string, credential: string, remember: boolean) => boolean;
    onCancel: (requestId: string) => void;
    /** The backend's wait for an answer is over. */
    onTimeout: (requestId: string) => void;
  }

  let { prompt, requestId, host = null, offerRemember = false, onSubmit, onCancel, onTimeout }: Props = $props();

  let remember = $state(false);

  // One dialog answers ONE request. The id is fixed when the dialog opens, so an answer can only
  // go to the question it was typed for; the parent keys this component on the request id, so the
  // next question (another host's, or the same host asking again) gets a new dialog and a new,
  // empty field. It used to be one instance reused as the queue advanced, and the password typed
  // for the first host sat pre-filled in the second host's prompt.
  // svelte-ignore state_referenced_locally
  const answeringId = requestId;

  let inputRef: HTMLInputElement;
  // The secret lives in the input element only — never in component state, a store or a log —
  // and is wiped from it the moment the dialog is answered, dismissed or torn down.
  let answered = false;
  /** The last press never left: the window's link was down. The dialog stays usable, with what was typed. */
  let notSent = $state(false);

  /** Answered only once the answer is on its way: marked before, a press during a dropped link left a dialog nothing could close. */
  function settle(sent: boolean) {
    answered = sent;
    notSent = !sent;
    if (sent && inputRef) inputRef.value = '';
  }

  function submit() {
    if (answered) return;
    settle(onSubmit(answeringId, inputRef?.value ?? '', offerRemember && remember));
  }

  function cancel() {
    if (answered) return;
    settle(true);
    onCancel(answeringId);
  }

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key === 'Escape') {
      cancel();
    } else if (event.key === 'Enter' && event.target === inputRef) {
      event.preventDefault();
      submit();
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
    const timeout = setTimeout(() => {
      if (!answered) onTimeout(answeringId);
    }, 180_000);
    const asked = inputRef;
    return () => {
      clearTimeout(timeout);
      // Torn down without an answer from here (the backend gave up, or the page moved on): the
      // typed value must not outlive the dialog in a detached element.
      asked.value = '';
      centerFocus.releaseDialog(asked);
    };
  });
</script>

<!-- Deliberately not a <form> and the field has no name or id: a password manager hooks form
     submission and named password fields to offer saving or filling them, and this secret belongs
     to one request on one host, never to the page. -->
<div class="overlay" onkeydown={handleKeyDown} role="dialog" aria-modal="true" aria-label="Authentication required" tabindex="-1" use:focusTrap data-request-id={answeringId}>
  <div class="auth-card" role="group" aria-labelledby="auth-dialog-title">
    <h2 id="auth-dialog-title">Authentication Required</h2>
    {#if host}
      <p class="host">for <strong class="host-name">{host}</strong></p>
    {/if}
    <p class="prompt">{prompt}</p>
    <input
      bind:this={inputRef}
      type="password"
      class="credential-input"
      placeholder="Enter credential..."
      aria-label={host ? `Credential for ${host}` : 'Credential'}
      autocomplete="new-password"
      autocapitalize="off"
      spellcheck="false"
      data-1p-ignore
      data-lpignore="true"
      data-bwignore
      data-form-type="other"
    />
    {#if offerRemember}
      <label class="remember">
        <input type="checkbox" class="remember-check" bind:checked={remember} data-testid="auth-remember" />
        Remember this password
      </label>
      <p class="remember-note">Kept in BeagleTerm's secrets for this login only, and saved only if it works. Settings &gt; Secrets forgets it.</p>
    {/if}
    {#if notSent}
      <p class="remember-note" role="alert" data-testid="auth-not-sent">Not sent: BeagleTerm is reconnecting. Try again in a moment.</p>
    {/if}
    <div class="actions">
      <button type="button" class="cancel-btn" onclick={cancel}>Cancel</button>
      <button type="button" class="submit-btn" onclick={submit}>Connect</button>
    </div>
  </div>
</div>

<style>
  .remember {
    display: flex;
    align-items: center;
    gap: 6px;
    margin-top: 10px;
    font-size: 0.9em;
    cursor: pointer;
  }

  .remember-note {
    margin: 4px 0 0;
    font-size: 0.8em;
    color: var(--text-muted);
  }

  .overlay {
    position: fixed;
    inset: 0;
    /* Above every panel that can ask a question: the Connection Doctor (9000) asks for the
       password when it adds a login key, and a dialog under it could not be answered. */
    z-index: 10100;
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

  .host {
    margin: 0 0 8px;
    font-size: 0.9em;
    color: var(--text-muted);
  }

  .host-name {
    color: var(--text-primary);
    font-family: var(--font-mono, monospace);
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
