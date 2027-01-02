/**
 * UI actions in Go to (Ctrl+Alt+G), the command palette (docs/features/ui-actions.md): the `palette` actions of the
 * focused terminal's host — this computer's when no terminal is in front — and, when the window knows where that
 * terminal stands, only those its host says apply to that folder. Choosing one runs it there, with the terminal's
 * desktop, pane and daemon process as the facts of where it was chosen.
 */
import { desktopStore } from './desktop.svelte';
import { processConnectionKey } from './connection.svelte';
import { terminalPlace } from './process-identity';
import { uiActionsStore, type ActionPlace } from './ui-actions.svelte';
import { actionRoute } from './ui-actions-wiring';
import { registerSearchSource, type SearchHit } from '$lib/utils/search-sources';
import { actionSearchHits, type UiActionContext } from '$lib/utils/ui-actions';

/** How long the palette waits for a host to say which actions apply to the focused terminal's folder. */
const APPLICABLE_WAIT_MS = 600;

/** Where the palette's actions run: the focused terminal's host and folder, and the facts of that terminal. */
export function paletteTarget(): { place: ActionPlace; context: UiActionContext } | null {
  const desktopId = desktopStore.activeDesktopId;
  const desktop = desktopStore.desktops.find((d) => d.id === desktopId);
  const focused = desktop?.processes.find((p) => p.id === desktop.foregroundProcessId);
  if (!focused) {
    const sessionManagerId = actionRoute('local');
    return sessionManagerId
      ? { place: { sessionManagerId, target: 'palette' }, context: desktopId ? { desktopId } : {} }
      : null;
  }
  const sessionManagerId = focused.sessionManagerId ?? actionRoute(processConnectionKey(focused));
  if (!sessionManagerId) return null;
  const where = terminalPlace(focused);
  // A folder on a far host behind ssh is not on this terminal's host: the action would be told of a path it has not.
  const path = where.remoteHost ? undefined : where.cwd ?? undefined;
  const context: UiActionContext = { ...(path ? { path } : {}), ...(desktopId ? { desktopId } : {}), paneId: focused.id };
  if (focused.daemonProcessId) context.processId = focused.daemonProcessId;
  return { place: { sessionManagerId, target: 'palette', path }, context };
}

async function search(query: string, signal: AbortSignal): Promise<SearchHit[]> {
  const target = paletteTarget();
  if (!target) return [];
  if (target.place.path) {
    let timer: ReturnType<typeof setTimeout> | undefined;
    await Promise.race([
      uiActionsStore.ensure(target.place),
      new Promise<void>((resolve) => {
        timer = setTimeout(resolve, APPLICABLE_WAIT_MS);
        signal.addEventListener('abort', () => resolve(), { once: true });
      })
    ]);
    clearTimeout(timer);
  }
  if (signal.aborted) return [];
  const sm = target.place.sessionManagerId!;
  return actionSearchHits(query, uiActionsStore.at(target.place), (a) => void uiActionsStore.run(sm, a, target.context));
}

let registered = false;

/** Registered once, at startup (window-start.ts). */
export function registerUiActionSearch(): void {
  if (registered) return;
  registered = true;
  registerSearchSource({
    id: 'ui-actions', label: 'Actions', owner: 'builtin', minQueryLength: 2, maxHits: 6,
    search: ({ query, signal }) => search(query, signal)
  });
}
