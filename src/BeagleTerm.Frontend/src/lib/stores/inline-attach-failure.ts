/**
 * An inline terminal whose `process:attach` failed without proving the process gone.
 *
 * Only the named host's structured not-found is proof (`ProcessHandler.HandleProcessAttachAsync`,
 * `SessionRoute.IsKnown`); InlinePtyTerminal ends the block on that. Everything else — a busy or
 * unreachable host, an older daemon's bare text, or a "Process … not found" from the LOCAL daemon
 * answering for a manager id the backend no longer knows — says nothing about the process, which
 * is very likely still running where it was.
 *
 * Such a failure used to be a red `Could not attach: …` line written into the block, which then
 * stayed open and live-looking for good: no Retry, no Dismiss, nothing on the dock card, and in a
 * pane where another terminal filled the view (a docked terminal comes up full screen) it sat
 * hidden until the user pressed Standard. The restart contract (AGENTS.md "A restart is not an
 * exit") already has the answer for "could not verify": an `unverified` interruption. So that is
 * what this is — the block keeps its last screen and its record; its own pane marker offers Retry
 * and Dismiss (which retires the record and ends the block); the owner process's dock card shows
 * it; and it is retried quietly first, since the usual cause (a reattach racing a reconnect's
 * rebind) heals on the next attempt.
 *
 * Recovery is on evidence only: a `process:attached` for the process clears it.
 */
import { on } from '$lib/stores/messages';
import { interruptions } from '$lib/stores/interruptions.svelte';

export interface InlineAttachFailureDeps {
  /** The desktop process whose pane holds this block. */
  ownerOf(executionId: string): string | undefined;
  /** The session manager the process is bound to now (processStore's binding). */
  sessionManagerOf(processId: string): string | undefined;
  /** Attaches again: the mounted block's own resync when it has one, else a store attach. */
  reattach(processId: string): void;
  /** Ends the block without an exit code (the user's Dismiss). */
  endBlock(executionId: string): void;
  /** Retires the block's restore record (the user's Dismiss). */
  forgetRecord(processId: string): void;
}

export function createInlineAttachFailure(deps: InlineAttachFailureDeps) {
  /** True when a report was made (or one was already standing for this process). */
  function report(executionId: string, processId: string, error: string): boolean {
    if (!processId) return false;
    // Already being recovered, or already on screen: a quiet retry that fails comes back here.
    if (interruptions.isRecovering(processId) || interruptions.reasonFor(processId)) return true;
    interruptions.report({
      sessionManagerId: deps.sessionManagerOf(processId) ?? '',
      sessionIds: [processId],
      reason: 'unverified',
      what: 'terminal',
      detail: error,
      ownerProcessId: deps.ownerOf(executionId),
      retry: () => deps.reattach(processId),
      // Could not verify is not dead, so nothing here deletes the record — the user's Dismiss
      // does (the restore contract: an `unverified` interruption's Dismiss is what retires it).
      retire: (sessionId) => {
        deps.endBlock(executionId);
        deps.forgetRecord(sessionId);
      },
      recoverQuietly: true
    });
    return true;
  }

  function subscribe(): (() => void)[] {
    return [
      on<{ processId?: string }>('process:attached', (payload) => {
        if (payload?.processId) interruptions.clearSession(payload.processId);
      })
    ];
  }

  return { report, subscribe };
}
