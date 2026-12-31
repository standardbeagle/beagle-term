import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

vi.mock('./messages', () => ({ send: vi.fn() }));
vi.mock('./ui-prefs', () => ({ loadUiPrefs: vi.fn() }));
import { chatDraft, KEEP_AFTER_MS, MAX_DRAFT_CHARS, type DraftKeep } from './chat-drafts';

// The states of one draft are tests/Statewalk/models/window/chat-draft.kdl; here is what that leaves out.
describe('a message that is written and not sent', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  function host(stored: Record<string, string> = {}, answers = true) {
    const kept = new Map(Object.entries(stored));
    const writes: string[] = [];
    const keep: DraftKeep = {
      read: async (chat) => (answers ? kept.get(chat) ?? null : undefined),
      write: (chat, text) => { writes.push(text); kept.set(chat, text); },
      forget: (chat) => { kept.delete(chat); }
    };
    return { kept, writes, keep };
  }
  const settle = () => vi.advanceTimersByTimeAsync(0);

  it('is written once for a word typed fast', async () => {
    const { keep, writes } = host();
    const draft = chatDraft(keep, 'c', { text: '' }, () => {});
    await settle();
    for (const text of ['h', 'he', 'hey']) draft.holds(text);
    await vi.advanceTimersByTimeAsync(KEEP_AFTER_MS);
    expect(writes).toEqual(['hey']);
  });

  it('moves to the chat that goes on for another one, and is never under neither', async () => {
    const { keep, kept } = host({ old: 'half a question' });
    const seen: number[] = [];
    const forget = keep.forget;
    keep.forget = (chat) => { forget(chat); seen.push(kept.size); };
    const show = vi.fn();
    chatDraft(keep, 'new', { text: '', from: 'old' }, show);
    await settle();
    expect(show).toHaveBeenCalledWith('half a question');
    expect([...kept]).toEqual([['new', 'half a question']]);
    expect(seen).toEqual([1]);
  });

  it('is left where it is when the host gives no answer', async () => {
    const { keep, kept } = host({ c: 'kept', old: 'older' }, false);
    const draft = chatDraft(keep, 'c', { text: '', from: 'old' }, () => { throw new Error('nothing to show'); });
    await settle();
    draft.holds('x');
    draft.holds('');
    expect([...kept]).toEqual([['c', 'kept'], ['old', 'older']]);
  });

  it('is gone once it was sent, also when the host never said what it had', async () => {
    const { keep, kept } = host({}, false);
    const draft = chatDraft(keep, 'c', { text: '' }, () => {});
    await settle();
    draft.holds('a question');
    await vi.advanceTimersByTimeAsync(KEEP_AFTER_MS);
    expect([...kept]).toEqual([['c', 'a question']]);
    draft.holds('');
    expect([...kept]).toEqual([]);
  });

  it('is kept up to a bound', async () => {
    const { keep, writes } = host();
    const draft = chatDraft(keep, 'c', { text: 'x'.repeat(MAX_DRAFT_CHARS + 5) }, () => {});
    draft.stop(false);
    expect(writes[0]).toHaveLength(MAX_DRAFT_CHARS);
  });
});
