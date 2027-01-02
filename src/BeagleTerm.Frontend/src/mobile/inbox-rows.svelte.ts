import { flushSync } from 'svelte';
import type { Post } from '$lib/stores/post-model';
import type { HeldSend, TypingOutcome } from './typing';
import { ownActs } from '$lib/utils/question-hold.svelte';

/** A card's reply went in without its Enter. */
const NOT_SUBMITTED = 'Typed, but its Enter did not take. Open the terminal and press Enter.';

export interface RowStatus {
  busy: boolean;
  error: string | null;
  /** Someone answered it first, on another client: where, in words (no error). */
  settled?: string | null;
  /** The error says how the question posted at that moment ended: it is not shown on one asked since under the same id. */
  endedAsk?: { id: string; postedAt: Post['postedAt'] };
  /** A send refused because a window has the terminal open: what "Type anyway" repeats (`typing.ts`). */
  held?: HeldSend | null;
}

export type InboxRows = ReturnType<typeof createInboxRows>;

/** What this page holds of each row by its key: the act on its way or its refusal, and what is typed and not sent. */
export function createInboxRows(stopped: () => boolean) {
  let rowStatus = $state<Record<string, RowStatus>>({});
  /** What is typed on a row and not sent yet. Held here, not in the row: a post that stops asking moves section. */
  let drafts = $state<Record<string, string>>({});

  function setRow(key: string, status: RowStatus | null): void {
    // Busy is this page's own act on the row: what comes next may follow it at once (question-hold).
    if (status?.busy) ownActs.mark(key);
    else if (status?.error) ownActs.undo(key);
    if (status) rowStatus = { ...rowStatus, [key]: status };
    else {
      const { [key]: _gone, ...rest } = rowStatus;
      rowStatus = rest;
    }
  }

  function setDraft(key: string, text: string): void {
    if (text) drafts = { ...drafts, [key]: text };
    else if (key in drafts) {
      const { [key]: _gone, ...rest } = drafts;
      drafts = rest;
    }
  }

  function settleInput(rowKey: string, error: string | null): string | null {
    if (stopped()) return null;
    setRow(rowKey, error ? { busy: false, error } : null);
    flushSync();
    return error;
  }

  /** Types into a terminal from its card, the row busy meanwhile. Resolves to the refusal in words, or null. */
  async function typeFrom(rowKey: string, send: () => Promise<TypingOutcome>): Promise<string | null> {
    if (rowStatus[rowKey]?.busy) return null;
    setRow(rowKey, { busy: true, error: null });
    const outcome = await send();
    if (stopped()) return null;
    // Typed without its Enter is said too: the card has no Enter key, the terminal has.
    const error = outcome.kind === 'sent' ? null : outcome.kind === 'not-submitted' ? NOT_SUBMITTED : outcome.text;
    setRow(rowKey, error ? { busy: false, error, held: outcome.held } : null);
    flushSync();
    return error;
  }

  return {
    status: (key: string): RowStatus | undefined => rowStatus[key],
    draft: (key: string): string => drafts[key] ?? '',
    setRow, setDraft, settleInput, typeFrom
  };
}
