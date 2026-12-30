import { SvelteMap } from 'svelte/reactivity';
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
    case 'psremote':
      return 'psremote';
    case 'mosh':
      return 'mosh';
    case 'local':
    default:
      return 'local';
  }
}

/** The kind a process source's URI names, by its scheme, read without regard to case as the backend does. */
export function connectionKindFromUri(uri: string): ConnectionKind {
  return connectionKindFromString(uri.slice(0, Math.max(0, uri.indexOf('://'))).toLowerCase());
}

/**
 * The connection keys the BACKEND resolved for URIs this page connected with, URI -> key.
 *
 * Only the backend knows what a URI resolves to — the default user, the default port, the alias
 * in an SSH config — and it reports its answer with every connect's progress, failure and reply
 * (`sm:connecting`, `sm:error`, `sm:connected`). A process that has not connected yet, or whose
 * connect failed, has no session manager to ask, so it is keyed by its URI; parsing that URI
 * gave `u@h` for `workspace://u@h` while the connection's state is reported under `u@h:22`, so a
 * tile's "connecting" and "failed" states matched nothing and the tile said nothing.
 * Reactive, so a value derived from the parse is recomputed once the backend's key arrives.
 */
const learnedKeys = new SvelteMap<string, string>();

/** Records the backend's connection key for a URI this page connected with. Empty is nothing. */
export function learnConnectionKey(uri: unknown, connectionKey: unknown): void {
  if (typeof uri !== 'string' || uri === '') return;
  if (typeof connectionKey !== 'string' || connectionKey === '') return;
  if (learnedKeys.get(uri) !== connectionKey) learnedKeys.set(uri, connectionKey);
}

/** The backend's own key for a URI, once it has reported one; never a parse. */
export function learnedConnectionKey(uri: string): string | undefined {
  return learnedKeys.get(uri);
}

/** Test seam. */
export function resetLearnedConnectionKeys(): void {
  learnedKeys.clear();
}

/**
 * The connectionKey of a process source URI: the backend's answer for it once a connect has
 * reported one (`learnConnectionKey`), else a parse of the URI:
 * workspace://user@host:port  ->  user@host:port
 * wsl://Ubuntu                ->  Ubuntu
 * Returns undefined for local processes or missing URIs.
 *
 * Lives here, not in the connection store, so the session-manager store can key its managers
 * without importing the store that imports it.
 */
export function connectionKeyFromUri(uri?: string): string | undefined {
  if (!uri) return undefined;
  const learned = learnedKeys.get(uri);
  if (learned) return learned;
  const match = uri.match(/^(workspace|wsl|ssh):\/\/(.*)$/i);
  if (!match) return undefined;
  // `wsl://` names the default distro, which the backend keys as "default". Reading it as "no
  // key" made a default-distro WSL tab follow the LOCAL daemon's connection state.
  if (match[1].toLowerCase() === 'wsl') return match[2] || 'default';
  return match[2] || undefined;
}

/**
 * Whether two connection keys name one machine. A process that has not connected is keyed by its URI, which leaves the
 * default port out (`u@h`), and by `u@h:22` once it has. The daemon's rule (`ConsoleSettings.IsSameMachine`).
 */
export function isSameMachine(a: string, b: string): boolean {
  const withPort = (key: string) => (/@[^:@]+$/.test(key) ? `${key}:22` : key);
  return withPort(a) === withPort(b);
}

const HOST_ROUTE = 'host:';

/** The route id of a host itself (stores/host-links.svelte.ts), linked or not. */
export const hostRouteId = (connectionKey: string): string => HOST_ROUTE + connectionKey;

/** The host a host route's id names; undefined for a session manager's id. */
export const hostKeyOfRouteId = (id: string): string | undefined =>
  id.startsWith(HOST_ROUTE) ? id.slice(HOST_ROUTE.length) || undefined : undefined;

/**
 * The connection key a session manager lives on: `local` for a local one, else the key the
 * backend sent with it, else (a manager adopted from an older backend) its URI's.
 *
 * The one copy: five stores spelled `sm.connectionKey ?? connectionKeyFromUri(sm.connectionUri)`
 * out for themselves.
 */
export function managerConnectionKey(sm: {
  connectionKind?: string | null;
  connectionKey?: string | null;
  connectionUri?: string | null;
}): string | undefined {
  if (sm.connectionKind === 'local') return 'local';
  return sm.connectionKey || connectionKeyFromUri(sm.connectionUri ?? undefined);
}
