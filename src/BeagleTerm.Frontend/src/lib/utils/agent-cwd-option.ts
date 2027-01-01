/**
 * `--cwd <path>` at the start of what follows `/acp` or `/claude` (docs/design/agent-chat-improvements.md §6.3):
 * where the agent starts, instead of the session's current directory. Only the leading option is read, so the rest
 * stays exactly what the user typed (`/acp --cwd ../web codex`, `/claude --cwd ~/notes summarise this`).
 *
 * After `/claude`, a leading FOLDER says the same without the option: `/claude ../agnt`,
 * `/claude ~/work/core/agnt fix the tests`. A word is read as a folder only when it can only be one — it starts with `~` or `.`, is an
 * absolute path of two segments or more (`/srv/app`; a bare `/review` is an agent's own slash command), a drive path
 * (`C:\src`), or ends with a separator (`agnt/`) — so a prompt (`/claude fix src/app.ts`) is never mistaken for one. A folder that does not exist is an error from the host, never a silent start elsewhere.
 *
 * The path is not resolved here: the host decides what it names (`process:resolve-path` — `~`, a relative path
 * against the session's directory) and whether it exists.
 */

export interface CwdOption {
  /** The path as typed (quotes removed); absent when neither `--cwd` nor a leading folder was given. */
  cwd?: string;
  /** Everything after the option, trimmed. */
  rest: string;
  /** Why the option could not be read (`--cwd` with no path, an unclosed quote). */
  error?: string;
}

/** Reads one token: a quoted run (`"a b"`, `'a b'`) or up to the next whitespace. Errors name the option it belongs to. */
export function readToken(text: string, option = '--cwd', needs = 'a directory'): { token: string; rest: string } | { error: string } {
  const quote = text[0];
  if (quote === '"' || quote === "'") {
    const close = text.indexOf(quote, 1);
    if (close < 0) return { error: `${option}: unclosed ${quote}` };
    return { token: text.slice(1, close), rest: text.slice(close + 1) };
  }
  const m = /^\S+/.exec(text);
  return m ? { token: m[0], rest: text.slice(m[0].length) } : { error: `${option} needs ${needs}` };
}

/** A word that can only name a folder: home- or dot-relative, absolute, a drive path, or ending with a separator. */
export function isFolderWord(word: string): boolean {
  if (!word) return false;
  if (/^(~|\.{1,2})([\\/]|$)/.test(word)) return true;
  // Absolute, with a second segment or a trailing separator: a bare `/review` is how an agent's own slash command
  // looks as a first prompt, so it stays a prompt (`/claude /tmp/` or `--cwd /tmp` name that folder).
  if (/^[\\/][^\\/]*[\\/]/.test(word) || word === '/' || word === '\\') return true;
  if (/^[A-Za-z]:[\\/]/.test(word)) return true;
  return /[\\/]$/.test(word);
}

/**
 * @param opts.folderFirst Also read a leading folder without `--cwd` — `/claude` only: after `/acp` a path-shaped
 *   first word is the agent CLI to run (`/acp ./bin/my-agent --stdio`), so it keeps meaning that.
 */
export function takeCwdOption(text: string, opts: { folderFirst?: boolean } = {}): CwdOption {
  const trimmed = text.trim();
  let after: string;
  if (trimmed.startsWith('--cwd=')) after = trimmed.slice('--cwd='.length);
  else if (trimmed === '--cwd' || /^--cwd\s/.test(trimmed)) after = trimmed.slice('--cwd'.length).trimStart();
  else {
    // A leading folder, with no option: `/claude ../agnt [prompt]`.
    const read = trimmed && opts.folderFirst ? readToken(trimmed) : null;
    if (read && !('error' in read) && isFolderWord(read.token)) return { cwd: read.token, rest: read.rest.trim() };
    return { rest: trimmed };
  }

  if (!after) return { rest: '', error: '--cwd needs a directory' };
  const read = readToken(after);
  if ('error' in read) return { rest: '', error: read.error };
  if (!read.token) return { rest: read.rest.trim(), error: '--cwd needs a directory' };
  return { cwd: read.token, rest: read.rest.trim() };
}
