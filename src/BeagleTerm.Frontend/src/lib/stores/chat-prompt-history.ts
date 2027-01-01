/**
 * What the user sent to agents in one folder of one host, newest first: walked with the arrows from an empty message box, and
 * searched. The window's host keeps it, so it is there in the next chat and after a reload.
 */
import { send } from './messages';
import { loadUiPrefs } from './ui-prefs';

const KEY = 'chat.prompts.';
export const MAX_PROMPTS = 100;
/** A pasted log is no prompt anybody walks back to, and a few of them would push all others out. */
export const MAX_PROMPT_CHARS = 4_000;
const MAX_CHARS = 60_000;

/** The list with one more prompt: once each, the newest first, and no more than is kept. */
export function withPrompt(list: readonly string[], prompt: string): string[] {
  if (!prompt || prompt.length > MAX_PROMPT_CHARS) return [...list];
  let room = MAX_CHARS;
  return [prompt, ...list.filter((p) => p !== prompt)].slice(0, MAX_PROMPTS).filter((p) => (room -= p.length) >= 0);
}

/** Those with every word of the text in them, newest first. */
export function searchPrompts(list: readonly string[], text: string): string[] {
  const words = text.toLowerCase().split(/\s+/).filter(Boolean);
  return list.filter((p) => { const at = p.toLowerCase(); return words.every((w) => at.includes(w)); });
}

function parse(value: string | null): string[] {
  try {
    const list: unknown = JSON.parse(value ?? '[]');
    return Array.isArray(list) ? list.filter((p): p is string => typeof p === 'string') : [];
  } catch { return []; }
}

export interface PromptHistory {
  readonly list: readonly string[];
  /** Reads it again: another window may have added to it. */
  load(signal: AbortSignal): Promise<void>;
  add(prompt: string): Promise<void>;
}

export function createPromptHistory(host: string, folder: string): PromptHistory {
  const key = `${KEY}${host}\n${folder}`;
  let list: string[] = [];
  let adding: Promise<void> = Promise.resolve();
  const read = async (signal: AbortSignal) => {
    let stored: string[] = [];
    return (await loadUiPrefs([key], (_, value) => { stored = parse(value); }, { signal, label: 'PromptHistory' })) ? stored : null;
  };
  return {
    get list() { return list; },
    async load(signal) {
      const stored = await read(signal);
      if (stored) list = stored;
    },
    add(prompt) {
      list = withPrompt(list, prompt);
      // One after the other, and onto what is stored: this list may be older than what another chat of the folder added.
      adding = adding.then(async () => {
        const stored = await read(new AbortController().signal);
        if (!stored) return; // written blind, it would replace what nobody could read
        list = withPrompt(stored, prompt);
        send('ui:pref:set', { key, value: JSON.stringify(list) });
      });
      return adding;
    }
  };
}

/**
 * The arrows in the message box. They walk only from an empty box, and on from a prompt they put there and nobody changed:
 * what the user wrote is never replaced.
 */
export function promptWalk(prompts: () => readonly string[]) {
  let at = -1;
  let shown: string | null = null;
  const show = (index: number) => {
    at = index;
    shown = index < 0 ? null : prompts()[index];
    return shown ?? '';
  };
  return {
    /** What the box shows after this arrow, or null: the key is the box's own. */
    older(text: string): string | null {
      if (text && text !== shown) return null;
      if (!text) at = -1;
      return at + 1 < prompts().length ? show(at + 1) : shown;
    },
    newer(text: string): string | null {
      return shown !== null && text === shown ? show(at - 1) : null;
    },
    /** A prompt was sent: the next arrow starts at the newest again. */
    reset() { show(-1); }
  };
}
