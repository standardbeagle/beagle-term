import { sessionManagerStore } from './session-manager.svelte';
import { send } from './messages';

/**
 * Where an agent chat was launched: the directory it started in and the connection key of the
 * host it runs on. Recorded in the attachment's `payload` and handed back on restore
 * (`RecordedAgentSession.launchCwd` / `launchHostKey`), so the chat can be tied to the
 * repository it was working in even after the session's own cwd has moved on.
 */
export interface AgentLaunch {
  launchCwd?: string;
  hostKey?: string;
}

/**
 * Launch facts by chat id, first record wins. A chat is recorded again on remount and on a
 * restored reattach; the session's cwd may have moved since, and the launch directory is a
 * fact about the START. Seeded from restored records ({@link rememberAgentLaunch}) so a
 * re-record after a reload sends the original back rather than overwriting it.
 */
const launches = new Map<string, AgentLaunch>();
const MAX_LAUNCHES = 512;

/** Restore's hand-off: a recorded chat's launch facts, kept so a re-record does not drift them. */
export function rememberAgentLaunch(id: string, launch: AgentLaunch) {
  if (!id || (!launch.launchCwd && !launch.hostKey) || launches.has(id)) return;
  if (launches.size >= MAX_LAUNCHES) {
    const oldest = launches.keys().next().value;
    if (oldest !== undefined) launches.delete(oldest);
  }
  launches.set(id, { ...launch });
}

/** Where a chat was launched, if recorded (§6.2: an agent belongs to its launch directory). */
export function agentLaunchOf(id: string | null | undefined): AgentLaunch | undefined {
  return id ? launches.get(id) : undefined;
}

/** Test use: forget every remembered launch. */
export function resetAgentLaunches() {
  launches.clear();
}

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
 *
 * `launchCwd` is the directory the chat started in, when the chat knows it; otherwise the
 * manager's cwd at the first record stands in. It and the manager's connection key go in the
 * attachment's `payload` ({@link AgentLaunch}); no payload is sent when neither is known.
 */
export function recordAgentAttachment(
  desktopId: string, id: string, kind: 'acp' | 'copilot' | 'claude',
  command: string, ownerProcessId: string | undefined, sessionManagerId: string | undefined,
  launchCwd?: string
) {
  const manager = sessionManagerId ? sessionManagerStore.getSessionManager(sessionManagerId) : undefined;
  if (!manager) {
    console.warn('recordAgentAttachment: no session manager for', sessionManagerId, '- recording without host fields');
  }
  rememberAgentLaunch(id, {
    launchCwd: launchCwd || manager?.cwd || undefined,
    hostKey: manager?.connectionKey || undefined
  });
  const launch = launches.get(id);
  const payload: AgentLaunch | undefined = launch
    ? {
        ...(launch.launchCwd ? { launchCwd: launch.launchCwd } : {}),
        ...(launch.hostKey ? { hostKey: launch.hostKey } : {})
      }
    : undefined;
  send('desktop:recordAttachment', {
    desktopId, id, kind, command,
    ownerProcessId,
    sourceKind: manager?.connectionKind,
    sourceUri: manager?.connectionUri,
    daemonInstanceId: manager?.daemonInstanceId,
    ...(payload ? { payload } : {})
  });
}
