/** What a row of the Projects lens (ProjectsLens) offers in its menu, and the place its actions are for. */
import { hostUriOf } from '$lib/utils/connection-summary';
import { isEmptyPinned, pinOf, type ProjectPin, type ProjectMember, type RecentProject } from '$lib/utils/rail-projects';
import { projectRegistry, type RegistryProject } from '$lib/stores/project-registry.svelte';
import type { projectsStore } from '$lib/stores/projects.svelte';
import { railStore } from '$lib/stores/rail.svelte';
import { notices } from '$lib/stores/posts.svelte';
import { isUnconfirmed } from '$lib/stores/given-list.svelte';
import type { ActionPlace } from '$lib/stores/ui-actions.svelte';
import { actionRoute } from '$lib/stores/ui-actions-wiring';
import type { ContextMenuItem } from '../ContextMenu.svelte';
import type { ProjectRow } from './project-rows';

/** A Recent project's New session: where it was most recently active. */
export function recentPin(r: RecentProject): ProjectPin | undefined {
  return r.registry[0] ? pinOf(r.registry[0]) : undefined;
}

/**
 * The place a row's actions are for (docs/features/ui-actions.md): a project at its root on its host (the main
 * working tree's, else the first checkout's, else where it is pinned), a linked worktree at its own root.
 */
export function actionPlaceOf(row: ProjectRow): ActionPlace | null {
  const at = (hostKey: string | null | undefined, target: ActionPlace['target'], path: string | null | undefined): ActionPlace | null => {
    if (!path) return null;
    const route = actionRoute(hostKey);
    return route ? { sessionManagerId: route, target, path } : null;
  };
  if (row.kind === 'project') {
    const g = row.group;
    const main = g.checkouts.find((c) => !c.isLinkedWorktree) ?? g.checkouts[0];
    return main ? at(main.hostKey, 'project', main.root) : at(g.pin?.hostKey, 'project', g.pin?.path);
  }
  if (row.kind === 'recent') {
    const pin = recentPin(row.recent);
    return at(pin?.hostKey, 'project', pin?.path);
  }
  if (row.kind === 'checkout' && row.checkout.isLinkedWorktree) return at(row.checkout.hostKey, 'worktree', row.checkout.root);
  return null;
}

interface RowMenuOptions {
  projects: ReturnType<typeof projectsStore>;
  /** Something in the project's backlog waits. */
  hasWork(key: string): boolean;
  /** Opens a project's page, over the desktop. */
  openProject(key: string): void;
  newSessionHere(group: { key: string; pin?: ProjectPin }): Promise<void>;
}

export function createProjectRowMenu({ projects, hasWork, openProject, newSessionHere }: RowMenuOptions): (row: ProjectRow) => ContextMenuItem[] {
  async function forget(entries: readonly RegistryProject[]) {
    for (const e of entries) {
      const refused = await projectRegistry.forget(e);
      if (refused) railStore.say(`Couldn't forget ${e.name}: ${refused}.`);
    }
  }

  function pinMember(member: ProjectMember | undefined) {
    if (!member?.path) return;
    void projects.pinPath(member.hostKey, member.path).then((refused) => {
      // A host that keeps no registry yet: this window keeps the pin, as before.
      if (refused && member.repo?.state === 'repo')
        projects.pinRepo(member.repo, member.hostKey, member.hostLabel, member.hostKey ? hostUriOf(member.hostKey) : undefined);
      else if (refused) railStore.say(`Couldn't pin: ${refused}.`);
    });
  }

  /** A project's notice queue: its row's key is the window's project key, as each notice's is. */
  function noticeKeyOf(row: ProjectRow): string | null {
    return row.kind === 'project' ? row.group.key : row.kind === 'recent' ? row.recent.key : null;
  }

  function noticesItem(key: string): ContextMenuItem | null {
    const all = notices.forProject(key).length;
    if (all === 0) return null;
    const unread = notices.unreadCount(key);
    return { label: unread ? `Show notices (${unread} unread)` : 'Show notices', action: () => notices.openPanel(key) };
  }

  return function menuFor(row: ProjectRow): ContextMenuItem[] {
    const items: ContextMenuItem[] = [];
    const copy = (text: string) => void navigator.clipboard?.writeText(text);
    const nk = noticeKeyOf(row);
    const ni = nk ? noticesItem(nk) : null;
    if (ni) items.push(ni);
    if (row.kind === 'project') {
      const g = row.group;
      // Its page, under both names (its row key is the window's project key).
      if (!isEmptyPinned(g)) {
        items.push({ label: 'Open the project', action: () => openProject(g.key) });
        items.push({ label: 'Project summary', action: () => openProject(g.key) });
      }
      if (isEmptyPinned(g)) items.push({ label: 'New session here', action: () => void newSessionHere(g) });
      if (g.pinned) items.push({ label: 'Unpin', action: () => projects.unpin(g.key) });
      else {
        const first = g.checkouts[0]?.members[0];
        if (first?.path) items.push({ label: 'Pin project', action: () => pinMember(first) });
      }
      if (g.originUrl) items.push({ label: 'Copy remote URL', action: () => copy(g.originUrl!) });
      if (g.kind === 'folder' && g.checkouts[0]) {
        const root = g.checkouts[0].root;
        items.push({ label: 'Copy path', action: () => copy(root) });
      }
      if (g.registry.length > 0 && isEmptyPinned(g))
        items.push({ label: 'Forget project', action: () => void forget(g.registry) });
    } else if (row.kind === 'recent') {
      const r = row.recent;
      const pin = recentPin(r);
      if (hasWork(r.key)) items.push({ label: 'Open the project', action: () => openProject(r.key) });
      items.push({ label: 'New session here', action: () => void newSessionHere({ key: r.key, pin }) });
      if (r.registry[0]) {
        const entry = r.registry[0];
        items.push({ label: 'Pin project', action: () => void projectRegistry.setPinned(entry, true).then((refused) => { if (refused) railStore.say(`${isUnconfirmed(refused) ? 'Pin not confirmed' : "Couldn't pin"}: ${refused}.`); }) });
      }
      if (r.originUrl) items.push({ label: 'Copy remote URL', action: () => copy(r.originUrl!) });
      if (pin?.path) items.push({ label: 'Copy path', action: () => copy(pin.path) });
      items.push({ label: 'Forget project', action: () => void forget(r.registry) });
    } else if (row.kind === 'run') {
      const run = row.run;
      items.push({ label: run.openLabel, action: () => run.open() });
    } else if (row.kind === 'checkout') {
      items.push({ label: 'Copy path', action: () => copy(row.checkout.root) });
    } else if (row.kind === 'folder' && row.folder.path) {
      const path = row.folder.path;
      items.push({ label: 'Copy path', action: () => copy(path) });
    }
    return items;
  };
}
