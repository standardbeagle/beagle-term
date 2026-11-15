import { tokenizeTransferCommand } from './transfer-commands';

/**
 * The file paths typed after a slash command that opens files (`/edit`, `/view`, `/db`).
 *
 * These are paths, not command lines, so they are read the way `/upload` reads them
 * ({@link tokenizeTransferCommand}): quotes group, a backslash before a space keeps it, and every
 * other backslash is literal. `/edit` used bash's rules ({@link parseCommandLine}), under which
 * `C:\Users\me\a.txt` is `C:Usersmea.txt`; `/view` and `/db` used the raw text, under which a
 * quoted `"C:\My Files\a.txt"` kept its quotes as part of the name.
 *
 * A command line (`/x`, `/ssh`, `/tile`) still uses bash's rules: the host reads it as bash.
 */
export type PathArguments = { ok: true; paths: string[] } | { ok: false; error: string };
export type PathArgument = { ok: true; path: string } | { ok: false; error: string };

const UNTERMINATED = 'Unterminated quote. Put a path that contains \' inside double quotes.';

/** Every path in `text` (`/edit a.txt b.txt`). */
export function parsePathArguments(text: string): PathArguments {
  const paths = tokenizeTransferCommand(text);
  return paths ? { ok: true, paths } : { ok: false, error: UNTERMINATED };
}

/**
 * The one path in `text` (`/view`, `/db`). Without a quote or an escaped space the text is the
 * path as typed, spaces and all — `/view C:\My Files\a.txt` worked that way before and still does.
 * With them, it must come to exactly one path: two would be a guess at which one was meant.
 */
export function parseSinglePathArgument(text: string, usage: string): PathArgument {
  const trimmed = text.trim();
  if (!/["']|\\ /.test(trimmed)) {
    return trimmed ? { ok: true, path: trimmed } : { ok: false, error: usage };
  }
  const paths = tokenizeTransferCommand(trimmed);
  if (!paths) return { ok: false, error: UNTERMINATED };
  if (paths.length !== 1) return { ok: false, error: `Expected one path. ${usage}` };
  return paths[0] ? { ok: true, path: paths[0] } : { ok: false, error: usage };
}
