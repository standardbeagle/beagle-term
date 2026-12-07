/**
 * The phone's quick replies as one reactive value every card and the terminal view read, and the settings drawer
 * edits (`mobile-settings.ts` keeps them on the device).
 */
import { loadQuickReplies, saveQuickReplies } from './mobile-settings';

let list = $state<string[]>(loadQuickReplies());

export const quickReplies = {
  get list(): readonly string[] {
    return list;
  },
  set(next: readonly string[]): void {
    list = saveQuickReplies(next);
  }
};
