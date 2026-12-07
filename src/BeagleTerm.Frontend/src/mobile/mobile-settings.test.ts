import { describe, it, expect } from 'vitest';
import { DEFAULT_QUICK_REPLIES, loadQuickReplies, MAX_QUICK_REPLIES, normalizeQuickReplies, QUICK_REPLIES_KEY, saveQuickReplies } from './mobile-settings';

function memory() {
  const m = new Map<string, string>();
  return { getItem: (k: string) => m.get(k) ?? null, setItem: (k: string, v: string) => void m.set(k, v), m };
}

describe('quick replies, kept on the phone', () => {
  it('start as continue / yes / stop, and keep what the user set — an empty list too', () => {
    const s = memory();
    expect(loadQuickReplies(s)).toEqual([...DEFAULT_QUICK_REPLIES]);
    expect(saveQuickReplies(['  looks good ', 'Looks good', 'run the tests'], s)).toEqual(['looks good', 'run the tests']);
    expect(loadQuickReplies(s)).toEqual(['looks good', 'run the tests']);
    saveQuickReplies([], s);
    expect(loadQuickReplies(s)).toEqual([]);
  });

  it('are bounded, and a damaged value falls back to the defaults', () => {
    expect(normalizeQuickReplies(Array.from({ length: 20 }, (_, i) => `r${i}`))).toHaveLength(MAX_QUICK_REPLIES);
    expect(normalizeQuickReplies(['x'.repeat(500)])[0]).toHaveLength(80);
    const s = memory();
    s.m.set(QUICK_REPLIES_KEY, '{not json');
    expect(loadQuickReplies(s)).toEqual([...DEFAULT_QUICK_REPLIES]);
    expect(normalizeQuickReplies('nope')).toEqual([...DEFAULT_QUICK_REPLIES]);
  });
});
