import { desktopStore } from './desktop.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { send } from './messages';

/** A chat's host is the session it bound to, not whichever process is foreground later. */
export function recordAgentAttachment(
  desktopId: string, id: string, kind: 'acp' | 'copilot' | 'claude',
  command: string, sessionManagerId: string | undefined
) {
  const manager = sessionManagerId ? sessionManagerStore.getSessionManager(sessionManagerId) : undefined;
  if (!manager) {
    // Called from a `*:created` handler before the session manager is populated in the store
    // (e.g. reattach races), or with no session manager at all. Record the attachment anyway,
    // just without the host fields the manager would have supplied — same degrade as
    // `daemonInstanceIdFor(undefined)` elsewhere. Throwing here hung the chat: the caller never
    // catches it, so the created handler aborts mid-bind and the panel never finishes attaching.
    console.warn('recordAgentAttachment: no session manager for', sessionManagerId, '- recording without host fields');
  }
  const owner = desktopStore.desktops.find(d => d.id === desktopId)
    ?.processes.find(p => p.sessionManagerId === sessionManagerId);
  send('desktop:recordAttachment', {
    desktopId, id, kind, command,
    ownerProcessId: owner?.id,
    sourceKind: manager?.connectionKind,
    sourceUri: manager?.connectionUri,
    daemonInstanceId: manager?.daemonInstanceId
  });
}
