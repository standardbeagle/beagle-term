/**
 * "Fleet" in the go-to overlay's command results: opens the Fleet panel. A window command, not a
 * project one, so it is offered with or without a code project.
 */
import { fleetPanel } from '$lib/stores/fleet-allocation.svelte';
import { matchesWords, type SearchContext, type SearchHit, type SearchSource } from './search-sources';

const KEYWORDS = 'fleet machines allocations bookings queues agents slots leases runners worktrees tman';

export function createFleetCommandSource(open: () => void = () => fleetPanel.open()): SearchSource {
  return {
    id: 'fleet-command',
    label: 'Window',
    owner: 'builtin',
    minQueryLength: 2,
    maxHits: 1,
    search(ctx: SearchContext): SearchHit[] {
      if (!matchesWords(`Fleet ${KEYWORDS}`, ctx.query)) return [];
      return [{
        key: 'fleet',
        title: 'Fleet',
        detail: 'Machines, bookings, agents and leases across the fleet',
        badge: 'panel',
        score: matchesWords('Fleet', ctx.query) ? 0.95 : 0.7,
        activate: { to: 'call', run: open }
      }];
    }
  };
}
