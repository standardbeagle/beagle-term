import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import type { ConnectionKind } from '$lib/types/session-models';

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
 * Returns the connection kind for a session manager, defaulting to 'local'.
 */
export function getConnectionKind(sessionManagerId?: string): ConnectionKind {
  if (!sessionManagerId) return 'local';
  const sm = sessionManagerStore.getSessionManager(sessionManagerId);
  return sm?.connectionKind ?? 'local';
}

/**
 * Returns the hostname derived from the connection URI, or undefined for local connections.
 */
export function getHostname(sessionManagerId?: string): string | undefined {
  if (!sessionManagerId) return undefined;
  const sm = sessionManagerStore.getSessionManager(sessionManagerId);
  if (!sm?.connectionUri) return undefined;
  return sm.connectionUri.replace(/^[a-z]+:\/\//, '');
}
