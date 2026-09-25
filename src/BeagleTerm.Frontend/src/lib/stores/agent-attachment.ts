import { sessionManagerStore } from './session-manager.svelte';
import { send } from './messages';

/**
 * Records an agent chat against its desktop so a reload can reattach it.
 *
 * The OWNER is the chat slot's own `ownerProcessId`, passed in — the process the chat was opened
 * from or restored against. It is the single source of truth. This used to be resolved here from
 * `sessionManagerId` (`p.sessionManagerId === sessionManagerId`), which matched any unconnected
 * or inert tile whose manager was not yet attached (`undefined === undefined`) and attributed the
 * chat to the wrong pane. An unknown owner is recorded as undefined, never guessed: restore adopts
 * an ownerless record under the desktop's foreground process, which is a decision it can make
 * against the live layout.
 *
 * The host fields still come from the session manager the caller names: sourceKind/sourceUri
 * place the chat's host, and daemonInstanceId is what separates "the agent exited" from "the
 * daemon restarted" on restore. Missing manager is a degraded record, not a throw — the caller
 * (`*:created`) does not catch, so throwing aborted the bind and hung the chat.
 */
export function recordAgentAttachment(
  desktopId: string, id: string, kind: 'acp' | 'copilot' | 'claude',
  command: string, ownerProcessId: string | undefined, sessionManagerId: string | undefined
) {
  const manager = sessionManagerId ? sessionManagerStore.getSessionManager(sessionManagerId) : undefined;
  if (!manager) {
    console.warn('recordAgentAttachment: no session manager for', sessionManagerId, '- recording without host fields');
  }
  send('desktop:recordAttachment', {
    desktopId, id, kind, command,
    ownerProcessId,
    sourceKind: manager?.connectionKind,
    sourceUri: manager?.connectionUri,
    daemonInstanceId: manager?.daemonInstanceId
  });
}
