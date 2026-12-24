import { describe, expect, it } from 'vitest';
import { readAttention, shownState, shownWhy, silenced } from './ask-attention';

const why = { level: 'needs-you' as const, rank: 0, headline: 'Waiting on you', detail: 'Proceed?', quietAfterMs: 5 };

describe('what a cleared or ignored ask looks like', () => {
  it('reads the wire, and takes nothing for an answer it cannot read', () => {
    expect(readAttention({ ask: 7, cleared: true, ignored: false })).toEqual({ ask: 7, cleared: true, ignored: false });
    expect(readAttention({ ask: null, cleared: true, ignored: true })).toEqual({ ask: null, cleared: false, ignored: true });
    for (const raw of [undefined, null, 'x', {}, { ask: 'seven' }]) expect(readAttention(raw)).toBeUndefined();
  });

  it('raises a wait unless the user put it away, and an older daemon raises as before', () => {
    expect(shownState('needs-input', undefined)).toBe('needs-input');
    expect(shownState('needs-input', { ask: 1, cleared: false, ignored: false })).toBe('needs-input');
    expect(shownState('needs-input', { ask: 1, cleared: true, ignored: false })).toBe('idle');
    expect(shownState('needs-input', { ask: 1, cleared: false, ignored: true })).toBe('idle');
  });

  it('leaves every other state alone', () => {
    expect(shownState('working', { ask: null, cleared: false, ignored: true })).toBe('working');
    expect(silenced(undefined)).toBe(false);
  });

  it('keeps what is asked, quietly', () => {
    expect(shownWhy(why, undefined)).toBe(why);
    expect(shownWhy(why, { ask: 1, cleared: true, ignored: false }))
      .toEqual({ level: 'idle', rank: 4, headline: 'Waiting on you (cleared)', detail: 'Proceed?' });
    expect(shownWhy(why, { ask: 1, cleared: true, ignored: true })?.headline).toBe('Waiting on you (ignored)');
  });
});
