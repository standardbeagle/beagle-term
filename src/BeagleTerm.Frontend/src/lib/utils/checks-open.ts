/**
 * Opens the Checks panel for a recognised run (docs/features/checks.md): on the desktop showing the
 * terminal it ran in, bound to (that host, the run's repository) and owned by that terminal's tab —
 * the same identity a git panel has, so it restores the same way. Only on the user's click: a check
 * never opens a panel by itself.
 */
import { desktopStore } from '$lib/stores/desktop.svelte';
import { widgetPanelStore, type WidgetPanel } from '$lib/stores/widget-panels.svelte';
import { checksStore } from '$lib/stores/checks.svelte';
import { hostLinks, hostKeyOfRoute } from '$lib/stores/host-links.svelte';
import type { CheckRun } from './checks';

/** A session on the host a run was heard from. */
const sessionOnHost = (run: CheckRun): string | undefined => hostLinks.managerOn(hostKeyOfRoute(run.hostSessionManagerId) ?? '');

/** The tab a run's terminal belongs to: its session manager's process, else one on its host. */
function ownerOf(run: CheckRun): { desktopId: string; processId: string } | undefined {
  return (run.sessionManagerId && desktopStore.findProcessBySessionManagerId(run.sessionManagerId))
    || desktopStore.findProcessBySessionManagerId(sessionOnHost(run) ?? '')
    || undefined;
}

// A failed check raises attention on the desktop showing the terminal it ran in. Registered here, where
// the window's checks UI starts, so the desktop store need not know about checks at all.
checksStore.setDesktopResolver({
  desktopFor: (run) => {
    const hit = ownerOf(run);
    if (!hit) return null;
    return { desktopId: hit.desktopId, desktopName: desktopStore.desktops.find((d) => d.id === hit.desktopId)?.name };
  }
});

export function openChecksPanel(run: CheckRun, fallbackDesktopId?: string | null): WidgetPanel | null {
  const hit = ownerOf(run);
  const desktopId = hit?.desktopId ?? fallbackDesktopId ?? desktopStore.activeDesktopId;
  const sessionManagerId = sessionOnHost(run) ?? run.hostSessionManagerId ?? run.sessionManagerId;
  const repoPath = run.repoRoot ?? run.cwd;
  if (!desktopId || !sessionManagerId || !repoPath) return null;
  return widgetPanelStore.open(desktopId, 'checks', { sessionManagerId, repoPath }, null, hit?.processId ?? null);
}
