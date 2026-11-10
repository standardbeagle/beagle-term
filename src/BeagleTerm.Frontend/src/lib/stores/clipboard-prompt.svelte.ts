/**
 * The "a program wants your clipboard" question. One at a time: a second request while one is on
 * screen is refused rather than queued, so a program looping on OSC 52 cannot bury the user in
 * dialogs or have a later one approved by a stray click on the first.
 */
import type { ClipboardConfirm } from '$lib/utils/clipboard-policy';

export const CLIPBOARD_PREVIEW_CHARS = 600;

interface Pending extends ClipboardConfirm {
  resolve: (allowed: boolean) => void;
}

let pending = $state<Pending | null>(null);

export const clipboardPrompt = {
  get current(): (ClipboardConfirm & { preview?: string; truncated: boolean }) | null {
    if (!pending) return null;
    const text = pending.text;
    return {
      kind: pending.kind,
      text,
      preview: text?.slice(0, CLIPBOARD_PREVIEW_CHARS),
      truncated: (text?.length ?? 0) > CLIPBOARD_PREVIEW_CHARS
    };
  },
  /** Resolves true only if the user allows it. */
  ask(c: ClipboardConfirm): Promise<boolean> {
    if (pending) return Promise.resolve(false);
    return new Promise<boolean>((resolve) => {
      pending = { ...c, resolve };
    });
  },
  answer(allowed: boolean): void {
    const p = pending;
    pending = null;
    p?.resolve(allowed);
  }
};
