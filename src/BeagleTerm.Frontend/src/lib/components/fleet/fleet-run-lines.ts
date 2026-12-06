/**
 * Fleet runs as Projects info lines (spec v11 §6.6), registered with core's run-line sources from here
 * — fleet's own code — so core never names fleet (.claude/rules/fleet-is-a-plugin.md).
 *
 * A fleet run is a tman run or CI runner job the daemon grouped `build`/`test`/`ci` (FleetLiveRuns.cs),
 * live only (running or waiting). It names only its repository, so the lens gives it to the one git
 * project of that name. A click opens the Fleet panel at the run's host. While a Projects lens is
 * shown, the allocation store is kept fed (it is ref-counted).
 */
import { fleetAllocationStore, fleetPanel } from '$lib/stores/fleet-allocation.svelte';
import { machineHostName } from '$lib/utils/fleet-view';
import { runLineSources, type RunLineSource } from '$lib/stores/run-line-sources.svelte';
import { epochMs, type RunLine } from '$lib/utils/project-runs';
import type { FleetAllocation } from '$lib/types/fleet';

export const FLEET_RUN_SOURCE = 'fleet';

/**
 * A fleet allocation as a line, when it is a build, test or CI run the daemon grouped (`group`) and
 * names its repository; null otherwise (an agent's slot, a service, a lease, `other` work).
 */
export function fleetRunLine(a: FleetAllocation, host: string): RunLine | null {
  if (!a.repo || (a.group !== 'build' && a.group !== 'test' && a.group !== 'ci')) return null;
  const waiting = a.state === 'waiting';
  const startedAt = epochMs(waiting ? a.queuedAt : (a.admittedAt ?? a.queuedAt));
  if (startedAt === undefined) return null;
  return {
    id: `${FLEET_RUN_SOURCE}:${a.id}`,
    source: FLEET_RUN_SOURCE,
    kind: a.group,
    name: a.name || a.program || String(a.kind),
    state: waiting ? 'waiting' : 'running',
    detail: waiting ? `waiting for ${a.machine}` : `on ${a.machine}`,
    startedAt,
    repoName: a.repo,
    openLabel: 'Open in Fleet',
    openHint: 'opens the Fleet panel',
    open: () => fleetPanel.open(host)
  };
}

export const fleetRunLineSource: RunLineSource = {
  id: FLEET_RUN_SOURCE,
  lines() {
    const snap = fleetAllocationStore.snapshot;
    if (!snap) return [];
    const hostOf = new Map(snap.machines.map((m) => [m.name, machineHostName(m) ?? m.name]));
    const out: RunLine[] = [];
    for (const a of snap.allocations) {
      const line = fleetRunLine(a, hostOf.get(a.machine) ?? a.machine);
      if (line) out.push(line);
    }
    return out;
  },
  start: () => fleetAllocationStore.start()
};

runLineSources.register(fleetRunLineSource);
