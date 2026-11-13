/**
 * What a terminal window says about itself in its header: where it runs (host), where it is
 * (directory), and what its program calls it (title).
 *
 * The directory starts as the one the daemon spawned the program in (`process:spawned`'s cwd,
 * stamped on the block's pty output) and follows the program when it reports a new one in-band:
 *  - OSC 7 `file://host/path` — bash/zsh/fish integrations, VTE's vte.sh, most Linux prompts;
 *  - OSC 9;9 `"path"` — ConEmu's, which Windows Terminal adopted and oh-my-posh/starship emit.
 * The title is OSC 0/2, which bash's default Ubuntu prompt sets to `user@host: ~/dir` and full-
 * screen programs (vim, Claude Code) set to what they are doing.
 *
 * Everything here is payload a program chose to print — length-bounded and control-stripped.
 */

const MAX_TITLE_CHARS = 80;
const MAX_PATH_CHARS = 1024;

// eslint-disable-next-line no-control-regex
const CONTROL = /[\u0000-\u001f\u007f-\u009f]/g;

/** OSC 7's payload (`file://host/path`, percent-encoded) as a path, or null. */
export function parseOsc7Cwd(data: string): string | null {
  if (!data || data.length > MAX_PATH_CHARS * 3) return null;
  const m = /^file:\/\/([^/]*)(\/.*)$/i.exec(data.trim());
  if (!m) return null;
  let path: string;
  try {
    path = decodeURIComponent(m[2]);
  } catch {
    return null;
  }
  // file:///C:/Users/me — a Windows drive path keeps no leading slash.
  if (/^\/[A-Za-z]:[\\/]/.test(path)) path = path.slice(1);
  return cleanPath(path);
}

/** OSC 9's payload when it is ConEmu's cwd report (`9;"C:\dir"` or `9;/dir`), or null. */
export function parseOsc9Cwd(data: string): string | null {
  if (!data?.startsWith('9;')) return null;
  let path = data.slice(2).trim();
  if (path.length >= 2 && path.startsWith('"') && path.endsWith('"')) path = path.slice(1, -1);
  return cleanPath(path);
}

function cleanPath(path: string): string | null {
  const clean = path.replace(CONTROL, '');
  if (!clean || clean.length > MAX_PATH_CHARS) return null;
  // Absolute only: a relative "path" says nothing about where the program is.
  return clean.startsWith('/') || /^[A-Za-z]:[\\/]/.test(clean) || clean.startsWith('\\\\') ? clean : null;
}

/**
 * A program's title worth showing beside its command, or null: empty, or nothing more than the
 * command's own name (Windows titles a console with the executable path; many programs set the
 * title to their name).
 */
export function titleWorthShowing(title: string | undefined | null, command: string | undefined | null): string | null {
  const clean = (title ?? '').replace(CONTROL, '').trim();
  if (!clean) return null;
  const bounded = clean.length > MAX_TITLE_CHARS ? `${clean.slice(0, MAX_TITLE_CHARS - 1)}…` : clean;
  const name = (s: string) => s.split(/[\\/]/).pop()!.replace(/\.exe$/i, '').toLowerCase();
  const program = (command ?? '').trim().split(/\s+/)[0] ?? '';
  if (program && name(clean) === name(program)) return null;
  if (command && clean === command.trim()) return null;
  return bounded;
}
