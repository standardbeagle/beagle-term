/**
 * tests/Statewalk/models/window/chat-message-box.kdl against the message box's own keyboard rules (message-box-keyboard.ts) and those
 * of a card that asks for something (approval-keyboard.ts). The chat is drawn with bare elements; the box is disabled and enabled here,
 * as ChatComposer.svelte does, and this plays the user.
 */
import { keyboardOf, type CardKeyboard } from '$lib/utils/approval-keyboard';
import { messageBoxKeyboard, messageBoxOf } from '$lib/utils/message-box-keyboard';
import type { Scenario } from './scenarios';

export const fixture = 'a-chat-the-user-opened-that-still-starts';

export function start(): Scenario {
  const chat = document.createElement('div');
  const area = document.createElement('div');
  const box = document.createElement('textarea');
  const elsewhere = document.createElement('textarea');
  const reason = document.createElement('textarea');
  chat.tabIndex = -1;
  area.className = 'input-area';
  box.disabled = true;
  area.append(box);
  chat.append(area);
  document.body.replaceChildren(chat, elsewhere);
  const keyboard = messageBoxKeyboard(box, chat);
  box.addEventListener('focus', () => keyboard.focused());
  box.addEventListener('blur', (e) => keyboard.blurred(e.relatedTarget));
  messageBoxOf(chat)!.focus();

  let card: { root: HTMLElement; keyboard: CardKeyboard } | null = null;
  /** Where the user put the keyboard last, when it was not in the chat's own box or frame. */
  let went: 'elsewhere' | 'mid-sentence' | null = null;

  function closeCard(answered: boolean) {
    const { root, keyboard: own } = card!;
    card = null;
    root.remove();
    own.giveBack(answered);
  }

  const actions: Record<string, () => void> = {
    opens() { box.disabled = false; keyboard.opened(); },
    closes() { box.disabled = true; keyboard.closed(); },
    leave() { went = 'elsewhere'; elsewhere.focus(); },
    comeBack() { went = null; messageBoxOf(chat)!.focus(); },
    comeBackWhileClosed() { actions.comeBack(); },
    writeReason() {
      const root = document.createElement('div');
      root.append(reason);
      chat.prepend(root);
      card = { root, keyboard: keyboardOf(root, chat, () => messageBoxOf(chat)) };
      reason.focus();
    },
    answer() { closeCard(true); },
    answerWhileClosed() { closeCard(true); },
    withdraw() { went = 'mid-sentence'; closeCard(false); }
  };

  return {
    perform(action) {
      actions[action]?.();
      return action in actions;
    },
    observe(instance) {
      if (instance === 'box') return box.disabled ? 'Closed' : 'Open';
      if (instance !== 'keyboard') throw new Error(`no instance '${instance}'`);
      switch (document.activeElement) {
        case box: return went === 'elsewhere' ? 'TakenFromElsewhere' : went === 'mid-sentence' ? 'InBoxMidSentence' : 'InBox';
        case chat: return went === 'mid-sentence' ? 'OnFrameMidSentence' : 'OnFrame';
        case reason: return 'InReason';
        case elsewhere: return 'Elsewhere';
        default: return 'Nowhere';
      }
    }
  };
}
