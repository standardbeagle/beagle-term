/**
 * "This session belongs to another account": Claude Code asks it in every session that was started with another account, so after
 * a change of account many terminals stand at the same question at once. They are ONE wait with one set of buttons, and a press
 * answers all of them. Which terminals stand there, and their choices, is each daemon's word (`process:activity`, `prompt`).
 */
import type { ProjectPrompt, PromptChoice } from '$lib/types/project-summary';
import type { PromptAnswerResult } from './prompt-answer';

/** A terminal that stands at the question. */
export interface AccountTerminal {
  processId: string;
  hostKey: string;
  name: string;
  prompt: ProjectPrompt;
}

export interface AccountAsk {
  /** Stays as terminals join and leave. */
  key: string;
  /** What the buttons show. Its id changes with every terminal that joins, leaves or is typed into, so a press is always for what was drawn. */
  prompt: ProjectPrompt;
  terminals: AccountTerminal[];
}

/** The same question with the same choices. What it says above them may differ. */
export const accountKey = (p: ProjectPrompt): string => JSON.stringify([p.question, ...p.choices.map((c) => c.label)]);

/** Of terminals with one `accountKey`, at least one. */
export function accountAsk(terminals: readonly AccountTerminal[]): AccountAsk {
  const [{ prompt: first }, ...rest] = terminals;
  return {
    key: accountKey(first),
    prompt: {
      ...first,
      id: terminals.map((t) => t.prompt.id).join(' '),
      // Only what is true of all of them.
      detail: first.detail.filter((line) => rest.every((t) => t.prompt.detail.includes(line)))
    },
    terminals: [...terminals]
  };
}

type Answer = (at: { hostKey: string; processId: string }, promptId: string, choice: PromptChoice) => Promise<PromptAnswerResult>;

/** Presses the choice in every terminal. Each daemon checks its own screen first, so one that has moved on is left alone and named here. */
export async function answerAll(ask: AccountAsk, choice: PromptChoice, answer: Answer): Promise<PromptAnswerResult> {
  const results = await Promise.all(ask.terminals.map(async (t) => {
    const own = t.prompt.choices.find((c) => c.label === choice.label);
    const result: PromptAnswerResult = own ? await answer(t, t.prompt.id, own) : { sent: false, message: 'The question changed. Nothing was sent.' };
    return { name: t.name, result };
  }));
  const missed = results.filter((r) => !r.result.sent);
  if (missed.length === 0) return results.find((r) => r.result.message !== 'Sent.')?.result ?? results[0].result;
  const barred = missed.some((r) => r.result.barred) ? { barred: true as const } : {};
  if (results.length === 1) return missed[0].result;
  const took = results.length - missed.length;
  return {
    sent: false, ...barred,
    message: `${took === 0 ? 'Sent to none of them.' : `Sent to ${took} of ${results.length}.`} Not taken: ${missed.map((r) => `${r.name} (${r.result.message.replace(/\.$/, '')})`).join('; ')}.`
  };
}
