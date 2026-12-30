/**
 * tests/Statewalk/models/window/host-back-is-listed.kdl against the real stores of hosts' desktops, connections and session managers.
 * This plays the backend, which holds each answer until the model gives it, and the rail, which has the connected hosts
 * listed whenever the set of connected hosts changed (NotOpenSection.svelte).
 */
import { connectionStore } from '$lib/stores/connection.svelte';
import { hostDesktopsStore } from '$lib/stores/host-desktops.svelte';
import { EPHEMERAL_SESSION, sessionManagerStore } from '$lib/stores/session-manager.svelte';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'a-host-that-was-down-when-asked';

/** The manager of the scenario before this one: its host is not one of this window's any more. */
let before: string | null = null;

export function start({ link }: ScenarioHost): Scenario {
  const id = crypto.randomUUID();
  /** Each time the page asked the host for its desktops: whom to answer, and whether that was done. */
  const asks: { correlationId: unknown; answered: boolean }[] = [];

  link.sent = ({ type, payload: { correlationId, host } }) => {
    if (type === 'sm:connect') {
      link.deliver({ type: 'sm:connected', payload: { correlationId, sessionManagerId: id, connectionKey: id, cwd: '/', env: {}, shell: '/bin/sh' } });
    } else if (type === 'desktop:list' && host === `wsl://${id}`) {
      asks.push({ correlationId, answered: false });
    }
  };
  sessionManagerStore.initialize();
  connectionStore.initialize();
  hostDesktopsStore.reset();
  if (before) link.deliver({ type: 'sm:retired', payload: { sessionManagerId: before } });
  before = id;
  // The page loads while the host is down: the manager it takes up reads connected, and nothing was said of the host yet.
  void sessionManagerStore.createSessionManager('wsl', `wsl://${id}`, undefined, EPHEMERAL_SESSION).then(() => hostDesktopsStore.refreshConnected());

  const hears = (state: string) => {
    link.deliver({ type: 'connection:stateChanged', payload: { connectionKey: id, state } });
    void hostDesktopsStore.refreshConnected();
  };
  const answer = (ask: number, payload: object) => {
    asks[ask].answered = true;
    link.deliver({ type: 'desktop:listed', payload: { correlationId: asks[ask].correlationId, host: `wsl://${id}`, ...payload } });
  };
  const refuse = () => answer(0, { status: 'unreachable' });
  const actions: Record<string, () => void> = {
    hearGone: () => hears('disconnected'),
    hearGoneAnswered: () => hears('disconnected'),
    comeBack: () => hears('connected'),
    refuse,
    refuseLate: refuse,
    answer: () => answer(1, { status: 'ok', desktops: [{ id: `d-${id}`, name: 'work', processes: [] }] })
  };

  const host = () => {
    const state = connectionStore.getConnectionState(id)?.state;
    return state === undefined ? 'Seen' : state === 'connected' ? 'Back' : state === 'disconnected' ? 'Gone' : `Other(${state})`;
  };
  const rail = () => {
    const listings = Object.values(hostDesktopsStore.listings);
    if (listings.length > 1) return `Other(${listings.length} listings)`;
    if (!listings.length || listings[0].status === 'loading') return 'Nothing';
    if (listings[0].status === 'unreachable') return 'Unreachable';
    return listings[0].status === 'ok' && !listings[0].stale && listings[0].desktops.length === 1 ? 'Listed' : `Other(${listings[0].status})`;
  };

  return {
    perform(action) {
      actions[action]?.();
      return action in actions;
    },
    observe(instance) {
      if (instance === 'host') return host();
      if (instance === 'rail') return rail();
      if (asks.length < 1 || asks.length > 2) return `Other(asked ${asks.length} times)`;
      if (instance === 'question') return asks[0].answered ? 'None' : host() === 'Seen' ? 'Out' : 'Forgotten';
      return asks.length === 1 ? 'NotAsked' : asks[1].answered ? 'Answered' : 'Asked';
    }
  };
}
