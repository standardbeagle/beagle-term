<script lang="ts">
  import type { ServerReplacePrompt } from '$lib/stores/server-replace-prompt.svelte';
  import {
    REPLACE_ANSWER_AFTER_WARNING, REPLACE_ANSWER_NO, REPLACE_ANSWER_WHEN_IDLE, REPLACE_ANSWER_YES
  } from '$lib/stores/server-replace-prompt.svelte';
  import type { DesktopOnConnection } from '$lib/stores/connection.svelte';
  import { focusTrap } from '$lib/utils/focus-trap';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { untrack } from 'svelte';

  interface Props {
    /** Every pending question. A restart asks once per host at about the same moment; one dialog shows them all. */
    prompts: readonly ServerReplacePrompt[];
    /** The desktops with processes on a connection — what replacing its server would end. */
    attachedTo?: (connectionKey: string) => DesktopOnConnection[];
    onAnswer: (requestId: string, credential: string) => void;
    onAnswerAll: (credential: string) => void;
    /** A question whose own countdown ran out: the backend stops waiting, so the row goes. */
    onExpire: (requestId: string) => void;
    /**
     * Decide later, and Esc (spec v11 §3.6): the dialog goes WITHOUT refusing. The questions stay
     * pending with their countdowns and the Inbox shows each as a card with Show dialog. Refusing
     * is the explicit Keep button; Esc beside a button called "Decide later" must not mean "keep
     * every older server".
     */
    onPutOff: () => void;
  }

  let { prompts, attachedTo = () => [], onAnswer, onAnswerAll, onExpire, onPutOff }: Props = $props();

  let idleRef: HTMLButtonElement | undefined = $state();
  const many = $derived(prompts.length > 1);

  /**
   * Every question is an upgrade that would cut something off (`UpgradeImpact`): the choice is Upgrade now or Later,
   * worded from what each daemon said it would cut off. An upgrade that cuts nothing off is never asked — it just
   * happens, with a status on the host's tag.
   */
  const upgradeOnly = $derived(prompts.length > 0 && prompts.every((p) => p.question === 'UpgradeImpact'));
  /** Recommend Later when any host's daemon said what it would cut off is busy. */
  const recommendLater = $derived(prompts.some((p) => p.recommend !== 'now'));
  /** A host that cannot be upgraded live (or refused to be): its Upgrade now is a restart, and says so. */
  const restarts = $derived(prompts.some((p) => !!p.detail));
  const upgradeNowLabel = $derived(
    restarts ? (many ? 'Restart all now' : 'Restart now') : (many ? 'Upgrade all now' : 'Upgrade now')
  );

  /**
   * The countdowns. Each question carries the BACKEND's deadline (stamped on arrival from its
   * timeoutMs), never one of our own: a budget copied from the password dialog once left the dialog
   * clickable for two minutes after the backend had dropped the request, and a click was a silent
   * no-op the user took for an approval. A prompt without a stamp (tests, an old store) counts from
   * when the dialog first saw it.
   */
  const firstSeen = new Map<string, number>();
  let now = $state(Date.now());
  function deadlineOf(p: ServerReplacePrompt): number {
    if (p.deadline) return p.deadline;
    if (!firstSeen.has(p.requestId)) firstSeen.set(p.requestId, Date.now());
    return firstSeen.get(p.requestId)! + p.timeoutMs;
  }
  function secondsLeft(p: ServerReplacePrompt): number {
    return Math.max(0, Math.ceil((deadlineOf(p) - now) / 1000));
  }

  $effect(() => {
    const tick = setInterval(() => {
      now = Date.now();
      // A non-answer is a refusal on the backend: take the row away rather than leave buttons that
      // answer into a connect that has already given up.
      for (const p of prompts) if (deadlineOf(p) <= now) onExpire(p.requestId);
    }, 1000);
    return () => clearInterval(tick);
  });

  // Focus the recommended choice once: Replace when idle never stops work in progress. Not on every
  // arrival — a question landing mid-click must not move the focus under the user.
  $effect(() => {
    if (!idleRef) return;
    const asked = idleRef;
    // Not from under the user's typing either (center-focus claimDialog).
    untrack(() => centerFocus.claimDialog(asked));
    return () => centerFocus.releaseDialog(asked);
  });

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key === 'Escape') {
      event.preventDefault();
      onPutOff();
    }
  }

  /** The soonest a question gives up: what "Decide later" can promise. */
  const soonest = $derived(prompts.length > 0 ? Math.min(...prompts.map(secondsLeft)) : 0);

  /**
   * The questions are not the same decision, so they are not the same sentence. A version mismatch
   * is an upgrade; an unrecognized health reply means we cannot tell what is running there, so
   * "an older version" would be a claim we cannot make.
   */
  function reasonOf(p: ServerReplacePrompt): string | null {
    if (p.question === 'UnrecognizedHealth')
      return 'Its daemon answered, but the health reply was not understood.';
    if (p.question === 'UnreachableRelay')
      return 'Its daemon answers on its socket, but the relay to it keeps dying, so nothing can run through it.';
    if (p.question === 'UpgradeImpact' && p.detail)
      return `It was not upgraded live: ${p.detail}. It is still running; restarting it would cut off:`;
    if (p.question === 'UpgradeImpact') return 'Upgrading it would cut off:';
    return null;
  }

  function attachedLine(key: string): string {
    const desktops = attachedTo(key);
    if (desktops.length === 0) return 'No open desktop uses it';
    return desktops
      .map((d) => `${d.name} (${d.processCount} ${d.processCount === 1 ? 'process' : 'processes'})`)
      .join(', ');
  }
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
    {#if upgradeOnly}
    <h2>
      {many ? `Upgrade the session servers on ${prompts.length} connections?` : 'Upgrade the session server?'}
    </h2>
    <p class="lead">
      This app has a newer build. {many ? 'These servers' : 'This server'} can be upgraded with everything else
      still running, but the upgrade would cut off what is listed below. Upgrade now, or later — Later keeps
      {many ? 'them' : 'it'} as {many ? 'they are' : 'it is'}, and the host's tag offers the upgrade again.
    </p>
    {:else}
    <h2>
      {many ? `Replace the session servers on ${prompts.length} connections?` : 'Replace the session server?'}
    </h2>
    <p class="lead">
      {many ? 'These connections are' : 'This connection is'} running a different build of the
      session server. A server that can upgrade live hands its terminals to the new build still running, and only
      what cannot move restarts; one that cannot is restarted, stopping every terminal and agent chat it is running.
      Either way BeagleTerm connects first, so nothing stops unannounced:
      <strong>Drain, then replace</strong> holds new terminals for the update while running ones continue — with no
      deadline — until no terminal there is working or waiting for you, then continues on the new server;
      <strong>Replace now</strong> warns them and lists each one with a countdown you can
      still cancel. Keeping it leaves them alive on the older build.
    </p>
    {/if}

    <ul class="hosts">
      {#each prompts as p (p.requestId)}
        <li class="host" data-connection={p.connectionKey}>
          <div class="host-head">
            <!-- The computer by its name, then the connection key VERBATIM, port and all: a user with
                 two daemons on one machine needs to see which of them is about to be ended. -->
            {#if p.connectionKey}<span class="host-name">{hostLabelOf(p.connectionKey)}</span>{/if}
            <span class="host-key">{p.connectionKey || 'unknown connection'}</span>
            <span class="countdown" aria-live="polite">{secondsLeft(p)}s</span>
          </div>
          {#if reasonOf(p)}
            <p class="reason">{reasonOf(p)}</p>
          {/if}
          {#if p.question === 'UpgradeImpact' && p.impact && p.impact.length > 0}
            <ul class="impact" data-testid="upgrade-impact">
              {#each p.impact as line (line)}<li>{line}</li>{/each}
            </ul>
          {/if}
          <dl class="facts">
            <div class="row">
              <dt>Attached</dt>
              <dd>{attachedLine(p.connectionKey)}</dd>
            </div>
            <div class="row">
              <dt>Running there</dt>
              <dd>{p.remoteVersion || (p.question === 'UnrecognizedHealth' ? 'not recognized' : 'unknown')}</dd>
            </div>
            <div class="row">
              <dt>This build</dt>
              <dd>{p.localVersion || 'unknown'}</dd>
            </div>
          </dl>
          {#if many && upgradeOnly}
            <div class="row-actions">
              <button type="button" class="keep-btn" onclick={() => onAnswer(p.requestId, REPLACE_ANSWER_NO)}
                aria-label={`Upgrade ${hostLabelOf(p.connectionKey)} later`}>Later</button>
              <button type="button" class="now-btn" onclick={() => onAnswer(p.requestId, REPLACE_ANSWER_YES)}
                aria-label={`${p.detail ? 'Restart' : 'Upgrade'} ${hostLabelOf(p.connectionKey)} now`}>Now</button>
            </div>
          {:else if many}
            <div class="row-actions">
              <button type="button" class="keep-btn" onclick={() => onAnswer(p.requestId, REPLACE_ANSWER_NO)}
                aria-label={`Keep the older server on ${hostLabelOf(p.connectionKey)}`}>Keep</button>
              <button type="button" class="now-btn" onclick={() => onAnswer(p.requestId, REPLACE_ANSWER_AFTER_WARNING)}
                aria-label={`Replace now on ${hostLabelOf(p.connectionKey)}, after warning its terminals`}>Now</button>
              <button type="button" class="replace-btn" onclick={() => onAnswer(p.requestId, REPLACE_ANSWER_WHEN_IDLE)}
                aria-label={`Drain, then replace on ${hostLabelOf(p.connectionKey)}`}>Drain</button>
            </div>
          {/if}
        </li>
      {/each}
    </ul>

    {#if upgradeOnly}
    <p class="note">Unanswered questions keep the running server; its tag then offers the upgrade again.</p>
    <div class="actions">
      <button type="button" class="later-btn" onclick={onPutOff} data-testid="replace-decide-later">
        Decide later
      </button>
      <span class="later-left">keeps the running server in {soonest}s</span>
      <span class="spacer"></span>
      {#if recommendLater}
        <button bind:this={idleRef} type="button" class="replace-btn" data-testid="upgrade-later"
          onclick={() => onAnswerAll(REPLACE_ANSWER_NO)}>{many ? 'Later for all' : 'Later'}</button>
        <button type="button" class="now-btn" data-testid="upgrade-now"
          onclick={() => onAnswerAll(REPLACE_ANSWER_YES)}>{upgradeNowLabel}</button>
      {:else}
        <button type="button" class="keep-btn" data-testid="upgrade-later"
          onclick={() => onAnswerAll(REPLACE_ANSWER_NO)}>{many ? 'Later for all' : 'Later'}</button>
        <button bind:this={idleRef} type="button" class="replace-btn" data-testid="upgrade-now"
          onclick={() => onAnswerAll(REPLACE_ANSWER_YES)}>{upgradeNowLabel}</button>
      {/if}
    </div>
    {:else}
    <p class="note">Unanswered questions keep the running server; its tab then offers Replace now.</p>
    <div class="actions">
      <button type="button" class="later-btn" onclick={onPutOff} data-testid="replace-decide-later">
        Decide later
      </button>
      <span class="later-left">keeps the older server in {soonest}s</span>
      <span class="spacer"></span>
      <button type="button" class="keep-btn" onclick={() => onAnswerAll(REPLACE_ANSWER_NO)}>
        {many ? 'Keep all' : 'Keep older server'}
      </button>
      <button type="button" class="now-btn" data-testid="replace-now" onclick={() => onAnswerAll(REPLACE_ANSWER_AFTER_WARNING)}>
        {many ? 'Replace all now' : 'Replace now'}
      </button>
      <button bind:this={idleRef} type="button" class="replace-btn" data-testid="replace-when-idle"
        onclick={() => onAnswerAll(REPLACE_ANSWER_WHEN_IDLE)}>
        {many ? 'Drain all, then replace' : 'Drain, then replace'}
      </button>
    </div>
    {/if}
  </div>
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

  .confirm-card {
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 24px 32px;
    max-width: 520px;
    width: 90%;
    max-height: 85vh;
    overflow-y: auto;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  .impact {
    margin: 4px 0 8px;
    padding-left: 18px;
    font-size: 0.85em;
    color: var(--text-primary);
  }

  h2 {
    margin: 0 0 12px;
    font-size: 1.1em;
    font-weight: 600;
    color: var(--text-primary);
  }

  .lead {
    margin: 0 0 12px;
    font-size: 0.85em;
    color: var(--text-primary);
    border-left: 3px solid var(--intent-warning);
    padding-left: 10px;
  }

  .hosts {
    list-style: none;
    margin: 0 0 12px;
    padding: 0;
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  .host {
    border: 1px solid var(--border);
    border-radius: 6px;
    padding: 8px 10px;
  }

  .host-head {
    display: flex;
    align-items: baseline;
    flex-wrap: wrap;
    gap: 0 8px;
    margin-bottom: 4px;
  }

  .host-name {
    min-width: 0;
    overflow-wrap: anywhere;
    font-weight: 600;
    color: var(--text-primary);
  }

  .host-key {
    /* On a line of its own when the host's name leaves it too little: squeezed beside a long name, the address was
       printed one letter a line, and the dialog's buttons were pages below. */
    flex: 1 1 24ch;
    min-width: min(100%, 24ch);
    font-family: var(--font-mono, monospace);
    font-weight: 600;
    font-size: 0.9em;
    color: var(--text-primary);
    overflow-wrap: anywhere;
  }

  .countdown {
    font-size: 0.75em;
    color: var(--text-muted);
    flex-shrink: 0;
  }

  .reason {
    color: var(--text-muted);
    font-size: 0.8em;
    margin: 0 0 4px;
  }

  .facts {
    margin: 0;
    font-size: 0.8em;
  }

  .facts .row {
    display: flex;
    gap: 8px;
    padding: 1px 0;
  }

  .facts dt {
    min-width: 96px;
    color: var(--text-muted);
  }

  .facts dd {
    margin: 0;
    color: var(--text-primary);
    overflow-wrap: anywhere;
  }

  .row-actions {
    display: flex;
    justify-content: flex-end;
    gap: 6px;
    margin-top: 6px;
  }

  .note {
    margin: 0 0 8px;
    font-size: 0.75em;
    color: var(--text-muted);
  }

  .actions {
    display: flex;
    flex-wrap: wrap;
    justify-content: flex-end;
    gap: 8px;
  }

  .actions .spacer {
    flex: 1;
  }

  .later-btn {
    padding: 6px 10px;
    border-radius: 4px;
    font-size: 0.9em;
    cursor: pointer;
    border: 1px solid transparent;
    background: transparent;
    color: var(--text-primary);
  }

  .later-btn:hover {
    background-color: var(--surface-hover);
  }

  /* Information beside a button, not a second button (§3.6). */
  .later-left {
    align-self: center;
    font-size: 0.75em;
    color: var(--text-muted);
    font-variant-numeric: tabular-nums;
  }

  .keep-btn, .replace-btn, .now-btn {
    padding: 6px 16px;
    border-radius: 4px;
    font-size: 0.9em;
    cursor: pointer;
    border: 1px solid var(--border);
  }

  .row-actions .keep-btn, .row-actions .replace-btn, .row-actions .now-btn {
    padding: 2px 10px;
    font-size: 0.8em;
  }

  .keep-btn {
    background-color: transparent;
    color: var(--text-primary);
  }

  .keep-btn:hover {
    background-color: var(--surface-hover);
  }

  /* The recommended choice: it waits for idle, so it is the accent, not the danger colour. */
  .replace-btn {
    background-color: var(--accent);
    color: var(--text-on-accent);
    border-color: var(--accent);
    font-weight: 500;
  }

  /* The words in the text-safe red: --intent-error is a mark colour, 4.07:1 (dark) and 4.44:1 (light) on the card and
     3.6:1 on this hover, under AA for text. --tx-error is 5.8:1 / 8.3:1 on the card. The border keeps the mark colour
     (3:1 is the bar for a control's edge). */
  .now-btn {
    background-color: transparent;
    color: var(--tx-error);
    border-color: var(--intent-error);
  }

  .now-btn:hover {
    background-color: color-mix(in srgb, var(--intent-error) 12%, transparent);
  }
</style>
