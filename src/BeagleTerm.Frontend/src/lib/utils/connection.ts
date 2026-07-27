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
