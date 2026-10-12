/**
 * Resolve a path typed at the prompt against the session's cwd, for a capability whose contract
 * demands an ABSOLUTE host path (`DbConnectRequest`).
 *
 * `/edit` and `/view` hand a relative path to `file:*`, which resolves it on the daemon against
 * the same session cwd; `db:connect` does not accept one, so the frontend joins it here with the
 * cwd the server reported for that session (`sessionManagerStore.getCwd`). The separator follows
 * the cwd's own flavour — a WSL/SSH session's cwd is POSIX even though the GUI runs on Windows.
 *
 * Returns null when the path is relative and there is no cwd to resolve it against.
 */
export function resolveHostPath(input: string, cwd: string | null | undefined): string | null {
  const path = unquote(input.trim());
  if (!path) return null;
  if (isAbsoluteHostPath(path)) return path;
  if (!cwd) return null;

  const windows = /^[A-Za-z]:[\\/]/.test(cwd) || cwd.startsWith('\\\\');
  const separator = windows ? '\\' : '/';
  const relative = windows ? path.replace(/\//g, '\\') : path;
  const base = cwd.endsWith('/') || cwd.endsWith('\\') ? cwd.slice(0, -1) : cwd;
  const trimmed = relative.startsWith(`.${separator}`) ? relative.slice(2) : relative;
  return `${base}${separator}${trimmed}`;
}

/**
 * The directory holding `path`, in the path's own flavour. A drive root keeps its separator:
 * the parent of `C:\file.txt` is `C:\`, not `C:` — that one is drive-RELATIVE and means the
 * drive's current directory, which is somewhere else entirely. Empty when `path` names no parent.
 */
export function parentDirectory(path: string): string {
  const cut = Math.max(path.lastIndexOf('/'), path.lastIndexOf('\\'));
  if (cut < 0) return '';
  if (cut === 0) return path.slice(0, 1);
  const parent = path.slice(0, cut);
  return /^[A-Za-z]:$/.test(parent) ? path.slice(0, cut + 1) : parent;
}

/** A fully qualified Windows path, a UNC path, or a POSIX-rooted one. Mirrors `DbConnectRequest.IsAbsoluteHostPath`. */
export function isAbsoluteHostPath(path: string): boolean {
  return /^[A-Za-z]:[\\/]/.test(path) || path.startsWith('\\\\') || (path.length > 1 && path.startsWith('/'));
}

function unquote(value: string): string {
  if (value.length >= 2 && (value[0] === '"' || value[0] === "'") && value[value.length - 1] === value[0]) {
    return value.slice(1, -1);
  }
  return value;
}
