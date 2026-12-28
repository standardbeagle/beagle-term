<script lang="ts">
  /**
   * "Add an add-on?" — a question of a session server's that only the user may answer (`UserConsent`: an add-on, a service,
   * taking over a terminal, a chat at Allow all, a rewritten branch), in front of the user wherever they are in the window and
   * whether or not they ignore the terminal it is about. That terminal shows the same question as a card; either answers it.
   *
   * Only Allow allows. Later and Escape answer nothing: the program goes on waiting, and the status bar says so. Self-mounting:
   * App only places it.
   */
  import { untrack } from 'svelte';
  import { keepClear } from '$lib/actions/clear-of-entry';
  import RichBody from '$lib/components/rich/RichBody.svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { consentQuestions } from '$lib/stores/consent-questions.svelte';
  import { hostKeyOfRoute } from '$lib/stores/host-links.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { surfaces, type Surface } from '$lib/stores/surfaces.svelte';
  import { focusTrap } from '$lib/utils/focus-trap';
  import { time } from '$lib/utils/formats.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';

  let laterRef: HTMLButtonElement | undefined = $state();
  /** The question an answer is on its way for, and why the last one was not taken. */
  let sending = $state<string | null>(null);
  let refused = $state<{ key: string; why: string } | null>(null);

  const current = $derived(consentQuestions.current);
  const key = $derived(current ? consentQuestions.keyOf(current) : null);
  const more = $derived(consentQuestions.waiting.length - 1);

  // The button that answers nothing gets the focus, once per question and only when the user is not typing: it comes on a
  // program's schedule, and a keystroke meant for a terminal must not answer it (center-focus claimDialog).
  $effect(() => {
    const asked = key ? laterRef : undefined;
    if (!asked) return;
    untrack(() => centerFocus.claimDialog(asked));
    return () => centerFocus.releaseDialog(asked);
  });

  /**
   * A question is answered only once it has stood there a moment: a click on its way to the one before it, or to whatever was
   * under the dialog as it came, must not answer it.
   */
  const SETTLES_MS = 700;
  let settled = $state<string | null>(null);
  $effect(() => {
    const shown = key;
    const timer = setTimeout(() => (settled = shown), SETTLES_MS);
    return () => clearTimeout(timer);
  });

  async function answer(s: Surface, action: 'allow' | 'deny') {
    if (settled !== consentQuestions.keyOf(s)) return;
    const asked = consentQuestions.keyOf(s);
    if (sending === asked) return;
    sending = asked;
    refused = null;
    const why = await surfaces.act(s, action);
    if (sending === asked) sending = null;
    if (why) refused = { key: asked, why };
  }

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key === 'Escape' && current) {
      event.preventDefault();
      event.stopPropagation();
      consentQuestions.putOff(current);
    }
  }

  function endOf(s: Surface): string | null {
    const at = typeof s.data.expiresAt === 'string' ? Date.parse(s.data.expiresAt) : NaN;
    return Number.isNaN(at) ? null : time(at);
  }
</script>

{#if current}
  {@const q = current}
  {@const end = endOf(q)}
  {@const terminal = processActivity.nameOf(q.ownerProcessId)?.name}
  {@const busy = sending === key || settled !== key}
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div class="overlay" onkeydown={handleKeyDown} data-testid="consent-dialog" data-question={q.id}>
    {#key key}
    <!-- Focusable, so that a click on its text brings the keyboard here from wherever the user was typing. -->
    <div class="card" role="alertdialog" tabindex="-1" aria-modal="true" aria-labelledby="consent-title" aria-describedby="consent-body" use:focusTrap use:keepClear>
      <h2 id="consent-title">{q.title ?? 'Allow this?'}</h2>
      <p class="where" data-testid="consent-where">
        {#if terminal}Terminal <strong>{terminal}</strong> on{:else}On{/if}
        <span class="host">{hostLabelOf(hostKeyOfRoute(q.sessionManagerId))}</span>
      </p>
      <div id="consent-body" class="body">
        <RichBody markdown={typeof q.data.markdown === 'string' ? q.data.markdown : ''} remoteImages={false} />
      </div>
      <p class="note">
        {#if end}Unanswered, it is declined at {end}.{:else}Unanswered, it is declined.{/if}
        {#if more > 0}{more} more {more === 1 ? 'question' : 'questions'} waiting.{/if}
      </p>
      {#if refused && refused.key === key}<p class="refused" role="alert" data-testid="consent-refused">{refused.why}</p>{/if}
      <div class="actions">
        <button type="button" class="quiet" bind:this={laterRef} onclick={() => consentQuestions.putOff(q)} data-testid="consent-later">Later</button>
        <span class="spacer"></span>
        <button type="button" class="primary" disabled={busy} onclick={() => void answer(q, 'deny')} data-testid="consent-deny">Deny</button>
        <button type="button" class="danger" disabled={busy} onclick={() => void answer(q, 'allow')} data-testid="consent-allow">Allow</button>
      </div>
    </div>
    {/key}
  </div>
{/if}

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

  /* The question scrolls; its answers never leave the screen, however long the command it shows. */
  .card:focus { outline: none; }

  .card {
    display: flex;
    flex-direction: column;
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 24px 32px;
    max-width: 640px;
    width: 90%;
    max-height: 85vh;
    box-sizing: border-box;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  h2 {
    flex: none;
    margin: 0 0 4px;
    font-size: 1.1em;
    font-weight: 600;
    color: var(--text-primary);
    overflow-wrap: anywhere;
  }

  .where {
    flex: none;
    margin: 0 0 12px;
    font-size: 0.8em;
    color: var(--text-muted);
    overflow-wrap: anywhere;
  }

  .host { font-family: var(--font-mono, monospace); }

  .body {
    flex: 0 1 auto;
    min-height: 0;
    overflow-y: auto;
    margin: 0 0 12px;
    font-size: 0.85em;
    color: var(--text-primary);
    border-left: 3px solid var(--intent-warning);
    padding-left: 10px;
    overflow-wrap: anywhere;
  }

  /* What would run, to be read, not copied: set off from the text around it. */
  /* Wrapped, for a line that has to be scrolled hides its end from the one who allows it. */
  .body :global(pre) { border: 1px solid var(--border); white-space: pre-wrap; overflow-wrap: anywhere; }
  .body :global(pre code) { white-space: inherit; }
  .body :global(.code-btn) { display: none; }

  .note, .refused {
    flex: none;
    margin: 0 0 12px;
    font-size: 0.75em;
    color: var(--text-muted);
    font-variant-numeric: tabular-nums;
  }

  .refused { color: var(--intent-error); }

  .actions {
    flex: none;
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
  }

  .spacer { flex: 1; }

  button {
    padding: 6px 14px;
    border-radius: 4px;
    font-size: 0.9em;
    cursor: pointer;
    border: 1px solid var(--border);
    background: transparent;
    color: var(--text-primary);
  }

  button:hover { background-color: var(--surface-hover); }
  button:disabled { opacity: 0.6; cursor: default; }

  .quiet { border-color: transparent; }

  /* As on the terminal's card: Deny is the safe one. */
  .danger { border-color: var(--intent-error); color: var(--intent-error); }

  .primary {
    background-color: var(--accent);
    border-color: var(--accent);
    color: var(--text-on-accent);
    font-weight: 500;
  }

  .primary:hover { background-color: color-mix(in srgb, var(--accent) 85%, white); }
</style>
