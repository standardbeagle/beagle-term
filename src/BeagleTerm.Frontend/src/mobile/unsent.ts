/**
 * What a text box keeps once the host has taken `sent` from it. The answer can take seconds on a remote host and the box
 * stays open for typing meanwhile: only what was sent goes, never what was written since.
 */
export function unsent(now: string, sent: string): string {
  if (now === sent) return '';
  // Cut only where a word ends: "run the test" sent and "run the tests" written since is one line, not a stray "s".
  if (!sent || !now.startsWith(sent) || !(/\s$/.test(sent) || /^\s/.test(now.slice(sent.length)))) return now;
  return now.slice(sent.length).trimStart();
}
