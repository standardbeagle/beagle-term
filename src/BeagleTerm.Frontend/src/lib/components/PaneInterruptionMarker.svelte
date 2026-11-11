<script lang="ts">
  /**
   * The inline marker for a pane whose session was interrupted.
   *
   * The interruptions store has always described this surface — "an inline marker in each
   * affected pane so the specific ones are visible where the user is already looking" — and for a
   * while nothing rendered it: the only output was one grouped toast that named no session, so a
   * displaced terminal was a blank pane and a generic warning.
   *
   * Two reasons, two answers. `held-elsewhere` means the session is ALIVE in another window; the
   * useful act is to take it over, which has to name the holder it displaces because an unnamed
   * takeover is exactly what the daemon refuses. `daemon-restarted` means it is gone; the only
   * act left is to acknowledge it, which retires the layout record so the tombstone does not come
   * back on the next reload.
   *
   * `unverified` (`pty:unverified`) is the third: the session was NOT proven gone — a re-attach
   * was refused or reconnect ran out — so the only honest acts are to retry the attach and to
   * dismiss the notice. Its retry is not `process:attach`: it belongs to the pty id-space and the
   * reporter supplies its own, on the entry.
   */
  import { interruptions, describeLostSession } from '$lib/stores/interruptions.svelte';
  import { processStore } from '$lib/stores/process.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';

  interface Props {
    /** The session (a `process.*` id for a PTY) this pane is bound to. */
    sessionId: string;
    sessionManagerId?: string;
  }

  let { sessionId, sessionManagerId }: Props = $props();

  const reason = $derived(interruptions.reasonFor(sessionId));
  const entry = $derived(interruptions.entryFor(sessionId));

  function takeOver() {
    processStore.attachProcess(
      sessionId,
      sessionManagerId ?? entry?.sessionManagerId,
      undefined,
      undefined,
      entry?.holderClientId
    );
    interruptions.dismissSession(sessionId);
  }

  function retry() {
    // The reporter's own attach when it has one (the pty id-space answers `pty:foreground`, not
    // `process:attach`); otherwise the process-space path every earlier reporter used.
    if (entry?.retry) {
      entry.retry();
      return;
    }
    processStore.attachProcess(sessionId, sessionManagerId ?? entry?.sessionManagerId);
  }

  function dismiss() {
    // Goes through the store, not the interruptions API alone: a `daemon-restarted` marker sits
    // on a tombstone execution that must be removed with it, and the record behind it retired.
    desktopStore.dismissLostSession(sessionId);
  }

  /** Why the last Restart did not start, shown in place of the description until the next try. */
  let restartFailure = $state<string | null>(null);
  let restarting = $state(false);

  /**
   * Runs the lost command again in this pane. The reporter's own act (it knows the command and
   * the host). Only once it says it started is the tombstone dismissed, exactly as if the user had —
   * the new block is the answer to the loss. A refusal stays here with its reason: dismissing
   * regardless is what made a refused restart vanish without a word.
   */
  async function restart() {
    const run = entry?.restart;
    if (!run || restarting) return;
    restarting = true;
    restartFailure = null;
    try {
      const result = await run(sessionId);
      if (result.ok) desktopStore.dismissLostSession(sessionId);
      else restartFailure = result.message;
    } catch (err) {
      restartFailure = `Not restarted: ${err instanceof Error ? err.message : String(err)}`;
    } finally {
      restarting = false;
    }
  }
</script>

{#if reason}
  <div class="pane-interruption" data-testid="pane-interruption" data-reason={reason}>
    <span class="text">{describeLostSession(reason, entry?.detail)}</span>
    {#if restartFailure}
      <span class="failure" role="alert" data-testid="restart-failure">{restartFailure}</span>
    {/if}
    <span class="actions">
      {#if reason === 'daemon-restarted' && entry?.restart}
        <button type="button" class="marker-btn" data-testid="restart-interruption" onclick={restart} disabled={restarting}>
          {restarting ? 'Restarting…' : 'Restart'}
        </button>
      {/if}
      {#if reason === 'held-elsewhere' || reason === 'unverified'}
        {#if reason === 'held-elsewhere' && entry?.holderClientId}
          <button type="button" class="marker-btn" onclick={takeOver}>Take over</button>
        {/if}
        <button type="button" class="marker-btn" data-testid="retry-interruption" onclick={retry}>
          Retry
        </button>
      {/if}
      <button type="button" class="marker-btn" data-testid="dismiss-interruption" onclick={dismiss}>
        Dismiss
      </button>
    </span>
  </div>
{/if}

<style>
  .pane-interruption {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--spacing-sm);
    flex-wrap: wrap;
    padding: var(--spacing-xs) var(--spacing-sm);
    border: 1px solid var(--color-warning, #b58900);
    border-radius: 4px;
    background: var(--bg-tertiary);
    color: var(--text-primary);
    font-size: 0.85em;
  }

  .failure {
    flex-basis: 100%;
    order: 3;
    color: var(--intent-error);
  }

  .actions {
    display: flex;
    gap: var(--spacing-xs);
  }

  .marker-btn {
    background: var(--bg-secondary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 2px 8px;
    cursor: pointer;
    font: inherit;
  }

  .marker-btn:hover {
    background: var(--bg-hover, var(--bg-primary));
  }
</style>
