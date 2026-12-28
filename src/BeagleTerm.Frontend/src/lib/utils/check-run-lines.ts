/**
 * Check runs as info lines (spec v11 §6.6): what the daemon recognised as a build, test or lint — in a
 * terminal, `bctl op start`, `bctl check report` (docs/features/checks.md) — under the
 * project its repository is in. A run is placed by its `repoRoot`/`cwd` on the host it ran on, through
 * the Projects store's own path rule; a click opens the Checks panel beside the terminal it ran in.
 */
import { checksStore } from '$lib/stores/checks.svelte';
import { hostKeyOfRoute } from '$lib/stores/host-links.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
import { railStore } from '$lib/stores/rail.svelte';
import { runLineSources, type RunLineSource } from '$lib/stores/run-line-sources.svelte';
import { openChecksPanel } from './checks-open';
import { countsLabel, type CheckRun } from './checks';
import { epochMs, type RunLine } from './project-runs';
import { outcomeAlerts } from './run-outcome';

export const CHECK_RUN_SOURCE = 'check';

/** Opens a run's Checks panel and goes to the desktop it opened on; says so when it cannot. */
export function openCheckRun(run: CheckRun): void {
  const panel = openChecksPanel(run);
  if (!panel) {
    railStore.say(`Couldn't open the checks for ${run.tool}: its host is not connected.`);
    return;
  }
  // Opened beside the terminal the run was in, which may be another desktop: go there, and from under a planning page.
  planView.close();
  const at = desktopStore.desktops.find((d) => widgetPanelStore.panelsFor(d.id).includes(panel));
  if (at && at.id !== desktopStore.activeDesktopId) desktopStore.setActiveDesktop(at.id);
}

/** A check run as a line, without its project (the source resolves that from its path). */
export function checkRunLine(run: CheckRun): RunLine | null {
  const startedAt = epochMs(run.startedAt);
  if (startedAt === undefined) return null;
  return {
    id: `${CHECK_RUN_SOURCE}:${run.id}`,
    source: CHECK_RUN_SOURCE,
    kind: run.kind,
    name: run.tool,
    state: run.state,
    alerts: outcomeAlerts(run.outcome),
    detail: run.state === 'running' && !run.counts.passed && !run.counts.failed && !run.counts.errors ? 'running' : countsLabel(run),
    startedAt,
    endedAt: epochMs(run.endedAt ?? undefined),
    openLabel: 'Open checks',
    openHint: 'opens its checks',
    opensWork: true,
    open: () => openCheckRun(run)
  };
}

export const checkRunLineSource: RunLineSource = {
  id: CHECK_RUN_SOURCE,
  lines(ctx) {
    const out: RunLine[] = [];
    for (const run of checksStore.all) {
      const line = checkRunLine(run);
      const path = run.repoRoot ?? run.cwd;
      if (!line || !path || !run.hostSessionManagerId) continue;
      const host = hostKeyOfRoute(run.hostSessionManagerId);
      // Its host is no longer reachable from here: no host to ask, so no project to name.
      if (!host) continue;
      const key = ctx.projectKeyOf(host, path);
      if (key) out.push({ ...line, projectKey: key });
    }
    return out;
  }
};

runLineSources.register(checkRunLineSource);
