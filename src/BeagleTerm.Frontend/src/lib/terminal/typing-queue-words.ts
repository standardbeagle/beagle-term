/** The words for typing that has not arrived, one copy for the window and the phone. The queue decides; this only says it. */
import type { AskWhy, TypingQueueView } from './typing-queue';

export interface TypingWords {
  /** Says the same as the words, for the eye. */
  mark: string;
  tone: 'late' | 'waiting' | 'ask';
  /** "18 keys waiting to send", without how long: a screen reader hears it when it changes meaning, not every second. */
  said: string;
  /** ", 8 s", or nothing. */
  age: string;
  /** The panel's heading and the sentence under it. */
  title: string;
  detail: string;
  /** The button that sends it now, or null where nothing may be sent. */
  send: string | null;
}

const keys = (n: number) => `${n} ${n === 1 ? 'key' : 'keys'}`;

function ageOf(ms: number): string {
  const s = Math.floor(ms / 1000);
  return s < 1 ? '' : s < 60 ? `${s} s` : `${Math.floor(s / 60)} min`;
}

function asked(why: AskWhy, ago: string, program: string): string {
  const typed = ago ? `You typed this ${ago} ago.` : 'You typed this a moment ago.';
  switch (why) {
    case 'editing': return 'Nothing goes out while you change it.';
    case 'broughtBack': return 'Your text is back. It goes out when you say so.';
    case 'ended': return `${typed} ${program} has ended since.`;
    case 'elsewhere': return `${typed} Since then another program came to the front, or this one asks something.`;
    case 'long': return typed;
    case 'away': return `${typed} The link was away meanwhile, and which program is in front now cannot be told.`;
    case 'unknown': return `${typed} The link broke before the terminal confirmed it.`;
    case 'full': return 'There is no room for more here. Send it, change it or throw it away.';
    case 'refused': return `${typed} The terminal did not take it.`;
  }
}

/** `program`: its name, as the header shows it. */
export function typingWords(view: TypingQueueView, program: string, now: number): TypingWords {
  const ago = view.since === null ? '' : ageOf(now - view.since);
  const age = ago ? `, ${ago}` : '';
  const extra = [
    view.refused ? `${keys(view.refused)} did not fit and were not kept.` : '',
    view.mayBeTyped ? 'Some of it may have been typed already.' : ''
  ].filter(Boolean).join(' ');
  const detail = (s: string) => (extra ? `${s} ${extra}` : s);
  const all = view.taken + view.sent + view.waiting;

  if (view.why) {
    const count = view.waiting || view.refused;
    return {
      mark: '⚠', tone: 'ask', age: '',
      said: view.why === 'editing' ? `${keys(view.waiting)} not sent: you are changing them` : `${keys(count)} not sent: your choice`,
      title: view.why === 'editing' ? 'Change what you typed' : 'Send what you typed?',
      detail: detail(asked(view.why, ago, program)),
      send: view.why === 'ended' ? null : view.why === 'elsewhere' ? 'Send anyway' : `Send to ${program}`
    };
  }
  if (!all) {
    return {
      mark: '✓', tone: 'late', age: '', send: null, title: view.thrown ? 'Thrown away' : 'All sent',
      said: view.thrown ? `${keys(view.thrown)} thrown away` : 'All keys arrived',
      detail: view.thrown ? 'You can bring this text back once.' : 'Nothing is waiting.'
    };
  }
  if (view.programLate) {
    return {
      mark: '⏳', tone: 'late', age, send: null, said: `${keys(all)} waiting for ${program}`, title: `Waiting for ${program}`,
      detail: detail(`The terminal has your keys, but ${program} has not shown them yet. Its computer may be busy.${
        view.waiting ? ' What you typed last is still here and can be changed.' : ''}`)
    };
  }
  if (view.waiting) {
    return {
      mark: '⏸', tone: 'waiting', age, send: null, said: `${keys(all)} waiting to send`, title: 'Waiting to send',
      detail: detail('The terminal cannot be reached right now. Your typing goes out by itself, in order.')
    };
  }
  return {
    mark: '⏳', tone: 'late', age, send: null, said: `${keys(all)} on ${all === 1 ? 'its' : 'their'} way`, title: 'On their way',
    detail: detail('The terminal has not confirmed them yet. They cannot be taken back.')
  };
}
