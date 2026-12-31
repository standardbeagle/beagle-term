import { describe, expect, it, vi } from 'vitest';

const host = vi.hoisted(() => ({ rows: new Map<string, string>(), answers: true }));
vi.mock('./messages', () => ({ send: (_: string, p: { key: string; value: string }) => { host.rows.set(p.key, p.value); } }));
vi.mock('./ui-prefs', () => ({
  loadUiPrefs: async ([key]: string[], onValue: (k: string, v: string | null) => void) => {
    if (host.answers) onValue(key, host.rows.get(key) ?? null);
    return host.answers;
  }
}));
import { createPromptHistory, MAX_PROMPT_CHARS, MAX_PROMPTS, searchPrompts, withPrompt } from './chat-prompt-history';

const never = new AbortController().signal;

// The walk with the arrows is tests/Statewalk/models/window/chat-prompt-history.kdl.
describe('earlier prompts', () => {
  it('are kept once each, the newest first, and within bounds', () => {
    expect(withPrompt(['a', 'b'], 'b')).toEqual(['b', 'a']);
    expect(withPrompt(Array.from({ length: MAX_PROMPTS }, (_, i) => `p${i}`), 'new')).toHaveLength(MAX_PROMPTS);
    expect(withPrompt(['a'], 'x'.repeat(MAX_PROMPT_CHARS + 1))).toEqual(['a']);
    let list: string[] = [];
    for (let i = 0; i < 40; i++) list = withPrompt(list, `${i}`.padEnd(MAX_PROMPT_CHARS, '.'));
    expect(list.join('').length).toBeLessThanOrEqual(60_000);
    expect(list[0]).toMatch(/^39/);
  });

  it('are found by words in any order', () => {
    expect(searchPrompts(['Fix the Cart test', 'fix the header'], 'test fix')).toEqual(['Fix the Cart test']);
  });

  it('of two chats of one folder end up in one list, and of another folder or host in another', async () => {
    const [a, b] = [createPromptHistory('box', '/w'), createPromptHistory('box', '/w')];
    await Promise.all([a.load(never), b.load(never)]);
    await a.add('from a');
    await b.add('from b');
    await a.load(never);
    expect(a.list).toEqual(['from b', 'from a']);
    for (const other of [createPromptHistory('box', '/v'), createPromptHistory('tub', '/w')]) {
      await other.load(never);
      expect(other.list).toEqual([]);
    }
  });

  it('that cannot be read are not written over', async () => {
    const before = new Map(host.rows);
    host.answers = false;
    const blind = createPromptHistory('box', '/w');
    await blind.add('blind');
    host.answers = true;
    expect(blind.list).toEqual(['blind']);
    expect(host.rows).toEqual(before);
  });
});
