/**
 * Displaying paths that belong to another machine.
 *
 * A session's paths follow ITS host's rules, not the browser's. These two functions are the only
 * place the frontend is allowed to know that, so the rules live once instead of being re-derived
 * per component — which is how they drifted apart in the first place.
 *
 * Mirrors `PathDialect` (BeagleTerm.Core/Sessions) on the backend. Kept deliberately small: only
 * what the UI actually renders. Anything that has to *decide* something about a path — resolve a
 * cwd, compare two paths, contain a child — belongs on the server, which owns session state.
 */

/**
 * Last segment of a path, on either separator.
 *
 * Replaces `p.split('/').pop() || p.split('\\').pop()`, which was copied into four components and
 * is broken for Windows paths: `'C:\\dir\\f.txt'.split('/')` finds no `/`, so `.pop()` returns
 * the whole string, which is truthy, so the `||` branch is unreachable. Editor and viewer titles
 * showed the entire path for every file on a Windows session.
 */
export function baseName(path: string): string {
  if (!path) return '';
  const segments = path.split(/[\\/]/);
  // Trailing separator ("/srv/app/") should name the directory, not the empty string after it.
  for (let i = segments.length - 1; i >= 0; i--) {
    if (segments[i]) return segments[i];
  }
  return path;
}

/**
 * Renders `path` with the session's home shown as `~`.
 *
 * Display only — never compare or store the result. Two sessions sitting in their own homes both
 * render `~` while naming different directories on different machines.
 *
 * @param home        The SESSION's home directory, as it reported it. Without one, nothing is
 *                    collapsed: the browser cannot know a remote host's home, and guessing it
 *                    (matching `/home/x`, `C:\Users\x`, `/Users/x`) breaks on every account whose
 *                    home is somewhere else — `/root`, a service account, a redirected profile.
 * @param caseInsensitive Windows compares paths case-insensitively; POSIX does not. Pass the
 *                    SESSION's platform, not the browser's.
 */
export function collapseHome(
  path: string | undefined | null,
  home: string | undefined | null,
  caseInsensitive = false,
): string {
  if (!path) return '';
  if (!home) return path;

  const sep = home.includes('\\') ? '\\' : '/';
  const trimmedHome = home.replace(/[\\/]+$/, '');
  if (!trimmedHome) return path;

  const a = caseInsensitive ? path.toLowerCase() : path;
  const b = caseInsensitive ? trimmedHome.toLowerCase() : trimmedHome;

  if (a === b) return '~';

  // Only on a segment boundary: /home/jdoe2 is a different user, not a child of /home/jdoe.
  const next = path[trimmedHome.length];
  if (a.startsWith(b) && (next === '/' || next === '\\')) {
    return '~' + sep + path.slice(trimmedHome.length + 1);
  }

  return path;
}

/** True when this session's host compares paths case-insensitively. */
export function isCaseInsensitivePlatform(platform: string | undefined | null): boolean {
  return !!platform && platform.toLowerCase().startsWith('win');
}
