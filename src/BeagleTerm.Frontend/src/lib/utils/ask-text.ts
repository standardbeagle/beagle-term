/** Said for a terminal that waits on the user when nothing tells what for. */
export const ASKS_UNKNOWN = 'It is waiting for you in its terminal.';

/**
 * What a terminal waits on the user for, as every view words it: the daemon's evidence, or the `why` line that starts
 * with it. A program that only reports "dialog open" has a dialog of its own up (a sign-in, a settings page): no agent
 * asked anything, so it is not worded as a question. Null when nothing is known, the daemon's "a question" included.
 */
export function askText(evidence: string | null | undefined): string | null {
  if (!evidence) return null;
  const [first, ...rest] = evidence.split(' · ');
  if (/^dialog open$/i.test(first.trim())) return ['A dialog is open in this terminal', ...rest].join(' · ');
  if (first === 'a question') return rest.length ? [ASKS_UNKNOWN.slice(0, -1), ...rest].join(' · ') : null;
  return evidence;
}

/** How the daemon words a terminal's wait for the answer to its own card. */
export const ANSWER_TO = 'Waiting for your answer: ';

/**
 * Whether a terminal waits for the answer to its own question `asked` (a post, a panel), and for nothing else: one row stands
 * for both. `evidence` is why the daemon says it waits, in its words (`PostRpcHandler`, `SurfaceRpcHandler`); "· 2 shells
 * running" may follow. A terminal that waits on something else keeps its own row: the question does not say it.
 */
export function waitsForAnswerTo(evidence: string | null | undefined, asked: string): boolean {
  const words = `${ANSWER_TO}${asked}`;
  return !!evidence && (evidence === words || evidence.startsWith(`${words} \u00b7 `));
}
