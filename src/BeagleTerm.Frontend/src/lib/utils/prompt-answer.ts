/**
 * Answering the question an agent's own menu shows, from a view (`project:answerPrompt`). The session server reads the
 * question and its choices off the terminal's screen and, on a press, checks that the same question still stands there
 * before it moves to the choice. A view draws exactly what it read, sends the one pressed choice with its exact words,
 * and shows what came of it. Nothing here selects a choice.
 */
import type { RpcOutcome } from '$lib/stores/rpc';
import type { ProjectPrompt, PromptChoice } from '$lib/types/project-summary';

/** Longer than the backend's own wait for the host, so its word arrives before this gives up. */
export const PROMPT_ANSWER_TIMEOUT_MS = 20_000;

/** A question that has only just appeared takes no press: the one meant may have been for what was there before it. */
export const PROMPT_SETTLE_MS = 500;

export interface PromptAnswerResult {
  sent: boolean;
  message: string;
  /** This device may not answer at all: its computer's gate refused, and the question never reached a terminal. */
  barred?: true;
}

type Send = (method: string, payload: Record<string, unknown>, options: { timeoutMs: number }) => Promise<RpcOutcome<unknown>>;

const obj = (v: unknown): Record<string, unknown> => (v && typeof v === 'object' ? (v as Record<string, unknown>) : {});
const text = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);

/** The question as the daemon sent it, or null: one part that cannot be read leaves only the terminal to answer in. */
export function readPrompt(v: unknown): ProjectPrompt | null {
  const p = obj(v);
  const id = text(p.id);
  const question = text(p.question);
  if (!id || !question || !Array.isArray(p.detail) || !Array.isArray(p.choices) || p.choices.length < 2) return null;
  if (!p.detail.every((line) => typeof line === 'string')) return null;
  const choices: PromptChoice[] = [];
  for (const raw of p.choices) {
    const c = obj(raw);
    const label = text(c.label);
    if (!label || typeof c.index !== 'number' || !Number.isInteger(c.index)) return null;
    choices.push({ index: c.index, label, note: text(c.note), title: text(c.title), effect: text(c.effect) });
  }
  return { id, question, detail: p.detail as string[], choices };
}

/** Sends the pressed choice to the terminal's own host. */
export async function answerPrompt(send: Send, at: { hostKey: string; processId: string }, promptId: string,
  choice: Pick<PromptChoice, 'index' | 'label'>): Promise<PromptAnswerResult> {
  const outcome = await send('project:answerPrompt',
    { hostKey: at.hostKey, processId: at.processId, promptId, choice: choice.index, label: choice.label },
    { timeoutMs: PROMPT_ANSWER_TIMEOUT_MS });
  if (outcome.ok) {
    return obj(outcome.value).confirmed === true
      ? { sent: true, message: 'Sent.' }
      : { sent: true, message: 'Sent, but the question is still on its screen. Look at the terminal.' };
  }
  if (outcome.error.code === 'backend' && obj(outcome.error.payload).code === 'forbidden') return { sent: false, message: 'Nothing was sent.', barred: true };
  // No answer is not a refusal: the press may have arrived.
  return outcome.error.code === 'backend'
    ? { sent: false, message: outcome.error.message }
    : { sent: false, message: 'No answer came back. Look at the terminal to see whether it was sent.' };
}
