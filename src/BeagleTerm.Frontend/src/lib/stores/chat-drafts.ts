/**
 * What is written in a chat's message box and not sent: kept by the window's host under the chat's own id, so that it is there
 * again after a reload, a closed window and a restart of the agent. Attached files are not kept. One {@link chatDraft} per
 * bound chat; the composer tells it what is in the box.
 */
import { send } from './messages';
import { loadUiPrefs } from './ui-prefs';

/** A pause in the typing. */
export const KEEP_AFTER_MS = 400;
/** The host drops drafts nobody came back to by this prefix (UiPreferencesHandler). */
const KEY = 'chat.draft.';
/** Of a longer message the start is kept, and the box says so. */
export const MAX_DRAFT_CHARS = 50_000;

export interface DraftKeep {
  /** Null when there is none, undefined when nobody could say. */
  read(chat: string, signal: AbortSignal): Promise<string | null | undefined>;
  write(chat: string, text: string): void;
  forget(chat: string): void;
}

export const hostDrafts: DraftKeep = {
  async read(chat, signal) {
    let text: string | null = null;
    const answered = await loadUiPrefs([KEY + chat], (_, value) => { text = value; }, { signal, label: 'ChatDraft' });
    return answered ? text : undefined;
  },
  write: (chat, text) => { send('ui:pref:set', { key: KEY + chat, value: text }); },
  forget: (chat) => { send('ui:pref:delete', { key: KEY + chat }); }
};

export interface ChatDraft {
  /** The box holds this now, whoever put it there. Empty: it was sent or deleted. */
  holds(text: string): void;
  /** Keeps it now: the page may go. */
  flush(): void;
  /** @param ended The chat is over for good, and what was written in it with it. */
  stop(ended: boolean): void;
}

/**
 * @param from The chat this one goes on for: its draft moves here.
 * @param show Puts a kept draft in the box, which is empty.
 */
export function chatDraft(
  keep: DraftKeep, chat: string, now: { text: string; from?: string }, show: (text: string) => void
): ChatDraft {
  let text = '';
  let timer: ReturnType<typeof setTimeout> | null = null;
  const reading = new AbortController();
  /** What was kept has been looked at. Until then an empty box is no reason to throw it away. */
  let known = false;
  /** What is kept is this box's own: that is thrown away with it, whatever the look at it said. */
  let written = false;

  function flush() {
    if (timer === null) return;
    clearTimeout(timer);
    timer = null;
    written = true;
    keep.write(chat, text.slice(0, MAX_DRAFT_CHARS));
  }

  function holds(next: string) {
    if (next === text) return;
    text = next;
    if (timer !== null) clearTimeout(timer);
    timer = next ? setTimeout(flush, KEEP_AFTER_MS) : null;
    if (!next && (known || written)) keep.forget(chat);
  }

  async function read() {
    const own = await keep.read(chat, reading.signal);
    const moved = own === null && now.from ? await keep.read(now.from, reading.signal) : null;
    if (reading.signal.aborted || own === undefined || moved === undefined) return;
    known = true;
    const kept = own || moved;
    // Typed meanwhile: that is what the user wants to say now.
    if (kept && !text) {
      text = kept;
      if (moved || written) keep.write(chat, kept);
      show(kept);
    }
    if (now.from) {
      flush(); // under this chat's id first: at no time is it under neither
      keep.forget(now.from);
    }
  }

  holds(now.text);
  void read();

  return {
    holds,
    flush,
    stop(ended) {
      reading.abort();
      if (!ended) { flush(); return; }
      if (timer !== null) clearTimeout(timer);
      timer = null;
      keep.forget(chat);
    }
  };
}
