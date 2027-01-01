/**
 * tests/Statewalk/models/window/chat-draft.kdl against the message box's own keeper (chat-drafts.ts). The box is a string here and
 * the host a map; this plays ChatComposer.svelte, which tells the keeper what is in the box, and the user.
 */
import { chatDraft, KEEP_AFTER_MS, type ChatDraft } from '$lib/stores/chat-drafts';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'a-chat-with-an-empty-message-box';

export function start({ passTime }: ScenarioHost): Scenario {
  const kept = new Map<string, string>();
  let id = 'chat-1';
  let box = '';
  /** What the user wrote last, wherever it is now. */
  let wrote = '';
  let words = 0;
  let draft: ChatDraft | null = null;
  /** What the user had written when the window went. */
  let leftWith = '';
  let ended = false;
  /** The window is back, and its question for the kept text waits. */
  let asked: (() => void) | null = null;
  /** The user wrote after coming back and before the answer. */
  let first = false;

  /** The host's answer: at once, or when the model says so. */
  const reply = <T>(value: T, hold: boolean) => new Promise<T>((done) => {
    if (hold) asked = () => { asked = null; done(value); };
    else done(value);
  });

  function bind(from?: string) {
    draft = chatDraft({
      read: (chat) => reply(kept.get(chat) ?? null, kept.has(chat) && !from),
      write: (chat, text) => { kept.set(chat, text); },
      forget: (chat) => { kept.delete(chat); }
    }, id, { text: box, from }, (text) => { box = text; });
  }

  const put = (text: string) => { box = text; draft!.holds(text); };
  bind();

  const actions: Record<string, () => void> = {
    type() { wrote = `text ${++words}`; first = asked !== null; put(wrote); },
    pause() { passTime(KEEP_AFTER_MS); },
    send() { put(''); },
    leave() {
      leftWith = asked ? wrote : box;
      draft!.stop(false);
      draft = asked = null;
      box = '';
    },
    comeBack() { bind(); },
    answer() { asked!(); },
    restart() {
      draft!.stop(false);
      const from = id;
      id = `chat-${++words}`;
      bind(from);
    },
    end() { draft!.stop(true); draft = null; box = ''; ended = true; }
  };

  return {
    perform(action) {
      actions[action]?.();
      return action in actions;
    },
    observe() {
      const there = [...kept.values()];
      if (ended) return there.length ? 'SentAndKept' : 'Ended';
      if (!draft && leftWith) return there.includes(leftWith) ? 'Away' : 'Lost';
      if (!draft) return there.length ? 'SentAndKept' : 'AwayBlank';
      if (asked) return first ? 'TypedFirst' : 'Returning';
      if (!box) return there.length ? 'SentAndKept' : 'Blank';
      if (box !== wrote) return 'Replaced';
      return kept.get(id) === box ? 'Kept' : 'Typed';
    }
  };
}
