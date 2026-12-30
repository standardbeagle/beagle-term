/**
 * tests/Statewalk/models/window/retired-manager.kdl against the real session managers' store. This plays the backend, which says that a
 * manager's server was replaced, and whose late word about the manager's old connection comes before that or after it.
 */
import { EPHEMERAL_SESSION, sessionManagerStore } from '$lib/stores/session-manager.svelte';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'one-replaced-server';

export function start({ link }: ScenarioHost): Scenario {
  const id = crypto.randomUUID();
  const key = `me@${id}:22`, uri = `workspace://${key}`;
  let told = false;
  let read = false;

  link.sent = ({ type, payload: { correlationId } }) => {
    if (type === 'sm:connect') {
      link.deliver({ type: 'sm:connected', payload: { correlationId, sessionManagerId: id, connectionKey: key, cwd: '/', env: {}, shell: '/bin/sh' } });
    }
  };
  sessionManagerStore.initialize();
  void sessionManagerStore.createSessionManager('ssh', uri, undefined, EPHEMERAL_SESSION);

  const lateWord = () => {
    read = true;
    link.deliver({ type: 'sm:state-changed', payload: { sessionManagerId: id, state: 'connected' } });
    link.deliver({ type: 'connection:stateChanged', payload: { sessionId: id, state: 'connected' } });
  };
  const actions: Record<string, () => void> = {
    tell: () => {
      told = true;
      link.deliver({ type: 'sm:retired', payload: { sessionManagerId: id, reason: 'daemon-restarted' } });
    },
    readBefore: lateWord,
    readAfter: lateWord
  };
  const entry = () => {
    const offered = sessionManagerStore.managersOn(key).length === 1;
    const connected = sessionManagerStore.getConnectedSessionManagerIds().includes(id);
    if (offered && connected) return 'Connected';
    const named = sessionManagerStore.getSessionManager(id)?.connectionUri === uri;
    return !offered && !connected && named ? 'Retired' : `Other(offered ${offered}, connected ${connected}, named ${named})`;
  };

  return {
    perform(action) {
      actions[action]?.();
      return action in actions;
    },
    observe: (instance) => (instance === 'old' ? entry() : instance === 'news' ? (told ? 'Told' : 'Untold') : read ? 'Read' : 'Coming')
  };
}
