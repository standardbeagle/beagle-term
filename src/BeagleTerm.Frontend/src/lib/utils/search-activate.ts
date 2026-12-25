/**
 * Performs a search hit's `activate` — the one place a source's data becomes a desktop action.
 * Files open in the desktop's editor overlay at the hit's line, through the project's owner
 * process (so the file is read on the project's host); panels open on the project's binding.
 */
import { projectPath } from '$lib/stores/code-intel.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import type { OverlayManager } from '$lib/stores/overlay-manager.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
import type { SearchActivate, SearchProject } from './search-sources';

/** `overlays` is the app's overlay manager — a component context, so the caller hands it over. */
export function activateSearchHit(
  activate: SearchActivate,
  project: SearchProject | null,
  overlays: Pick<OverlayManager, 'getOrCreateOverlay' | 'openEditor'>
): void {
  if (activate.to === 'call') {
    activate.run();
    return;
  }
  if (!project) return;
  // What it opens is on the desktop, and a planning page would lie over it.
  planView.close();
  desktopStore.setActiveDesktop(project.desktopId);
  if (activate.to === 'file') {
    const overlay = overlays.getOrCreateOverlay(project.desktopId);
    overlays.openEditor(overlay, projectPath(project.root, activate.path), {
      ownerProcessId: project.ownerProcessId ?? undefined,
      line: activate.line,
      column: activate.column
    });
    return;
  }
  widgetPanelStore.open(
    project.desktopId,
    activate.kind,
    { sessionManagerId: project.sessionManagerId, repoPath: project.root },
    activate.args ?? null,
    project.ownerProcessId
  );
}
