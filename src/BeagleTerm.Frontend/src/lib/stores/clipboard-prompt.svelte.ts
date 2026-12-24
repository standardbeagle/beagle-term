/**
 * The "a program wants your clipboard" question. One at a time: a second request while one is on
 * screen is refused rather than queued, so a program looping on OSC 52 cannot bury the user in
 * dialogs or have a later one approved by a stray click on the first.
 *
 * Where it is asked is question-placement.ts's rule, decided once when the question arrives: a
 * terminal the user can see is asked IN PLACE — a card on that terminal, its pane's ring lit
 * (needs-input, held here until the answer), nothing over the window and nothing taking the keyboard
 * from wherever the user is typing. A terminal that is not on screen gets the dialog, as before.
 */
import type { ClipboardConfirm } from '$lib/utils/clipboard-policy';
import { placeQuestion, type QuestionPlacement } from '$lib/utils/question-placement';
import { processActivity } from './process-activity.svelte';

export const CLIPBOARD_PREVIEW_CHARS = 600;

/** The terminal asking: its element (where the card goes) and its daemon process id (whose ring lights). */
export interface ClipboardAsker {
  el: Element;
  activityId?: string | null;
}

interface Pending extends ClipboardConfirm {
  resolve: (allowed: boolean) => void;
  placement: QuestionPlacement;
  asker: ClipboardAsker | null;
  /** The activity id this question holds at needs-input, released with the answer. */
  held: string | null;
}

export interface ClipboardQuestion extends ClipboardConfirm {
  preview?: string;
  truncated: boolean;
  placement: QuestionPlacement;
  /** The asking terminal's element, for an in-place card to sit on. */
  askerEl: Element | null;
}

let pending = $state<Pending | null>(null);

export function clipboardEvidence(kind: ClipboardConfirm['kind']): string {
  return kind === 'read' ? 'Asking to read your clipboard' : 'Asking to set your clipboard';
}

export const clipboardPrompt = {
  get current(): ClipboardQuestion | null {
    if (!pending) return null;
    const text = pending.text;
    return {
      kind: pending.kind,
      text,
      preview: text?.slice(0, CLIPBOARD_PREVIEW_CHARS),
      truncated: (text?.length ?? 0) > CLIPBOARD_PREVIEW_CHARS,
      placement: pending.placement,
      askerEl: pending.asker?.el ?? null
    };
  },
  /** Resolves true only if the user allows it. `asker`: the terminal asking, when known. */
  ask(c: ClipboardConfirm, asker?: ClipboardAsker | null): Promise<boolean> {
    if (pending) return Promise.resolve(false);
    const placement = placeQuestion(asker?.el);
    const held = placement === 'in-place' && asker?.activityId ? asker.activityId : null;
    return new Promise<boolean>((resolve) => {
      pending = { ...c, resolve, placement, asker: asker ?? null, held };
      if (held) processActivity.hold(held, clipboardEvidence(c.kind), crypto.randomUUID());
    });
  },
  answer(allowed: boolean): void {
    const p = pending;
    pending = null;
    if (p?.held) processActivity.release(p.held);
    p?.resolve(allowed);
  }
};
