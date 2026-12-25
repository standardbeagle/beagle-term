import { describe, expect, it } from 'vitest';
import { typingWords } from './typing-queue-words';
import type { TypingQueueView } from './typing-queue';

const view = (over: Partial<TypingQueueView>): TypingQueueView => ({
  visible: true, state: 'sent', programLate: false, why: null, taken: 0, sent: 0, waiting: 0, since: 0, pieces: [], asked: null, at: null,
  editable: false, revealable: false, refused: 0, mayBeTyped: false, thrown: 0, discards: 0, ...over
});
const said = (over: Partial<TypingQueueView>, ms: number) => {
  const w = typingWords(view(over), 'claude', ms);
  return `${w.mark} ${w.said}${w.age}`;
};

describe('the words of the typing queue', () => {
  it('says how many, what they wait for, and how long', () => {
    expect(said({ sent: 12 }, 1_200)).toBe('⏳ 12 keys on their way, 1 s');
    expect(said({ taken: 9, programLate: true }, 2_000)).toBe('⏳ 9 keys waiting for claude, 2 s');
    expect(said({ sent: 1, waiting: 17 }, 8_900)).toBe('⏸ 18 keys waiting to send, 8 s');
    expect(said({ waiting: 1, why: 'long' }, 240_000)).toBe('⚠ 1 key not sent: your choice');
    expect(said({ sent: 1 }, 300)).toBe('⏳ 1 key on its way');
  });

  it('offers to send only where it may be sent, and never hides that something was not kept', () => {
    const w = (over: Partial<TypingQueueView>) => typingWords(view({ waiting: 3, ...over }), 'bash', 240_000);
    expect(w({ why: 'long' })).toMatchObject({ send: 'Send to bash', detail: 'You typed this 4 min ago.' });
    expect(w({ why: 'elsewhere' }).send).toBe('Send anyway');
    expect(w({ why: 'ended' }).send).toBeNull();
    expect(w({ why: 'full', refused: 20 }).detail).toContain('20 keys did not fit and were not kept.');
    expect(w({ why: 'unknown', mayBeTyped: true }).detail).toContain('may have been typed already');
  });
});
