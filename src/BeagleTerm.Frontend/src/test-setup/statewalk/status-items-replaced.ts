/**
 * tests/Statewalk/models/window/status-items-replaced.kdl against the real store of status items, over the real message bus. This plays
 * the two servers, one after the other on the same host, and the rest of the window, which knows what host a route is to.
 */
import { statusItemsStore } from '$lib/stores/status-items.svelte';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'one-host-replaced';

export function start({ link }: ScenarioHost): Scenario {
  const host = crypto.randomUUID();
  const heard = (server: string, route: string) => link.deliver({
    type: 'status:changed',
    payload: {
      sessionManagerId: route, daemonInstanceId: server,
      items: [{ id: 'build', source: 'pushed', key: 'build', text: server, clickAction: 'focus' }]
    }
  });
  statusItemsStore.reset();
  statusItemsStore.setDeps({
    hostOf: (route) => (route.startsWith(host) ? { key: host, label: 'box' } : null),
    connectedHosts: () => [],
    configured: () => null
  });
  statusItemsStore.start();
  heard('old', `${host}/first-tab`);

  const shown = (server: string) => {
    const count = statusItemsStore.items.filter((item) => item.text === server).length;
    return count > 1 ? `Other(${count} times)` : count === 1;
  };

  return {
    perform(action) {
      if (action !== 'hear') return false;
      // On another tab of the host than the one that heard the old server.
      heard('new', `${host}/second-tab`);
      return true;
    },
    observe(instance) {
      const on = shown(instance);
      return typeof on === 'string' ? on : on ? 'Shown' : instance === 'old' ? 'Dropped' : 'Unheard';
    }
  };
}
