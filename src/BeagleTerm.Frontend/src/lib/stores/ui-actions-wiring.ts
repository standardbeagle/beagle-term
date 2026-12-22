/**
 * UI actions in the window's menus (docs/features/ui-actions.md): the menu items each place shows for its host's
 * actions, and what choosing one sends. A place passes its facts — its host's route, its target, its folder — and the
 * daemon decides the rest; this adds where the user was (the desktop in front and its focused terminal).
 */
import type { ContextMenuItem } from '$lib/components/ContextMenu.svelte';
import { desktopStore } from './desktop.svelte';
import { hostKeyOfRoute, hostLinks } from './host-links.svelte';
import { uiActionsStore, type ActionPlace } from './ui-actions.svelte';
import { actionMenuItems, type UiAction, type UiActionContext } from '$lib/utils/ui-actions';

/**
 * Where the user was when they chose: the desktop in front and, when its focused terminal is on the action's host,
 * that terminal (its pane, and the daemon process the host knows it by).
 */
export function chosenIn(sessionManagerId: string, path?: string | null): UiActionContext {
  const context: UiActionContext = {};
  if (path) context.path = path;
  const desktopId = desktopStore.activeDesktopId;
  if (!desktopId) return context;
  context.desktopId = desktopId;
  const desktop = desktopStore.desktops.find((d) => d.id === desktopId);
  const focused = desktop?.processes.find((p) => p.id === desktop.foregroundProcessId);
  if (focused) {
    const host = hostKeyOfRoute(sessionManagerId);
    const there = focused.sessionManagerId ? hostKeyOfRoute(focused.sessionManagerId) : undefined;
    if (host && there === host) {
      context.paneId = focused.id;
      if (focused.daemonProcessId) context.processId = focused.daemonProcessId;
    }
  }
  return context;
}

/** The route to ask a host's actions through: the one its list came by, else its link or a session there. */
export function actionRoute(hostKey: string | null | undefined): string | undefined {
  const key = hostKey ?? 'local';
  return uiActionsStore.routeOf(key) ?? hostLinks.routeTo(key);
}

/** Runs an action chosen at a place. */
export function runAt(place: ActionPlace, action: UiAction): void {
  if (!place.sessionManagerId) return;
  void uiActionsStore.run(place.sessionManagerId, action, chosenIn(place.sessionManagerId, place.path));
}

/** The place's actions as context-menu items, set off from the items before them by a rule. */
export function actionContextItems(place: ActionPlace, actions: readonly UiAction[] = uiActionsStore.at(place)): ContextMenuItem[] {
  return actionMenuItems(actions, (a) => runAt(place, a)).map((i, n) => ({
    label: i.label,
    title: i.title,
    testId: i.testId,
    action: i.run,
    ...(n === 0 ? { separatorBefore: true } : {})
  }));
}

/**
 * For a menu built once as it opens (the Projects lens, the sidebar): asks the host about the folder and waits a moment
 * for its answer, so the actions are in the menu when it appears. A slow host leaves them out rather than holding the
 * menu; they are there the next time it opens.
 */
export async function actionsWhenAsked(place: ActionPlace, waitMs = 400): Promise<ContextMenuItem[]> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  await Promise.race([
    uiActionsStore.ensure(place),
    new Promise<void>((resolve) => { timer = setTimeout(resolve, waitMs); })
  ]);
  clearTimeout(timer);
  return actionContextItems(place);
}
