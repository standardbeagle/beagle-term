/**
 * Where a key typed into the command input goes in the moments after a submit (CommandInput `typingAhead`).
 *
 * The field shows the FOREGROUND's text. A submit whose program comes to the front makes that program the
 * foreground while the field is still on screen, so a key typed then was written to the program's own empty
 * buffer, which nothing reads; the hand-over takes the submitter's text (center-focus takeSubmitted). Such a key
 * is kept for the submitter instead, for {@link SPAWN_SETTLE_MS} after the submit.
 */
import { SPAWN_SETTLE_MS } from '$lib/stores/center-focus.svelte';

export interface TypingAhead {
  /** The process the command was submitted from. */
  processId: string;
  desktopId: string;
  /** `Date.now()` at the submit. */
  at: number;
  /** centerFocus.userAskedSeq at the submit. */
  asked: number;
}

export interface TypingAheadNow {
  /** The desktop's foreground process now. */
  front: string | undefined;
  /** The text the foreground's buffer holds now. */
  frontInput: string;
  /** The desktop the field belongs to. */
  desktopId: string | undefined;
  now: number;
  /** centerFocus.userAskedSeq now: the user asked for the keyboard somewhere when it moved on. */
  asked: number;
}

/**
 * `submitter`: the key belongs to the submitter's text. `own`: it is the foreground's, as usual. `spent`: the same,
 * and the submit no longer takes keys.
 */
export type TypingAheadVerdict = 'submitter' | 'own' | 'spent';

export function typingAheadVerdict(ahead: TypingAhead | null, s: TypingAheadNow): TypingAheadVerdict {
  if (!ahead || !s.front || s.front === ahead.processId) return 'own';
  if (s.now - ahead.at > SPAWN_SETTLE_MS || s.desktopId !== ahead.desktopId) return 'spent';
  // The user went somewhere since the submit (a session picked, a pane chosen): the new front is where they went,
  // not the submit's program, and its keys are its own. Kept for the submitter, a command typed into a shell just
  // opened went into the previous shell's buffer and the field was emptied under the user.
  if (s.asked !== ahead.asked) return 'spent';
  if (s.frontInput !== '') return 'own';
  return 'submitter';
}
