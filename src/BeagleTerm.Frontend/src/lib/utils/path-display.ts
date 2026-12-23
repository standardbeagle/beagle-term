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

  const trimmedHome = home.replace(/[\\/]+$/, '');
  if (!trimmedHome) return path;

  const a = caseInsensitive ? path.toLowerCase() : path;
  const b = caseInsensitive ? trimmedHome.toLowerCase() : trimmedHome;

  if (a === b) return '~';

  // Only on a segment boundary: /home/jdoe2 is a different user, not a child of /home/jdoe. A backslash is one only
  // on Windows: beside /home/jdoe, `/home/jdoe\old` is another folder.
  const next = path[trimmedHome.length];
  if (a.startsWith(b) && (next === '/' || (next === '\\' && !home.startsWith('/')))) {
    // The path's own separator: a Linux home may hold a backslash (`/home/CORP\jdoe`).
    return '~' + path.slice(trimmedHome.length);
  }

  return path;
}

/** True when this session's host compares paths case-insensitively. */
export function isCaseInsensitivePlatform(platform: string | undefined | null): boolean {
  return !!platform && platform.toLowerCase().startsWith('win');
}

/**
 * A place's directory as every surface shows it (header, rail, place card, prompt): the host's home as `~`, and when
 * it does not fit in `maxCh` characters, the middle elided — never the end, which is the most specific part.
 *
 *  1. Collapse the home (`collapseHome`, by the host's case rules).
 *  2. The whole path, when it fits.
 *  3. The head (`~`, `/`, a drive) and the longest run of whole trailing segments that fits: `~/…/beagleterm/skills`.
 *  4. Down to the last segment alone: `C:\…\client-site`.
 *  5. The last segment elided inside, keeping its first 6 and last 8 characters: `~/…/a-very…ent-name`.
 *  6. Below that, the last segment's last 8 characters: `…ent-name`.
 *
 * `maxCh` undefined: nothing is elided. Display only — never compare or store the result.
 */
export function formatPlacePath(
  path: string | undefined | null,
  home: string | undefined | null,
  platform: string | undefined | null,
  maxCh?: number,
): string {
  if (!path) return '';
  const full = collapseHome(path, home, isCaseInsensitivePlatform(platform)) || path;
  if (maxCh === undefined || full.length <= maxCh) return full;
  const sep = full.includes('\\') && !full.includes('/') ? '\\' : '/';
  let head = '';
  let rest = full;
  const drive = /^[A-Za-z]:[\\/]/.exec(full);
  if (full === '~' || full.startsWith('~/') || full.startsWith('~\\')) { head = '~' + sep; rest = full.slice(2); }
  else if (drive) { head = drive[0]; rest = full.slice(drive[0].length); }
  else if (full.startsWith('/') || full.startsWith('\\')) { head = sep; rest = full.slice(1); }
  // Off Windows a backslash is part of a folder's name (`/srv/client\api`), not a separator.
  const posix = /^~?\//.test(full) && !isCaseInsensitivePlatform(platform);
  const segments = rest.split(posix ? '/' : /[\\/]/).filter(Boolean);
  if (segments.length === 0) return full;
  const lead = head + '…' + sep;
  for (let k = segments.length - 1; k >= 1; k--) {
    const candidate = lead + segments.slice(-k).join(sep);
    if (candidate.length <= maxCh) return candidate;
  }
  const last = segments[segments.length - 1];
  if (last.length > 15) {
    const inside = lead + last.slice(0, 6) + '…' + last.slice(-8);
    if (inside.length <= maxCh) return inside;
  }
  return '…' + last.slice(-8);
}

/**
 * A shown path as what leads to the folder and the folder itself with its separator (`~/work`, `/web`), for a place
 * whose width only the layout knows: it cuts the first part before it touches the folder's own name.
 */
export function splitPlacePath(shown: string): { lead: string; name: string } {
  // The path's own separator is its first: in `/srv/a\b` the backslash is part of a Linux folder's name.
  const separator = /[\\/]/.exec(shown)?.[0] ?? '/';
  let end = shown.length;
  while (shown[end - 1] === separator) end--;
  const at = end > 0 ? shown.lastIndexOf(separator, end - 1) : -1;
  return at > 0 ? { lead: shown.slice(0, at), name: shown.slice(at) } : { lead: '', name: shown };
}

/**
 * Text elided in its middle to at most `maxCh` characters, keeping its distinguishing end: a branch
 * (`fix/in…onnect`), a name. The whole text when it fits.
 */
export function middleElide(text: string, maxCh: number): string {
  if (text.length <= maxCh || maxCh < 3) return text;
  const tail = Math.ceil((maxCh - 1) / 2);
  const head = maxCh - 1 - tail;
  return text.slice(0, head) + '…' + text.slice(text.length - tail);
}
