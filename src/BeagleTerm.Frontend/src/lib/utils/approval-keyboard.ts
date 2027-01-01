/**
 * The keyboard of a card that asks for an approval or an answer. The card never takes it by itself: the user goes there, and when the
 * card closes the keyboard is again where they came from.
 *
 * It goes back only once the key that answered is up. A held Enter or Escape would otherwise go on in the message box,
 * where it sends what is written there or stops the turn.
 *
 * Model: `chat-approval`.
 */
import { isTypingTarget } from './center-focus';
import { keepOutOfMessageBox } from './message-box-keyboard';

/** What a key pressed inside the card asks for: a choice by its number, a no, or a no with the reason in the box. */
export type CardKey = { choice: number } | 'deny' | 'deny-with-reason';

/** The key belongs to an input method that is putting a character together; WebKit says so only by the number 229. */
export const isComposing = (event: KeyboardEvent): boolean => event.isComposing || event.keyCode === 229;

/**
 * Null for a key that means nothing to the card. No key pressed in a text field approves, and Enter on a button is that
 * button's own.
 */
export function cardKey(event: KeyboardEvent): CardKey | null {
  if (isComposing(event)) return null;
  if (event.key === 'Escape') return 'deny';
  if (isTypingTarget(event.target as Element)) {
    return event.key === 'Enter' && !event.shiftKey ? 'deny-with-reason' : null;
  }
  const plain = !event.ctrlKey && !event.altKey && !event.metaKey && !event.repeat;
  return plain && /^[1-9]$/.test(event.key) ? { choice: Number(event.key) } : null;
}

export interface CardKeyboard {
  /** The user asked for the card: it has the keyboard now. */
  take(): void;
  /**
   * The card closes, `answered` here or not. The keyboard of a user in the middle of a reason goes to the chat and not to its
   * message box, where the rest of the sentence and its Enter would be sent to the agent.
   */
  giveBack(answered: boolean): void;
}

const canHaveIt = (el: HTMLElement | null): el is HTMLElement => !!el?.isConnected && !(el as Partial<HTMLButtonElement>).disabled;

/** `otherwise`: who gets the keyboard when the place it came from is gone, or cannot take it now. `chat`: no text field. */
export function keyboardOf(card: HTMLElement, chat: HTMLElement | null, otherwise: () => HTMLElement | null): CardKeyboard {
  let from: HTMLElement | null = null;
  let inside = false;
  let keyDown = false;
  let writing = false;

  const outside = (el: EventTarget | null): HTMLElement | null =>
    el instanceof HTMLElement && el !== document.body && !card.contains(el) ? el : null;

  function entered(e: FocusEvent) {
    if (!inside) from = outside(e.relatedTarget);
    inside = true;
    writing = isTypingTarget(e.target as Element);
  }
  /** Only to another place: a card that is taken off the page loses it to nowhere, and that is when it goes back. */
  function left(e: FocusEvent) {
    if (!outside(e.relatedTarget)) return;
    inside = false;
    // Its keyup comes there.
    keyDown = false;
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
    giveBack(answered) {
      card.removeEventListener('focusin', entered);
      card.removeEventListener('focusout', left);
      card.removeEventListener('keydown', pressed, true);
      card.removeEventListener('keyup', released, true);
      if (!inside) return;
      inside = false;
      if (writing && !answered) return chat ? keepOutOfMessageBox(chat) : undefined;
      const back = () => {
        window.removeEventListener('keyup', back, true);
        window.removeEventListener('blur', back);
        // The user went somewhere else meanwhile.
        if (outside(document.activeElement)) return;
        // The chat's frame only stood in for a message box that was closed, and may have opened since.
        const place = canHaveIt(from) && from !== chat ? from : (otherwise() ?? (from === chat ? chat : null));
        place?.focus({ preventScroll: true });
      };
      if (!keyDown) return back();
      window.addEventListener('keyup', back, true);
      window.addEventListener('blur', back);
    }
  };
}
