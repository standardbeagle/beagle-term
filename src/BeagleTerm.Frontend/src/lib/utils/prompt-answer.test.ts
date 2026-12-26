import { describe, expect, it, vi } from 'vitest';
import { RpcError } from '$lib/stores/rpc';
import { answerPrompt, readPrompt } from './prompt-answer';

const PROMPT = {
  id: 'q1', question: 'Trust this folder?', detail: ['/w/app'],
  choices: [
    { index: 1, label: 'Yes, I trust this folder', note: null, title: 'Trust folder', effect: 'It can change files.' },
    { index: 0, label: 'No, exit', note: null, title: "Don't trust, stop Claude", effect: 'The session ends.' }
  ]
};

describe('readPrompt', () => {
  it('keeps the daemon’s order and each choice’s own index', () => {
    expect(readPrompt(PROMPT)).toEqual(PROMPT);
  });

  it.each([
    ['nothing', null],
    ['an older daemon', undefined],
    ['one choice', { ...PROMPT, choices: PROMPT.choices.slice(0, 1) }],
    ['a choice without its words', { ...PROMPT, choices: [PROMPT.choices[0], { index: 0 }] }],
    ['a choice without its index', { ...PROMPT, choices: [PROMPT.choices[0], { label: 'No' }] }],
    ['a detail line it cannot read', { ...PROMPT, detail: ['/w/app', 7] }],
    ['no id', { ...PROMPT, id: '' }]
  ])('offers no buttons for %s', (_, value) => {
    expect(readPrompt(value)).toBeNull();
  });
});

describe('answerPrompt', () => {
  const at = { hostKey: 'wsl:Ubuntu', processId: 'p1' };

  it('names the host, the question and the pressed choice with its exact words', async () => {
    const send = vi.fn(async () => ({ ok: true as const, value: { sent: true, confirmed: true } }));
    expect(await answerPrompt(send, at, 'q1', PROMPT.choices[1])).toEqual({ sent: true, message: 'Sent.' });
    expect(send).toHaveBeenCalledExactlyOnceWith('project:answerPrompt',
      { hostKey: 'wsl:Ubuntu', processId: 'p1', promptId: 'q1', choice: 0, label: 'No, exit' }, expect.anything());
  });

  it('does not call it done while the question is still up', async () => {
    const answer = await answerPrompt(async () => ({ ok: true, value: { sent: true, confirmed: false } }), at, 'q1', PROMPT.choices[0]);
    expect(answer.sent).toBe(true);
    expect(answer.message).toContain('still on its screen');
  });

  it('passes on the host’s reason, and never reads silence as "nothing was sent"', async () => {
    const fail = (code: 'backend' | 'timeout' | 'disconnected', text: string) =>
      answerPrompt(async () => ({ ok: false, error: new RpcError(code, 'project:answerPrompt', 'c', text) }), at, 'q1', PROMPT.choices[0]);
    expect(await fail('backend', 'Nothing was sent. The question changed.')).toEqual({ sent: false, message: 'Nothing was sent. The question changed.' });
    const gate = await answerPrompt(async () => ({ ok: false, error: new RpcError('backend', 'project:answerPrompt', 'c', 'Not allowed', { code: 'forbidden' }) }), at, 'q1', PROMPT.choices[0]);
    expect(gate).toEqual({ sent: false, message: 'Nothing was sent.', barred: true });
    for (const code of ['timeout', 'disconnected'] as const) expect((await fail(code, 'x')).message).not.toMatch(/nothing was sent/i);
  });
});
