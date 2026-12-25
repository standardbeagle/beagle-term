<script lang="ts">
  import { onMount } from 'svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import { telemetryStore } from '$lib/stores/telemetry.svelte';
  import { focusTrap } from '$lib/utils/focus-trap';

  /**
   * Send feedback (docs/privacy/telemetry.md § Feedback): the user's words, plus an optional
   * diagnostics bundle they read before anything leaves. The backend builds the message
   * (`feedback:preview`, held to the schema's `feedback` shape) and sends it (`feedback:send`);
   * this form only shows it and lets the user pick where it goes: the BeagleTerm feedback service,
   * or a GitHub issue they file themselves from a pre-filled form in their browser.
   */
  interface Props {
    initialText?: string;
    onClose: () => void;
  }
  let { initialText = '', onClose }: Props = $props();

  const kinds = [
    { id: 'bug', label: 'Something is broken' },
    { id: 'idea', label: 'An idea or a request' },
    { id: 'question', label: 'A question' },
    { id: 'other', label: 'Something else' },
  ];

  let kind = $state('idea');
  let text = $state('');
  let includeDiagnostics = $state(false);
  let destination = $state<'collector' | 'github'>('github');
  let reviewed = $state<string | null>(null);
  let githubUrl = $state<string | null>(null);
  let collectorLive = $state(false);
  let notice = $state<string | null>(null);
  let sent = $state(false);
  let busy = $state(false);

  const lifetime = new AbortController();
  onMount(() => {
    text = initialText;
    function onKey(event: KeyboardEvent) {
      if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); onClose(); }
    }
    window.addEventListener('keydown', onKey, { capture: true });
    void review();
    return () => { window.removeEventListener('keydown', onKey, { capture: true }); clearTimeout(reviewTimer); lifetime.abort(); };
  });

  function payload() { return { kind, text, includeDiagnostics }; }

  /** Rebuilds the exact message after every change, so what is shown is always what would go. */
  async function review() {
    const out = await tryRequest<{ json: string; githubUrl: string; collectorLive: boolean }>(
      'feedback:preview', payload(), { signal: lifetime.signal });
    if (!out.ok) { notice = out.error.message; return; }
    reviewed = out.value.json;
    githubUrl = out.value.githubUrl;
    collectorLive = out.value.collectorLive;
    if (!collectorLive) destination = 'github';
  }

  let reviewTimer: ReturnType<typeof setTimeout> | undefined;
  function scheduleReview() {
    clearTimeout(reviewTimer);
    reviewTimer = setTimeout(() => void review(), 300);
  }

  async function submit() {
    notice = null;
    if (text.trim().length === 0) { notice = 'Write a few words first.'; return; }
    busy = true;
    await review();
    if (destination === 'github') {
      if (!githubUrl) { busy = false; return; }
      const out = await tryRequest('browser:openExternal', { url: githubUrl }, { signal: lifetime.signal });
      busy = false;
      notice = out.ok
        ? 'The GitHub form is open in your browser. Nothing is filed until you submit it there.'
        : out.error.message;
      return;
    }
    const out = await tryRequest('feedback:send', payload(), { signal: lifetime.signal, timeoutMs: 30_000 });
    busy = false;
    if (out.ok) { sent = true; notice = 'Sent. Thank you.'; }
    else notice = out.error.message;
  }
</script>

