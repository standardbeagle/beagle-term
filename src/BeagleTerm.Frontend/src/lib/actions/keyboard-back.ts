import { keyboardOf } from '$lib/utils/approval-keyboard';
import { messageBoxOf } from '$lib/utils/message-box-keyboard';
import { ownActs } from '$lib/utils/question-hold.svelte';

/** For the card of a question an agent asks in its chat (`asked`, its id): when the card goes, the keyboard is back where the user came from. */
export function keyboardBack(card: HTMLElement, asked: string) {
  const chat = card.closest<HTMLElement>('.ai-chat');
  const keyboard = keyboardOf(card, chat, () => messageBoxOf(chat));
  return { destroy: () => keyboard.giveBack(ownActs.has(asked)) };
}
