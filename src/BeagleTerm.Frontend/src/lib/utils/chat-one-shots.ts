/**
 * The one-shot commands (`/summarize`, `/explain`, `/fix`, `/translate`, `/rewrite`, `/extract`) as
 * BeagleTerm-side prompt templates for any agent chat: `/acp` with any agent, and `/claude`. Each
 * expands what the user typed after the command into one prompt the agent answers in the chat.
 *
 * These were the Copilot SDK's terminal commands, removed with the SDK in #267. They are templates
 * here rather than code per agent: no agent protocol has a "system prompt for one message", so the
 * instruction travels in the prompt itself, and every agent can answer it.
 *
 * An agent's own command of the same name wins: its slash list is the agent's, and a template must
 * never hide something the agent does itself (`oneShotFor` takes the agent's names).
 */

export interface OneShot {
  name: string;
  description: string;
  /** Shown after the name in completion. */
  hint: string;
  /** What the agent is asked to be, for this one message. */
  instruction: string;
  /** The verb phrase of the request: "summarize", "suggest a fix for", ... */
  verb: string;
}

export const ONE_SHOTS: readonly OneShot[] = [
  {
    name: 'summarize', description: 'Summarize text (BeagleTerm template)', hint: '<text>', verb: 'summarize',
    instruction: 'You are a concise summarizer. Produce a clear, well-structured summary of the provided text. ' +
      'Use bullet points for key takeaways when appropriate. Keep the summary significantly shorter than the original.'
  },
  {
    name: 'explain', description: 'Explain code, errors, or technical concepts (BeagleTerm template)', hint: '<code, error or concept>', verb: 'explain',
    instruction: 'You are a clear technical explainer. Break down the provided code, error message, or concept ' +
      'into plain language. Use short paragraphs and examples where helpful. ' +
      'Assume the reader is a developer who needs context, not a beginner tutorial.'
  },
  {
    name: 'fix', description: 'Suggest a fix for an error or broken code (BeagleTerm template)', hint: '<code or error>', verb: 'suggest a fix for',
    instruction: 'You are a precise code fixer. Analyze the provided code or error and suggest a concrete fix. ' +
      'Show the corrected code with a brief explanation of what was wrong and why the fix works. ' +
      'If multiple fixes are possible, present the simplest one first.'
  },
  {
    name: 'translate', description: 'Translate between programming or natural languages (BeagleTerm template)', hint: 'to <language>: <text>', verb: 'translate',
    instruction: 'You are a language translator. If the input is code, translate it to the target programming language ' +
      'preserving logic and idioms. If the input is natural language, translate it to the target language. ' +
      'The user will specify the target language in their input (e.g. "to Python:" or "to Spanish:"). ' +
      'Produce only the translated output without commentary unless clarification is needed.'
  },
  {
    name: 'rewrite', description: 'Rewrite or refactor code and text (BeagleTerm template)', hint: '<text> [instructions]', verb: 'rewrite',
    instruction: 'You are a skilled editor and refactorer. Rewrite the provided code or text according to any ' +
      'instructions the user includes (e.g. "make it shorter", "use async/await", "more formal tone"). ' +
      'If no specific instructions are given, improve clarity and readability while preserving meaning.'
  },
  {
    name: 'extract', description: 'Extract structured data from text, logs, or JSON (BeagleTerm template)', hint: '<text>', verb: 'extract structured data from',
    instruction: 'You are a data extraction specialist. Parse the provided text, log output, JSON, or table and ' +
      'extract structured data from it. Output the result as clean, well-formatted structured data ' +
      '(JSON, CSV, or a markdown table depending on what fits best). ' +
      'If the user specifies a format, use that format.'
  }
];

const norm = (name: string) => name.replace(/^\//, '').toLowerCase();

/** The templates the agent does not already answer itself, as slash-completion entries. */
export function oneShotCommands(agentCommands: { name: string }[]): { name: string; description: string; input: { hint: string } }[] {
  const taken = new Set(agentCommands.map((c) => norm(c.name)));
  return ONE_SHOTS.filter((t) => !taken.has(t.name)).map((t) => ({ name: t.name, description: t.description, input: { hint: t.hint } }));
}

export type OneShotExpansion =
  | { kind: 'prompt'; prompt: string }
  /** The command with nothing after it: there is nothing to work on. */
  | { kind: 'empty'; message: string };

/**
 * What a typed line becomes: null when it is not a one-shot (or the agent has its own command of
 * that name), the prompt to send, or why it cannot be sent.
 */
export function expandOneShot(line: string, agentCommands: { name: string }[]): OneShotExpansion | null {
  const m = /^\/([a-z]+)(?:\s+([\s\S]*))?$/i.exec(line.trim());
  if (!m) return null;
  const name = m[1].toLowerCase();
  const template = ONE_SHOTS.find((t) => t.name === name);
  if (!template) return null;
  if (agentCommands.some((c) => norm(c.name) === name)) return null;
  const input = (m[2] ?? '').trim();
  if (!input) return { kind: 'empty', message: `Type what to ${template.verb} after /${template.name}.` };
  return {
    kind: 'prompt',
    prompt: `${template.instruction}\n\nPlease ${template.verb} the following:\n\n${input}`
  };
}
