/**
 * The keyboard of a chat's message box. The box closes while nobody can write in it (a chat still starting, a turn of an agent
 * without a queue), and the browser then drops the keyboard to the page: the chat's frame holds it meanwhile, where Ctrl+C and
 * Escape work, and the box has it again once it opens. Someone who went elsewhere is left there.
 *
 * Model: `chat-message-box`.
 */
import { focusIsIdle } from './center-focus';

const FOCUS = { preventScroll: true };

/** Where the user writes in a chat: its message box, or the chat itself while the box is closed. */
export const messageBoxOf = (chat: HTMLElement | null): HTMLElement | null =>
  chat?.querySelector<HTMLTextAreaElement>('.input-area textarea:not(:disabled)') ?? chat;

/** Chats whose frame has the keyboard of someone who still writes a text meant for something else. */
const midSentence = new WeakSet<HTMLElement>();

/** What the user was writing in is gone: the chat has the keyboard, and its message box does not get the rest of the sentence. */
export function keepOutOfMessageBox(chat: HTMLElement): void {
  chat.focus(FOCUS);
  midSentence.add(chat);
  chat.addEventListener('focusout', () => midSentence.delete(chat), { once: true });
}

export interface MessageBoxKeyboard {
  focused(): void;
  blurred(to: EventTarget | null): void;
  /** The box is disabled now. */
  closed(): void;
  /** The box can be written in again. */
  opened(): void;
}

export function messageBoxKeyboard(box: HTMLTextAreaElement, chat: HTMLElement): MessageBoxKeyboard {
  /** It had the keyboard, and lost it only to being disabled. */
  let had = false;
  return {
    focused() { had = true; },
    blurred(to) { if (to || !box.disabled) had = false; },
    closed() {
      // Only when the box had it: a restore that replays a conversation, or an agent's own turn, takes it from nobody.
      const active = document.activeElement;
      if (active === box || (had && focusIsIdle(active))) chat.focus(FOCUS);
    },
    opened() {
      // Text selected in the transcript is about to be copied: moving the keyboard would drop it.
      const selecting = !!window.getSelection()?.toString();
      if (document.activeElement === chat && !midSentence.has(chat) && !selecting) box.focus(FOCUS);
    }
  };
}
