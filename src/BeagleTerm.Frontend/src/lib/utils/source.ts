import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import type { ConnectionKind } from '$lib/types/session-models';
import { hostLabelOf } from './host-name';
import { managerConnectionKey } from './connection';

/**
 * Returns true when the connection kind routes through the workspace bridge
 * (remote PowerShell SDK on the target host) rather than creating a local session.
 *
 * SSH/workspace and WSL session managers execute through their remote bridge.
 * Local and Docker sessions use their own local/PTY creation paths.
 */
export function isRemoteSessionManager(sessionManagerId?: string): boolean {
  if (!sessionManagerId) return false;
  const sm = sessionManagerStore.getSessionManager(sessionManagerId);
  return sm?.connectionKind === 'ssh' || sm?.connectionKind === 'wsl';
}

/**
 * Returns true when file transfers (download/upload) are supported for the session manager.
 * Includes SSH and WSL connections where the backend can transfer files via the session bridge.
 */
export function isTransferEligible(sessionManagerId?: string): boolean {
  if (!sessionManagerId) return false;
  const sm = sessionManagerStore.getSessionManager(sessionManagerId);
  if (!sm) return false;
  return sm.connectionKind === 'ssh' || sm.connectionKind === 'wsl';
}

/**
 * Returns true when dropped files and folders can be uploaded INTO the session manager's host.
 * Every connected session qualifies, local included: a local drop is a copy, and the same
 * `transfer:uploadTree` message handles it — the transport decides the mechanism. Distinct from
 * `isTransferEligible`, which gates the per-row Download actions that only make sense remotely.
 */
export function isUploadEligible(sessionManagerId?: string): boolean {
  if (!sessionManagerId) return false;
  return sessionManagerStore.getSessionManager(sessionManagerId) !== undefined;
}

/**
 * Returns the connection kind for a session manager, defaulting to 'local'.
 */
export function getConnectionKind(sessionManagerId?: string): ConnectionKind {
  if (!sessionManagerId) return 'local';
  const sm = sessionManagerStore.getSessionManager(sessionManagerId);
  return sm?.connectionKind ?? 'local';
}

/**
 * The name of the host a session manager runs on, by THE host-name rule (`hostLabelOf`: the
 * computer's name, never the address its URI was written with), or undefined for a local one.
 */
export function getHostname(sessionManagerId?: string): string | undefined {
  if (!sessionManagerId) return undefined;
  const sm = sessionManagerStore.getSessionManager(sessionManagerId);
  if (!sm?.connectionUri) return undefined;
  const key = managerConnectionKey(sm);
  return key ? hostLabelOf(key, sm.hostLabel) : sm.hostLabel ?? uriHost(sm.connectionUri);
}

/**
 * A connection URI without its scheme — the host part the UI labels a tab with. The scheme is
 * case-insensitive (the backend parses `WORKSPACE://` like `workspace://`), and six hand-written
 * copies of a lowercase-only strip used to label such a tab with the whole URI.
 */
export function uriHost(uri: string): string {
  return uri.replace(/^[a-z][a-z0-9+.-]*:\/\//i, '').replace(/\?.*$/, '');
}
