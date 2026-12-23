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
