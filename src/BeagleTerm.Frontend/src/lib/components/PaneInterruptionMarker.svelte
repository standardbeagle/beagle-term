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
  import { describeGone, reopenedNote } from '$lib/utils/gone-work';
  import { hostKeyOfSessionManager } from '$lib/stores/host-recovery.svelte';
  import { processStore } from '$lib/stores/process.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { RESTART_CHOOSE_CWD, lostSessionAction, resumeLabel, type RestartChoice } from '$lib/utils/process-resume';

  interface Props {
    /** The session (a `process.*` id for a PTY) this pane is bound to. */
    sessionId: string;
    sessionManagerId?: string;
  }

  let { sessionId, sessionManagerId }: Props = $props();

  const reason = $derived(interruptions.reasonFor(sessionId));
  const entry = $derived(interruptions.entryFor(sessionId));

  /**
   * Displaces the named holder. The marker goes only once the attach is answered: it used to be
   * dismissed as the request left, so a refused takeover left a quiet pane and no reason.
   */
  async function takeOver() {
    const holder = entry?.holderClientId;
    if (!holder || busy) return;
    busy = true;
    actionFailure = null;
    try {
      const result = await processStore.takeOverProcess(sessionId, sessionManagerId ?? entry?.sessionManagerId, holder);
      if (result.ok) interruptions.dismissSession(sessionId);
      else actionFailure = result.message;
    } catch (err) {
      actionFailure = `Not taken over: ${err instanceof Error ? err.message : String(err)}`;
    } finally {
      busy = false;
    }
  }

  function retry() {
    // The reporter's own attach when it has one (the pty id-space answers `pty:foreground`, not
    // `process:attach`); otherwise the process-space path every earlier reporter used.
    if (entry?.retry) {
      entry.retry(true);
      return;
    }
    processStore.attachProcess(sessionId, sessionManagerId ?? entry?.sessionManagerId);
  }

  function dismiss() {
    // Goes through the store, not the interruptions API alone: a `daemon-restarted` marker sits
    // on a tombstone execution that must be removed with it, and the record behind it retired.
    desktopStore.dismissLostSession(sessionId);
  }

  /** The press runs a command a second time, rather than opening a shell or going on with a conversation. */
  const runsAgain = $derived(entry?.runsAgain?.(sessionId) ?? false);

  /** It ended with the computer: said in those words, and a shell is reopened rather than restarted. */
  const gone = $derived(reason === 'daemon-restarted' ? entry?.gone?.(sessionId) : undefined);
  const hostKey = $derived(hostKeyOfSessionManager(entry?.sessionManagerId ?? sessionManagerId));
  const text = $derived(!reason ? '' : gone
    ? [describeGone(gone, hostKey), entry?.detail].filter(Boolean).join(' ')
    : describeLostSession(reason, entry?.detail, entry?.lostWith, runsAgain));
  /** The shell's folder is not there to open: the user names one, starting from the one it was in. */
  const folderMissing = $derived(gone?.shell === true && gone.folder !== undefined && gone.folder !== 'there');

  /** Why the last Restart or Take over did not happen, shown under the description until the next try. */
  let actionFailure = $state<string | null>(null);
  let busy = $state(false);

  /**
   * Where the user has chosen to run a restart whose directory is not recorded and could not be
   * proven ("Restart in…"). Open while the user decides; the path is shown and editable, and
   * nothing runs until they confirm it.
   */
  let choosing = $state<{ value: string } | null>(null);

  /**
   * Resume (the program's own OSC 7577 command, as the daemon recorded it) or Restart (the recorded
   * command line): never both, and never on its own — `lostSessionAction` decides, from the entry.
   */
  const lostAction = $derived(lostSessionAction(entry && reason ? { ...entry, reason } : undefined, sessionId));
  const resumeCommand = $derived(lostAction === 'resume' ? entry?.resumeCommand?.(sessionId) : undefined);

  /** Runs the program's resume command as a fresh terminal; the tombstone goes once it started. */
  async function resume() {
    const run = entry?.resume;
    if (!run || busy) return;
    busy = true;
    actionFailure = null;
    try {
      const result = await run(sessionId);
      if (result.ok) desktopStore.dismissLostSession(sessionId);
      else actionFailure = result.message;
    } catch (err) {
      actionFailure = `Not resumed: ${err instanceof Error ? err.message : String(err)}`;
    } finally {
      busy = false;
    }
  }

  /** Whether Restart will have to ask: said on the button, so it never promises a plain restart. */
  const needsCwd = $derived(entry?.restartNeedsCwd?.(sessionId) ?? false);

  const restartLabel = $derived(gone?.shell
    ? (busy ? 'Reopening…' : needsCwd || folderMissing ? 'Reopen in…' : 'Reopen')
    : gone ? (busy ? 'Starting…' : needsCwd ? 'Run again in…' : 'Run again')
      : busy ? 'Restarting…' : needsCwd ? 'Restart in…' : runsAgain ? 'Run again' : 'Restart');

  /**
   * Runs the lost command again in this pane. The reporter's own act (it knows the command and
   * the host). Only once it says it started is the tombstone dismissed, exactly as if the user had —
   * the new block is the answer to the loss. A refusal stays here with its reason: dismissing
   * regardless is what made a refused restart vanish without a word. A refusal for want of a
   * directory (`chooseCwd`) opens the choice instead, prefilled with the reporter's suggestion.
   */
  async function restart(choice?: RestartChoice) {
    const run = entry?.restart;
    if (!run || busy) return;
    if (folderMissing && !choice) {
      choosing = { value: gone?.cwd ?? '' };
      return;
    }
    busy = true;
    actionFailure = null;
    // Read now: the entry is gone once the tombstone is dismissed.
    const reopened = gone?.shell ? reopenedNote(gone, hostKey) : undefined;
    try {
      const result = await (choice ? run(sessionId, choice) : run(sessionId));
      if (result.ok) {
        choosing = null;
        desktopStore.dismissLostSession(sessionId);
        if (reopened && result.executionId) desktopStore.noteReopened(result.executionId, reopened);
      } else if (result.chooseCwd && !choice) {
        choosing = { value: result.chooseCwd.suggested ?? '' };
      } else {
        actionFailure = result.message;
      }
    } catch (err) {
      actionFailure = `Not restarted: ${err instanceof Error ? err.message : String(err)}`;
    } finally {
      busy = false;
    }
  }

  function restartHere() {
    const cwd = choosing?.value.trim();
    if (!cwd) return;
    void restart({ cwd });
  }
