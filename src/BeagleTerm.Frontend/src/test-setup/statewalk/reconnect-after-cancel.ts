/**
 * tests/Statewalk/models/window/reconnect-after-cancel.kdl against the real session managers' store. This plays the backend: it says
 * what becomes of the reconnect, and answers a Cancel and a Reconnect as received, which says nothing of how they end.
 */
import { EPHEMERAL_SESSION, sessionManagerStore } from '$lib/stores/session-manager.svelte';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'a-session-that-is-reconnecting';

const CONFIRM_MS = 10_000;

/** The deadlines of ten seconds that run: once a request is answered, only a Cancel's is left. */
function runningDeadlines(): Set<unknown> {
  const running = new Set<unknown>();
  const { setTimeout: set, clearTimeout: clear } = globalThis;
  globalThis.setTimeout = ((act: () => void, ms?: number) => {
    const timer = set(() => { running.delete(timer); act(); }, ms);
    if (ms === CONFIRM_MS) running.add(timer);
    return timer;
  }) as typeof setTimeout;
  globalThis.clearTimeout = ((timer: Parameters<typeof clearTimeout>[0]) => { running.delete(timer); clear(timer); }) as typeof clearTimeout;
  return running;
}

export function start({ link, passTime }: ScenarioHost): Scenario {
  const id = crypto.randomUUID();
  const deadlines = runningDeadlines();
  let asked: 'None' | 'Cancel' | 'Reconnect' = 'None';
  const says = (state: string) => link.deliver({ type: 'sm:state-changed', payload: { sessionManagerId: id, state } });

  link.sent = ({ type, payload }) => {
    const { correlationId } = payload;
    if (type === 'sm:connect') {
      link.deliver({ type: 'sm:connected', payload: { correlationId, sessionManagerId: id, cwd: '/', env: {}, shell: '/bin/sh' } });
    } else if (type === 'sm:cancel-reconnect' || type === 'sm:reconnect') {
      asked = type === 'sm:reconnect' ? 'Reconnect' : 'Cancel';
      link.deliver({ type: `${type}:result`, payload: { correlationId, sessionManagerId: id } });
    }
  };
  sessionManagerStore.initialize();
  void sessionManagerStore.createSessionManager('ssh', `ssh://${id}`, undefined, EPHEMERAL_SESSION).then(() => says('reconnecting'));

  const pass = () => passTime(CONFIRM_MS);
  const actions: Record<string, () => void> = {
    comesBack: () => says('connected'),
    fails: () => says('failed'),
    timerFires: pass,
    tenSecondsPass: pass,
    cancels: () => sessionManagerStore.cancelReconnect(id),
    reconnects: () => void sessionManagerStore.reconnect(id)
  };
  const sessionState = () => {
    const state = sessionManagerStore.getSessionManager(id)?.state;
    return { reconnecting: 'Reconnecting', connected: 'Connected', failed: 'Lost', disconnected: 'EndedByTheWindow' }[state as string] ?? `Other(${state})`;
  };

  return {
    perform(action) {
      actions[action]?.();
      return action in actions;
    },
    observe(instance) {
      if (instance === 's') return sessionState();
      if (instance === 't') return deadlines.size === 0 ? 'Idle' : deadlines.size === 1 ? 'Armed' : `Other(${deadlines.size} deadlines)`;
      return asked;
    }
  };
}
