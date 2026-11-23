import type { ConnectionKind } from '$lib/types/session-models';

/**
 * Derives a ConnectionKind from a connection selection's kind string.
 * Returns 'local' for unrecognized or empty kinds.
 */
export function connectionKindFromString(kind: string): ConnectionKind {
  switch (kind) {
    case 'ssh':
    case 'workspace':
      return 'ssh';
    case 'wsl':
      return 'wsl';
    case 'docker':
      return 'docker';
    case 'local':
    default:
      return 'local';
  }
}

/**
 * Derive a connectionKey from a process source URI.
 * workspace://user@host:port  ->  user@host:port
 * wsl://Ubuntu                ->  Ubuntu
 * Returns undefined for local processes or missing URIs.
 *
 * Lives here, not in the connection store, so the session-manager store can key its managers
 * without importing the store that imports it.
 */
export function connectionKeyFromUri(uri?: string): string | undefined {
  if (!uri) return undefined;
  const match = uri.match(/^(workspace|wsl|ssh):\/\/(.*)$/);
  if (!match) return undefined;
  // `wsl://` names the default distro, which the backend keys as "default". Reading it as "no
  // key" made a default-distro WSL tab follow the LOCAL daemon's connection state.
  if (match[1] === 'wsl') return match[2] || 'default';
  return match[2] || undefined;
}