<div class="overlay" role="dialog" aria-modal="true" aria-label="Send feedback" tabindex="-1" use:focusTrap data-testid="feedback-dialog">
  <div class="card">
    <h2>Send feedback</h2>
    <p class="lead">Nothing leaves until you press Send. You can read the whole message below first.</p>

    <label class="field">
      <span>What is it about?</span>
      <select bind:value={kind} onchange={scheduleReview}>
        {#each kinds as k (k.id)}<option value={k.id}>{k.label}</option>{/each}
      </select>
    </label>

    <label class="field">
      <span>Your message</span>
      <textarea bind:value={text} oninput={scheduleReview} rows="6" maxlength="4000"
        placeholder="What happened, what you expected, or what you would like" data-testid="feedback-text"></textarea>
    </label>

    <label class="check">
      <input type="checkbox" bind:checked={includeDiagnostics} onchange={scheduleReview} data-testid="feedback-diagnostics" />
      Add diagnostics: version, OS, {telemetryStore.offered ? 'a few settings that are choices from a list, and recent error types' : 'and a few settings that are choices from a list'}.
      No paths, names, commands or output.
    </label>

    <fieldset class="dest">
      <legend>Send it to</legend>
      <label>
        <input type="radio" name="feedback-destination" value="github" bind:group={destination} />
        A GitHub issue (opens a filled-in form in your browser; public)
      </label>
      <label class:disabled={!collectorLive}>
        <input type="radio" name="feedback-destination" value="collector" bind:group={destination} disabled={!collectorLive} />
        BeagleTerm's feedback service (private){#if !collectorLive}{' '}— not running yet{/if}
      </label>
    </fieldset>

    <details class="review" open>
      <summary>The message, exactly as it would be sent</summary>
      <pre aria-label="Feedback message preview" data-testid="feedback-preview">{reviewed ?? ''}</pre>
    </details>

    {#if notice}<p class="note" role="status">{notice}</p>{/if}

    <div class="actions">
      <button type="button" onclick={onClose}>{sent ? 'Close' : 'Cancel'}</button>
      <span class="spacer"></span>
      <button type="button" class="primary" disabled={busy || sent} onclick={submit} data-testid="feedback-send">
        {destination === 'github' ? 'Open GitHub issue' : 'Send'}</button>
    </div>
  </div>
</div>

<style>
  .overlay {
    position: fixed; inset: 0; z-index: 2000;
    display: flex; align-items: center; justify-content: center;
    background-color: var(--scrim-overlay);
  }
  .card {
    background-color: var(--surface-raised); border: 1px solid var(--border); border-radius: 8px;
    padding: 20px 24px; width: min(640px, 92%); max-height: 90vh; overflow-y: auto;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }
  h2 { margin: 0 0 8px; font-size: 1.1em; font-weight: 600; }
  .lead { margin: 0 0 12px; color: var(--text-muted); }
  .field { display: flex; flex-direction: column; gap: 4px; margin-bottom: 10px; }
  .field span { font-size: 0.85em; color: var(--text-muted); }
  select, textarea {
    font: inherit; padding: 6px 8px; border: 1px solid var(--border); border-radius: 4px;
    background: var(--surface-raised); color: inherit;
  }
  .check { display: block; margin-bottom: 10px; }
  .dest { border: 1px solid var(--border); border-radius: 4px; margin: 0 0 10px; padding: 8px 10px; }
  .dest legend { font-size: 0.85em; color: var(--text-muted); padding: 0 4px; }
  .dest label { display: block; padding: 2px 0; }
  .dest label.disabled { color: var(--text-muted); }
  .review pre {
    max-height: 220px; overflow: auto; margin: 6px 0 10px; padding: 8px; font-size: 0.8em;
    border: 1px solid var(--border); border-radius: 4px; white-space: pre-wrap;
  }
  .note { margin: 0 0 8px; }
  /* The card scrolls; its buttons stay at its bottom edge, however short the window. */
  .actions {
    position: sticky; bottom: -20px; display: flex; gap: 8px; align-items: center;
    margin: 0 -24px -20px; padding: 10px 24px 20px;
    background-color: var(--surface-raised); border-top: 1px solid var(--border);
  }
  .spacer { flex: 1; }
  button {
    font: inherit; padding: 6px 14px; border: 1px solid var(--border); border-radius: 4px;
    background: var(--surface-raised); color: inherit; cursor: pointer;
  }
  button.primary { background: var(--accent); color: var(--text-on-accent); border-color: transparent; }
  button:disabled { opacity: 0.6; cursor: default; }
</style>
