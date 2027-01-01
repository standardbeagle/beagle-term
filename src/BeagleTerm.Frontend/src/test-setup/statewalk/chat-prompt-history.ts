/** tests/Statewalk/models/window/chat-prompt-history.kdl against the message box's own walk (chat-prompt-history.ts). */
import { promptWalk } from '$lib/stores/chat-prompt-history';
import type { Scenario } from './scenarios';

export const fixture = 'two-earlier-prompts-and-an-empty-box';

export function start(): Scenario {
  const prompts = ['newest', 'oldest'];
  const walk = promptWalk(() => prompts);
  let box = '';
  let own = false;
  const actions: Record<string, () => void> = {
    up() { box = walk.older(box) ?? box; },
    down() { box = walk.newer(box) ?? box; },
    write() { box += ' and more'; own = true; },
    clear() { box = ''; own = false; }
  };
  return {
    perform(action) {
      actions[action]?.();
      return action in actions;
    },
    observe() {
      if (!box) return 'Empty';
      if (!prompts.includes(box)) return 'Own';
      if (own) return 'Overwritten';
      return box === 'newest' ? 'Newest' : 'Oldest';
    }
  };
}
