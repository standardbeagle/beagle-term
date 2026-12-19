/**
 * `--cwd <path>` at the start of what follows `/acp` or `/claude` (docs/design/agent-chat-improvements.md §6.3):
 * where the agent starts, instead of the session's current directory. Only the leading option is read, so the rest
 * stays exactly what the user typed (`/acp --cwd ../web codex`, `/claude --cwd ~/notes summarise this`).
 *
 * The path is not resolved here: the host decides what it names (`process:resolve-path` — `~`, a relative path
 * against the session's directory) and whether it exists.
 */

export interface CwdOption {
  /** The path as typed (quotes removed); absent when no `--cwd` was given. */
  cwd?: string;
  /** Everything after the option, trimmed. */
  rest: string;
  /** Why the option could not be read (`--cwd` with no path, an unclosed quote). */
  error?: string;
}

/** Reads one token: a quoted run (`"a b"`, `'a b'`) or up to the next whitespace. */
function readToken(text: string): { token: string; rest: string } | { error: string } {
  const quote = text[0];
  if (quote === '"' || quote === "'") {
    const close = text.indexOf(quote, 1);
    if (close < 0) return { error: `--cwd: unclosed ${quote}` };
    return { token: text.slice(1, close), rest: text.slice(close + 1) };
  }
  const m = /^\S+/.exec(text);
  return m ? { token: m[0], rest: text.slice(m[0].length) } : { error: '--cwd needs a directory' };
}

export function takeCwdOption(text: string): CwdOption {
  const trimmed = text.trim();
  let after: string;
  if (trimmed.startsWith('--cwd=')) after = trimmed.slice('--cwd='.length);
  else if (trimmed === '--cwd' || /^--cwd\s/.test(trimmed)) after = trimmed.slice('--cwd'.length).trimStart();
  else return { rest: trimmed };

  if (!after) return { rest: '', error: '--cwd needs a directory' };
  const read = readToken(after);
  if ('error' in read) return { rest: '', error: read.error };
  if (!read.token) return { rest: read.rest.trim(), error: '--cwd needs a directory' };
  return { cwd: read.token, rest: read.rest.trim() };
}