</script>

{#if reason}
  <div class="pane-interruption" data-testid="pane-interruption" data-reason={reason}>
    <span class="text">{text}</span>
    {#if choosing}
      <div class="choose-cwd" data-testid="restart-cwd">
        <span class="choose-note">{gone ? 'Choose the folder to open it in.' : RESTART_CHOOSE_CWD}</span>
        <label class="choose-row">
          <span>{gone?.shell ? 'Open in' : 'Run in'}</span>
          <!-- svelte-ignore a11y_autofocus -->
          <input
            type="text"
            class="choose-input"
            data-testid="restart-cwd-input"
            spellcheck="false"
            autocomplete="off"
            autofocus
            bind:value={choosing.value}
            onkeydown={(e) => { if (e.key === 'Enter') { e.preventDefault(); restartHere(); } else if (e.key === 'Escape') choosing = null; }}
            disabled={busy}
          />
        </label>
        <span class="choose-actions">
          <button type="button" class="marker-btn" data-testid="restart-cwd-confirm" onclick={restartHere} disabled={busy || !choosing.value.trim()}>
            {gone?.shell ? (busy ? 'Reopening…' : 'Reopen here') : busy ? 'Restarting…' : 'Restart here'}
          </button>
          <button type="button" class="marker-btn" data-testid="restart-cwd-cancel" onclick={() => (choosing = null)} disabled={busy}>
            Cancel
          </button>
        </span>
      </div>
    {/if}
    {#if actionFailure}
      <span class="failure" role="alert" data-testid="restart-failure">{actionFailure}</span>
    {/if}
    <span class="actions">
      {#if lostAction === 'resume' && resumeCommand && !choosing}
        <button type="button" class="marker-btn" data-testid="resume-interruption" title={`Run ${resumeLabel(resumeCommand)}${resumeCommand.cwd ? ` in ${resumeCommand.cwd}` : ''}`} onclick={() => resume()} disabled={busy}>
          {busy ? 'Resuming…' : 'Resume'}
        </button>
      {:else if lostAction === 'restart' && !choosing}
        <button type="button" class="marker-btn" data-testid="restart-interruption" onclick={() => restart()} disabled={busy}>
          {restartLabel}
        </button>
      {/if}
      {#if reason === 'held-elsewhere' || reason === 'unverified'}
        {#if reason === 'held-elsewhere' && entry?.holderClientId}
          <button type="button" class="marker-btn" data-testid="takeover-interruption" onclick={takeOver} disabled={busy}>
            {busy ? 'Taking over…' : 'Take over'}
          </button>
        {/if}
        <button type="button" class="marker-btn" data-testid="retry-interruption" onclick={retry}>
          {entry?.detail?.startsWith('Still running.') ? 'Retry now' : 'Retry'}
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
    border: 1px solid var(--intent-warning, #b58900);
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

  .choose-cwd {
    flex-basis: 100%;
    order: 4;
    display: flex;
    flex-direction: column;
    gap: var(--spacing-xs);
  }

  .choose-row {
    display: flex;
    align-items: center;
    gap: var(--spacing-xs);
  }

  .choose-input {
    flex: 1;
    min-width: 0;
    font-family: var(--font-mono, monospace);
    font-size: inherit;
    background: var(--bg-primary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 2px 6px;
  }

  .choose-actions {
    display: flex;
    gap: var(--spacing-xs);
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
