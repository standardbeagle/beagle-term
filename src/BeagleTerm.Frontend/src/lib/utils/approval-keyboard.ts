/**
 * The keyboard of a card that asks for an approval. The card never takes it by itself: the user goes there, and when the
 * card closes the keyboard is again where they came from.
 *
 * It goes back only once the key that answered is up. A held Enter or Escape would otherwise go on in the message box,
 * where it sends what is written there or stops the turn.
 *
 * Model: `chat-approval`.
 */
import { isTypingTarget } from './center-focus';

/** What a key pressed inside the card asks for: a choice by its number, a no, or a no with the reason in the box. */
export type CardKey = { choice: number } | 'deny' | 'deny-with-reason';

/**
 * Null for a key that means nothing to the card. No key pressed in a text field approves, and Enter on a button is that
 * button's own.
 */
export function cardKey(event: KeyboardEvent): CardKey | null {
  if (event.key === 'Escape') return 'deny';
  if (isTypingTarget(event.target as Element)) {
    return event.key === 'Enter' && !event.shiftKey && !event.isComposing ? 'deny-with-reason' : null;
  }
  const plain = !event.ctrlKey && !event.altKey && !event.metaKey && !event.repeat;
  return plain && /^[1-9]$/.test(event.key) ? { choice: Number(event.key) } : null;
}

export interface CardKeyboard {
  /** The user asked for the card: it has the keyboard now. */
  take(): void;
  /** The card closes. */
  giveBack(): void;
}

const canHaveIt = (el: HTMLElement | null): el is HTMLElement => !!el?.isConnected && !(el as Partial<HTMLButtonElement>).disabled;

/** `otherwise`: who gets the keyboard when the place it came from is gone, or cannot take it now. */
export function keyboardOf(card: HTMLElement, otherwise: () => HTMLElement | null): CardKeyboard {
  let from: HTMLElement | null = null;
  let inside = false;
  let keyDown = false;

  const outside = (el: EventTarget | null): HTMLElement | null =>
    el instanceof HTMLElement && el !== document.body && !card.contains(el) ? el : null;

  function entered(e: FocusEvent) {
    if (!inside) from = outside(e.relatedTarget);
    inside = true;
  }
  /** Only to another place: a card that is taken off the page loses it to nowhere, and that is when it goes back. */
  function left(e: FocusEvent) {
    if (outside(e.relatedTarget)) inside = false;
  }
  const pressed = () => { keyDown = true; };
  const released = () => { keyDown = false; };

  card.addEventListener('focusin', entered);
  card.addEventListener('focusout', left);
  card.addEventListener('keydown', pressed, true);
  card.addEventListener('keyup', released, true);

  return {
    take() {
      if (!inside) from = outside(document.activeElement);
      inside = true;
      card.focus({ preventScroll: true });
    },
    giveBack() {
      card.removeEventListener('focusin', entered);
      card.removeEventListener('focusout', left);
      card.removeEventListener('keydown', pressed, true);
      card.removeEventListener('keyup', released, true);
      if (!inside) return;
      inside = false;
      const back = () => {
        window.removeEventListener('keyup', back, true);
        window.removeEventListener('blur', back);
        // The user went somewhere else meanwhile.
        if (outside(document.activeElement)) return;
        (canHaveIt(from) ? from : otherwise())?.focus({ preventScroll: true });
      };
      if (!keyDown) return back();
      window.addEventListener('keyup', back, true);
      window.addEventListener('blur', back);
    }
  };
}
