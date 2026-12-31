<script lang="ts" module>
  import { hostLabelOf, hostTitleOf, sameComputer } from '$lib/utils/host-name';
  import type { CheckoutGroup, FolderGroup, ProjectGroup, ProjectMember, ProjectsView, RecentProject } from '$lib/utils/rail-projects';
  import type { RunLine } from '$lib/utils/project-runs';
  import type { WorkRow } from '$lib/utils/work-list';
  import { CUT_OFF_WORDS } from '$lib/utils/run-outcome';

  export type ProjectRow =
    | { kind: 'project'; key: string; level: 1; tree: 'projects'; group: ProjectGroup; open: boolean; parent: null }
    | { kind: 'checkout'; key: string; level: 2; tree: 'projects'; group: ProjectGroup; checkout: CheckoutGroup; open: boolean; parent: string }
    | { kind: 'folder'; key: string; level: 1; tree: 'unknown'; folder: FolderGroup; open: boolean; parent: null }
    | { kind: 'recent'; key: string; level: 1; tree: 'recent'; recent: RecentProject; open: false; parent: null }
    | { kind: 'run'; key: string; level: 2; tree: 'projects'; group: ProjectGroup; run: RunLine; last: boolean; parent: string }
    | { kind: 'work'; key: string; level: 2; tree: 'projects'; group: ProjectGroup; work: WorkRow | null; more: number; parent: string }
    | { kind: 'other'; key: string; level: 1; tree: 'other'; count: number; open: boolean; parent: null }
    | { kind: 'leaf'; key: string; level: 2 | 3; tree: 'projects' | 'unknown' | 'other'; member: ProjectMember; parent: string };

  export const OTHER_ROW_KEY = 'other-terminals';

  /** Recent projects listed before "Show all". */
  export const RECENT_PREVIEW = 12;
  /** Items of the backlog listed under a project; its page has the rest. */
  export const WORK_PREVIEW = 5;

  /**
   * The visible rows, in order (§5.3 roles): a project (L1) > its run info lines (§6.6) > a checkout
   * (L2, only when it has more than one) > its leaves; then Unknown repository; then Recent (§6.4),
   * the registry's projects with nothing open, most recently active first; then "Other terminals"
   * (§6.6), one row folded unless `otherOpen`, over the terminals in no project. Folded rows hide their
   * children. Pure, so ordering is tested directly.
   */
  export function projectRows(view: ProjectsView, isFolded: (key: string) => boolean, recentLimit = RECENT_PREVIEW, otherOpen = false, workOf: (key: string) => WorkRow[] = () => []): ProjectRow[] {
    const rows: ProjectRow[] = [];
    for (const group of view.projects) {
      const work = workOf(group.key);
      const open = (group.checkouts.length > 0 || group.runs.length > 0 || work.length > 0) && !isFolded(group.key);
      rows.push({ kind: 'project', key: `project:${group.key}`, level: 1, tree: 'projects', group, open, parent: null });
      if (!open) continue;
      const parentKey = `project:${group.key}`;
      group.runs.forEach((run, i) => rows.push({
        kind: 'run', key: `${parentKey}/run:${run.id}`, level: 2, tree: 'projects', group, run,
        last: i === group.runs.length - 1, parent: parentKey
      }));
      const shown = work.length > WORK_PREVIEW ? work.slice(0, WORK_PREVIEW - 1) : work;
      for (const w of shown) rows.push({ kind: 'work', key: `${parentKey}/work:${w.key}`, level: 2, tree: 'projects', group, work: w, more: 0, parent: parentKey });
      if (shown.length < work.length) rows.push({ kind: 'work', key: `${parentKey}/work-more`, level: 2, tree: 'projects', group, work: null, more: work.length - shown.length, parent: parentKey });
      if (group.checkouts.length === 0) continue;
      if (group.checkouts.length === 1) {
        for (const member of group.checkouts[0].members)
          rows.push({ kind: 'leaf', key: `${parentKey}/${member.node.key}`, level: 2, tree: 'projects', member, parent: parentKey });
        continue;
      }
      for (const checkout of group.checkouts) {
        const cKey = `checkout:${checkout.key}`;
        const cOpen = !isFolded(cKey);
        rows.push({ kind: 'checkout', key: cKey, level: 2, tree: 'projects', group, checkout, open: cOpen, parent: parentKey });
        if (!cOpen) continue;
        for (const member of checkout.members)
          rows.push({ kind: 'leaf', key: `${cKey}/${member.node.key}`, level: 3, tree: 'projects', member, parent: cKey });
      }
    }
    for (const folder of view.unknown) {
      const fKey = `folder:unknown:${folder.key}`;
      const open = !isFolded(fKey);
      rows.push({ kind: 'folder', key: fKey, level: 1, tree: 'unknown', folder, open, parent: null });
      if (!open) continue;
      for (const member of folder.members)
        rows.push({ kind: 'leaf', key: `${fKey}/${member.node.key}`, level: 2, tree: 'unknown', member, parent: fKey });
    }
    // One with work that waits is listed however long ago it was used.
    for (const recent of view.recent.filter((r, i) => i < recentLimit || workOf(r.key).length > 0))
      rows.push({ kind: 'recent', key: `recent:${recent.key}`, level: 1, tree: 'recent', recent, open: false, parent: null });
    if (view.other.length > 0) {
      rows.push({ kind: 'other', key: OTHER_ROW_KEY, level: 1, tree: 'other', count: view.other.length, open: otherOpen, parent: null });
      if (otherOpen)
        for (const member of view.other)
          rows.push({ kind: 'leaf', key: `${OTHER_ROW_KEY}/${member.node.key}`, level: 2, tree: 'other', member, parent: OTHER_ROW_KEY });
    }
    return rows;
  }
</script>

<script lang="ts">
  /**
   * The Projects lens (spec v11 §6, phase 3): the same work as Desktops, by repository. Four trees
   * — Projects, Unknown repository, Recent, Other terminals — under one roving tab stop. A project's
   * builds, tests and CI runs are info lines under it (§6.6): one line each; Enter opens the run's
   * own view (each line says what that is; the lens never knows which source made it).
   *
   * Row contract (§6): a project, checkout or folder row EXPANDS on click/Enter (a repository is not
   * a place); its chevron leads the row, and it has no "open" affordance. A leaf goes to its work
   * exactly as in Desktops. An empty pinned project's Enter starts "New session here".
   */
  import { onMount, tick, untrack } from 'svelte';
  import '$lib/stores/plan-shell-window';
  import { projectsStore } from '$lib/stores/projects.svelte';
  import { railClock, railStore } from '$lib/stores/rail.svelte';
  import { registerNavView } from '$lib/stores/view-nav';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { openNode } from '$lib/utils/rail-open';
  import { workFocusOf } from '$lib/utils/rail-nodes';
  import { hostUriOf } from '$lib/utils/connection-summary';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { countWords, partOf, workParts, type WorkPart } from '$lib/utils/work-list';
  import WorkMark from '../plan/WorkMark.svelte';
  import { isEmptyPinned, pinOf, windowKeyOf, type ProjectPin } from '$lib/utils/rail-projects';
  import { projectRegistry, type RegistryProject } from '$lib/stores/project-registry.svelte';
  import { cdCommand, startSessionRunning } from '$lib/utils/start-session';
  import type { ContextMenuItem } from '../ContextMenu.svelte';
  import When from '../When.svelte';
  import NodeRow from './NodeRow.svelte';
  import HostTag from './HostTag.svelte';
  import RailIcon from './rail-icons.svelte';
  import ReviewsSection from './ReviewsSection.svelte';
  import ProjectNotices from './ProjectNotices.svelte';
  import { notices } from '$lib/stores/posts.svelte';
  import { isUnconfirmed } from '$lib/stores/given-list.svelte';
  import { runLineSources } from '$lib/stores/run-line-sources.svelte';
  import { projectSummaryStore } from '$lib/stores/project-summary.svelte';
  import { planView } from '$lib/stores/plan-view.svelte';
  import ProjectDockLines from '../project/ProjectDockLines.svelte';
  import { minuteClock } from '$lib/stores/activity-clock.svelte';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import { railStatus } from '$lib/utils/plan-overview';
  import PlanNav from './PlanNav.svelte';
  import type { ActionPlace } from '$lib/stores/ui-actions.svelte';
  import { actionRoute, actionsWhenAsked } from '$lib/stores/ui-actions-wiring';

  interface Props {
    onFocusWork?: (opts?: { executionId?: string }) => void;
    onLeave?: () => void;
    onMenu?: (x: number, y: number, items: ContextMenuItem[]) => void;
    /** A planning page was opened from here: a sidebar that lies over the work goes. */
    onPlanOpen?: () => void;
  }

  let { onFocusWork, onLeave, onMenu, onPlanOpen }: Props = $props();

  const projects = projectsStore();
  const view = $derived(projects.view);
  let showAllRecent = $state(false);
  /** Per project, what waits in the backlog. What runs is its terminal, listed below it. */
  const work = $derived.by(() => {
    const p = workParts(backlogStore.hosts, [], (h) => hostLabelOf(h));
    const by = new Map<string, WorkRow[]>();
    for (const r of [...p.ready, ...p.queued, ...p.entered]) {
      const key = windowKeyOf(r.item.project, r.hostKey);
      by.set(key, [...(by.get(key) ?? []), r]);
    }
    return by;
  });
  const rows = $derived(projectRows(view, (k) => projects.isFolded(k), showAllRecent ? Infinity : RECENT_PREVIEW, projects.otherOpen, (k) => work.get(k) ?? []));
  const empty = $derived(!rows.some((r) => r.tree !== 'other'));

  $effect(() => {
    const lifetime = new AbortController();
    void projects.load(lifetime.signal);
    void projects.loadOtherOpen(lifetime.signal);
    return () => lifetime.abort();
  });
  // A source that must be fed while its lines are shown is started here, and released with the lens.
  $effect(() => {
    const all = runLineSources.all;
    // Only the set of sources is a dependency: what a source reads while starting is its own business.
    const releases = untrack(() => all.map((s) => s.start?.()).filter((r): r is () => void => !!r));
    return () => { for (const release of releases) release(); };
  });
  // A boolean, so a rows rebuild that leaves it true does not release and re-acquire the clock.
  const hasLeaf = $derived(rows.some((r) => r.kind === 'leaf' || r.kind === 'run'));
  $effect(() => {
    if (!hasLeaf) return;
    return railClock.acquire();
  });

  let overlayManager: ReturnType<typeof getOverlayManager> | undefined;
  try {
    overlayManager = getOverlayManager();
  } catch {
    overlayManager = undefined;
  }

  let stopKey = $state<string | null>(null);
  const stop = $derived(rows.some((r) => r.key === stopKey) ? stopKey : (rows[0]?.key ?? null));
  let rootEl: HTMLDivElement | undefined = $state();
  /** Per empty pinned project: what its New session is doing. */
  let starting = $state<Record<string, 'connecting' | { failed: string }>>({});

  const activeShell = $derived.by(() => {
    const d = desktopStore.activeDesktop;
    const proc = d?.processes.find((p) => p.id === d.foregroundProcessId);
    return proc?.sessionManagerId ? sessionManagerStore.getSessionManager(proc.sessionManagerId) : undefined;
  });

  /** The focusable row: a parent row itself, or the treeitem inside a leaf's wrapper. */
  function rowEl(key: string): HTMLElement | null {
    const el = rootEl?.querySelector<HTMLElement>(`[data-prow="${CSS.escape(key)}"]`) ?? null;
    return el?.getAttribute('role') === 'treeitem' ? el : (el?.querySelector<HTMLElement>('[role="treeitem"]') ?? null);
  }

  async function focusKey(key: string) {
    stopKey = key;
    await tick();
    rowEl(key)?.focus();
  }

  export function focusFirst(): boolean {
    if (!stop) return false;
    void focusKey(stop);
    return true;
  }

  onMount(() => registerNavView('projects', {
    open: () => {
      if (focusFirst()) return;
      // The empty list takes the keyboard itself, so Esc leaves it.
      rootEl?.focus();
      return 'No projects yet';
    }
  }));

  function handleEmptyKeydown(e: KeyboardEvent) {
    if (e.key !== 'Escape' || e.target !== e.currentTarget) return;
    e.preventDefault();
    onLeave?.();
  }

  export function hasFocus(): boolean {
    return !!rootEl?.contains(document.activeElement);
  }

  async function newSessionHere(group: { key: string; pin?: ProjectPin }) {
    const pin = group.pin;
    if (!pin) return;
    const uri = pin.hostKey ? (pin.uri ?? hostUriOf(pin.hostKey) ?? null) : null;
    if (pin.hostKey && !uri) {
      starting = { ...starting, [group.key]: { failed: `no way to reach ${hostLabelOf(pin.hostKey, pin.hostLabel)}` } };
      return;
    }
    starting = { ...starting, [group.key]: 'connecting' };
    const outcome = await startSessionRunning(uri, cdCommand(pin.path), { bashMode: false });
    if (outcome.ok) {
      const { [group.key]: _done, ...rest } = starting;
      starting = rest;
      onFocusWork?.();
    } else {
      const host = hostLabelOf(pin.hostKey, pin.hostLabel);
      starting = { ...starting, [group.key]: { failed: `couldn't reach ${host}` } };
      railStore.say(`Couldn't reach ${host}: ${outcome.reason}.`);
    }
  }

  /** A Recent project's New session: where it was most recently active. */
  function recentPin(r: RecentProject): ProjectPin | undefined {
    return r.registry[0] ? pinOf(r.registry[0]) : undefined;
  }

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

  function activate(row: ProjectRow, stay = false) {
    stopKey = row.key;
    if (row.kind === 'run') {
      row.run.open();
      if (!stay && row.run.opensWork) onFocusWork?.();
      return;
    }
    if (row.kind === 'work') {
      openProject(row.group.key, row.work?.item.id ?? null);
      return;
    }
    if (row.kind === 'other') {
      projects.setOtherOpen(!row.open);
      return;
    }
    if (row.kind === 'leaf') {
      openNode(row.member.node.activate, overlayManager);
      if (!stay) onFocusWork?.(workFocusOf(row.member.node.activate));
      return;
    }
    if (row.kind === 'project' && isEmptyPinned(row.group)) {
      if (starting[row.group.key] !== 'connecting') void newSessionHere(row.group);
      return;
    }
    if (row.kind === 'recent') {
      if (starting[row.recent.key] !== 'connecting') void newSessionHere({ key: row.recent.key, pin: recentPin(row.recent) });
      return;
    }
    toggle(row);
  }

  function toggle(row: ProjectRow, value?: boolean) {
    if (row.kind === 'leaf' || row.kind === 'recent' || row.kind === 'run' || row.kind === 'work') return;
    if (row.kind === 'other') {
      projects.setOtherOpen(value ?? !row.open);
      return;
    }
    const key = row.kind === 'project' ? row.group.key : row.key;
    const fold = value === undefined ? row.open : !value;
    projects.setFolded(key, fold);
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

  /** The notice queue shown at the top of the lens, and the name to head it with. */
  const panel = $derived(notices.panel);
  const panelName = $derived.by(() => {
    if (!panel) return '';
    const g = view.projects.find((p) => p.key === panel.windowKey);
    if (g) return g.name;
    const r = view.recent.find((p) => p.key === panel.windowKey);
    return r?.name ?? notices.forProject(panel.windowKey)[0]?.projectName ?? 'Project';
  });

  function unreadPhrase(key: string): string | null {
    const n = notices.unreadCount(key);
    return n ? `${n} unread ${n === 1 ? 'notice' : 'notices'}` : null;
  }

  function menuFor(row: ProjectRow): ContextMenuItem[] {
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
      if (work.has(r.key)) items.push({ label: 'Open the project', action: () => openProject(r.key) });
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
  }

  /**
   * The place a row's actions are for (docs/features/ui-actions.md): a project at its root on its host (the main
   * working tree's, else the first checkout's, else where it is pinned), a linked worktree at its own root.
   */
  function actionPlaceOf(row: ProjectRow): ActionPlace | null {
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

  async function openMenu(row: ProjectRow, x: number, y: number) {
    const place = actionPlaceOf(row);
    const actions = place ? await actionsWhenAsked(place) : [];
    const items = [...menuFor(row), ...actions];
    if (items.length === 0) return;
    if (items[0].separatorBefore) items[0] = { ...items[0], separatorBefore: false };
    onMenu?.(x, y, items);
  }

  function handleKeydown(e: KeyboardEvent, row: ProjectRow) {
    const at = rows.findIndex((r) => r.key === row.key);
    let next: ProjectRow | undefined;
    switch (e.key) {
      case 'ArrowDown': next = rows[Math.min(at + 1, rows.length - 1)]; break;
      case 'ArrowUp': next = rows[Math.max(at - 1, 0)]; break;
      case 'Home': next = rows[0]; break;
      case 'End': next = rows[rows.length - 1]; break;
      case 'ArrowRight':
        if (row.kind !== 'leaf' && row.kind !== 'recent' && row.kind !== 'run' && row.kind !== 'work') {
          if (!row.open && !(row.kind === 'project' && isEmptyPinned(row.group))) toggle(row, true);
          else next = rows[at + 1]?.parent === row.key ? rows[at + 1] : undefined;
        }
        break;
      case 'ArrowLeft':
        if (row.kind !== 'leaf' && row.kind !== 'recent' && row.kind !== 'run' && row.kind !== 'work' && row.open) toggle(row, false);
        else if (row.parent) next = rows.find((r) => r.key === row.parent);
        break;
      case 'Enter':
        e.preventDefault();
        activate(row, e.ctrlKey || e.metaKey);
        return;
      case 'ContextMenu':
      case 'F10':
        if (e.key === 'F10' && !e.shiftKey) return;
        e.preventDefault();
        {
          const r = (e.currentTarget as HTMLElement).getBoundingClientRect();
          void openMenu(row, r.left + 24, r.bottom);
        }
        return;
      case 'Escape':
        e.preventDefault();
        onLeave?.();
        return;
      case 'w':
      case 'W':
        if (e.ctrlKey && !e.shiftKey && !e.altKey) {
          e.preventDefault();
          e.stopPropagation();
          railStore.noteConsumedKey('Ctrl+W', 'Ctrl+W closes a desktop. Focus a row in Desktops to do that.');
        }
        return;
      default:
        return;
    }
    e.preventDefault();
    if (next) void focusKey(next.key);
  }

  function siblings(row: ProjectRow): { pos: number; size: number } {
    const peers = rows.filter((r) => r.parent === row.parent && r.tree === row.tree);
    return { pos: peers.findIndex((r) => r.key === row.key) + 1, size: peers.length };
  }

  function projectName(g: ProjectGroup): string {
    const state = starting[g.key];
    if (isEmptyPinned(g)) {
      const pinnedAt = g.pin ? [`on ${hostLabelOf(g.pin.hostKey, g.pin.hostLabel)}`, g.pin.path] : [];
      const tail = state === 'connecting' ? 'connecting.' : state ? `${state.failed}. Enter retries.` : 'no sessions. Enter starts a session here.';
      return [g.name, 'pinned project', ...pinnedAt, unreadPhrase(g.key), runsPhrase(g), tail].filter(Boolean).join(', ');
    }
    const count = g.checkouts.reduce((n, c) => n + c.members.length, 0);
    const what = g.kind === 'folder' ? 'folder' : 'project';
    const where = g.kind === 'folder' && g.checkouts[0]
      ? `on ${hostLabelOf(g.checkouts[0].hostKey, g.checkouts[0].hostLabel)}, ${g.checkouts[0].root}`
      : g.checkouts.map((c) => c.branch).filter(Boolean)[0];
    const plan = planOf(g.key);
    return [g.name, g.owner, g.pinned ? `pinned ${what}` : what, where, plan?.text.toLowerCase(), plan?.next ? `next done ${plan.next}` : null,
      `${count} ${count === 1 ? 'item' : 'items'}`, unreadPhrase(g.key), runsPhrase(g)]
      .filter(Boolean).join(', ');
  }

  /** "1 run failing, 2 running" for the project's name: what its info lines say, in a phrase. */
  function runsPhrase(g: ProjectGroup): string | null {
    // Failing tests are findings; "failing" is said only of runs the machinery failed.
    const failed = g.runs.filter((r) => r.state === 'failed' && r.alerts).length;
    const findings = g.runs.filter((r) => r.state === 'failed' && !r.alerts).length;
    const live = g.runs.filter((r) => r.state === 'running' || r.state === 'waiting').length;
    const parts = [failed ? `${failed} ${failed === 1 ? 'run' : 'runs'} failing` : '',
      findings ? `${findings} with findings` : '', live ? `${live} running` : ''].filter(Boolean);
    return parts.length ? parts.join(', ') : null;
  }

  const RUN_STATE_WORD: Record<RunLine['state'], string> = {
    running: 'running', waiting: 'waiting', passed: 'passed', failed: 'failed', cancelled: 'cancelled', 'cut-off': CUT_OFF_WORDS
  };

  /** A run line's text after its name: the counts when they say more than the state word. */
  function runText(run: RunLine): string {
    if (run.state === 'running' || run.state === 'waiting') return run.detail === 'running' ? RUN_STATE_WORD[run.state] : run.detail;
    if (run.detail === run.state) return RUN_STATE_WORD[run.state];
    return run.state === 'failed' || run.state === 'passed' ? run.detail : RUN_STATE_WORD[run.state];
  }

  function runName(row: Extract<ProjectRow, { kind: 'run' }>): string {
    const r = row.run;
    const target = `Enter ${r.openHint}.`;
    const more = row.last && row.group.moreRuns ? `${row.group.moreRuns} more not shown` : null;
    return [`${r.kind} ${r.name}`, RUN_STATE_WORD[r.state], r.detail !== r.state && r.detail !== RUN_STATE_WORD[r.state] ? r.detail : null,
      agoText(new Date(r.endedAt ?? r.startedAt).toISOString()), more, target].filter(Boolean).join(', ');
  }

  /** "3m", "2h", "4d": the age at the end of a run line, as short as the rail needs. */
  function shortAgo(ms: number): string {
    const s = Math.max(0, (railClock.now - ms) / 1000);
    if (s < 60) return 'now';
    if (s < 3600) return `${Math.round(s / 60)}m`;
    if (s < 86400) return `${Math.round(s / 3600)}h`;
    return `${Math.round(s / 86400)}d`;
  }

  /**
   * Where a Recent project was active, each computer once, by THE host-name rule (Decision 3: `buildhost2`, never the
   * computer's own `uname -n`): two addresses of one machine are one host here. The computer's name and address are in
   * the row's tooltip (`recentHostsTitle`).
   */
  function recentHostKeys(r: RecentProject): string[] {
    const keys: string[] = [];
    for (const e of r.registry) if (!keys.some((k) => sameComputer(k, e.hostKey))) keys.push(e.hostKey);
    return keys;
  }

  function recentHosts(r: RecentProject): string {
    return recentHostKeys(r).map((k) => hostLabelOf(k)).join(', ');
  }

  function recentHostsTitle(r: RecentProject): string {
    return recentHostKeys(r).map((k) => hostTitleOf(k)).join('\n');
  }

  /** What of its backlog waits: "1 ready to run, 2 entered". */
  function waitingIn(key: string): string {
    const of = (part: WorkPart) => (work.get(key) ?? []).filter((r) => partOf(r.item) === part);
    return countWords({ running: [], ready: of('ready'), queued: of('queued'), entered: of('entered'), finished: [], failed: [] });
  }

  function recentName(r: RecentProject): string {
    const state = starting[r.key];
    const tail = state === 'connecting' ? 'connecting.' : state ? `${state.failed}. Enter retries.` : 'Enter starts a session here.';
    return [r.name, r.kind === 'folder' ? 'recent folder' : 'recent project', `on ${recentHosts(r)}`,
      `last active ${agoText(r.lastActive)}`, waitingIn(r.key), unreadPhrase(r.key), tail].filter(Boolean).join(', ');
  }

  function agoText(iso: string): string {
    const t = Date.parse(iso);
    if (Number.isNaN(t)) return 'some time ago';
    const s = Math.max(0, (railClock.now - t) / 1000);
    if (s < 90) return 'just now';
    if (s < 3600) return `${Math.round(s / 60)} min ago`;
    if (s < 86400 * 1.5) return `${Math.round(s / 3600)} h ago`;
    return `${Math.round(s / 86400)} days ago`;
  }

  // What each project comes to, as the planning pages have it: the same store, so the two never differ.
  $effect(() => projectPlanStore.start('overview'));
  $effect(() => minuteClock.acquire());
  const silentHostKeys = $derived(new Set(projectPlanStore.silent('overview').map((h) => h.hostKey)));
  /** A project's page, over the desktop. */
  function openProject(key: string, itemId: string | null = null) {
    planView.open('project', { projectKey: key, pieceId: itemId });
    onPlanOpen?.();
  }

  /** A project's status line; null while no host has told of it. */
  function planOf(key: string) {
    const o = projectPlanStore.overview;
    const p = o && projectPlanStore.project(key);
    return p ? railStatus(p, o, silentHostKeys, minuteClock.now) : null;
  }

  // The live gauges' source: each viewer counts (projectSummaryStore.start), the dock's icons included.
  $effect(() => projectSummaryStore.start());
  const summaryProjects = $derived(projectSummaryStore.projects);
</script>

<!-- svelte-ignore a11y_no_static_element_interactions (focusable only while empty, by a command, so Esc can leave it) -->
<div class="projects" bind:this={rootEl} data-testid="projects-lens" tabindex="-1" onkeydown={handleEmptyKeydown}>
  <PlanNav onOpen={onPlanOpen} {onLeave} />
  <!-- The live per-project gauges (what used to sit at the foot of the dock): each host's
       project.summary, merged; a line opens the project's page. -->
  {#if summaryProjects.length > 0}
    <section class="live" aria-label="Projects at a glance" data-testid="dock-projects-summary">
      <ProjectDockLines projects={summaryProjects} onOpen={openProject} limit={6} />
    </section>
  {/if}
  {#if empty}
    <div class="empty" data-testid="projects-empty">
      <span>Projects appear when a session is open in a repository, or in a folder you pin.</span>
      {#if activeShell?.cwd}
        {@const shell = activeShell}
        <button
          type="button"
          class="pin-btn"
          onclick={() => {
            void projects.pinPath(shell.connectionKey ?? null, shell.cwd!).then((refused) => {
              if (refused && shell.repo?.state === 'repo')
                projects.pinRepo(shell.repo, shell.connectionKey ?? null, shell.hostLabel ?? null, shell.connectionUri ?? undefined);
            });
          }}
        ><RailIcon name="pin" /> Pin the current folder</button>
      {/if}
    </div>
  {/if}

  {#if panel}
    {#key panel.seq}
      <ProjectNotices windowKey={panel.windowKey} name={panelName} focusId={panel.noticeId} />
    {/key}
  {/if}

  {#each [['projects', 'Projects', null], ['unknown', 'Unknown repository', 'Unknown repository'], ['recent', 'Recent projects', 'Recent'], ['other', 'Other terminals', null]] as const as [tree, label, heading] (tree)}
    {@const treeRows = rows.filter((r) => r.tree === tree)}
    {#if treeRows.length > 0}
      {#if heading}
        <div class="sec" aria-hidden="true"><span>{heading}</span><span class="line"></span></div>
      {/if}
      <div role="tree" aria-label={label} data-testid="projects-tree-{tree}">
        {#each treeRows as row (row.key)}
          {@const sib = siblings(row)}
          {#if row.kind === 'run'}
            {@const r = row.run}
            <!-- svelte-ignore a11y_click_events_have_key_events (keys on keydown) -->
            <div
              class="run"
              class:failed={r.state === 'failed' && r.alerts}
              class:finding={r.state === 'failed' && !r.alerts}
              class:live={r.state === 'running' || r.state === 'waiting'}
              role="treeitem"
              aria-level={2}
              aria-posinset={sib.pos}
              aria-setsize={sib.size}
              aria-selected={false}
              aria-label={runName(row)}
              tabindex={row.key === stop ? 0 : -1}
              data-prow={row.key}
              data-kind="run"
              data-state={r.state}
              data-testid="project-run"
              title={`${r.kind} ${r.name}: ${r.detail}`}
              onkeydown={(e) => handleKeydown(e, row)}
              onfocus={() => { stopKey = row.key; }}
              onclick={() => activate(row)}
              oncontextmenu={(e) => { e.preventDefault(); void openMenu(row, e.clientX, e.clientY); }}
            >
              <span class="rk" aria-hidden="true"><RailIcon name={r.kind} size={11} /></span>
              <span class="rn">{r.name}</span>
              <span class="rs">{runText(r)}</span>
              <span class="ra" aria-hidden="true"><When at={r.endedAt ?? r.startedAt}>{shortAgo(r.endedAt ?? r.startedAt)}</When></span>
            </div>
            {#if row.last && row.group.moreRuns > 0}
              <div class="run-more" aria-hidden="true">+{row.group.moreRuns} more</div>
            {/if}
          {:else if row.kind === 'work'}
            {@const w = row.work}
            <!-- svelte-ignore a11y_click_events_have_key_events (keys on keydown) -->
            <div
              class="run"
              role="treeitem"
              aria-level={2}
              aria-posinset={sib.pos}
              aria-setsize={sib.size}
              aria-selected={false}
              aria-label={w ? `${w.item.title}, ${w.item.state === 'ready' ? 'ready to run' : w.item.state === 'queued' ? 'in line' : 'entered'}. Enter opens it.` : `${row.more} more in the backlog. Enter opens the project.`}
              tabindex={row.key === stop ? 0 : -1}
              data-prow={row.key}
              data-kind="work"
              data-state={w?.item.state}
              data-testid="project-work"
              title={w?.item.title}
              onkeydown={(e) => handleKeydown(e, row)}
              onfocus={() => { stopKey = row.key; }}
              onclick={() => activate(row)}
            >
              <span class="rk" aria-hidden="true">{#if w}<WorkMark part={partOf(w.item)} />{/if}</span>
              <span class="rn">{w ? w.item.title : `${row.more} more in the backlog`}</span>
            </div>
          {:else if row.kind === 'other'}
            <!-- svelte-ignore a11y_click_events_have_key_events (keys on keydown) -->
            <div
              class="parent other"
              role="treeitem"
              aria-level={1}
              aria-posinset={sib.pos}
              aria-setsize={sib.size}
              aria-selected={false}
              aria-expanded={row.open}
              aria-label={`Other terminals, not in a project, ${row.count} ${row.count === 1 ? 'terminal' : 'terminals'}`}
              tabindex={row.key === stop ? 0 : -1}
              data-prow={row.key}
              data-kind="other"
              data-testid="projects-other"
              onkeydown={(e) => handleKeydown(e, row)}
              onfocus={() => { stopKey = row.key; }}
              onclick={() => activate(row)}
            >
              <span class="chev" class:open={row.open} aria-hidden="true"><RailIcon name="chev" /></span>
              <span class="tile" aria-hidden="true"><RailIcon name="shell" /></span>
              <span class="tx"><span class="l1"><span class="t">Other terminals</span>{#if !row.open}<span class="count" data-testid="projects-other-count">{row.count}</span>{/if}</span></span>
            </div>
          {:else if row.kind === 'leaf'}
            <!-- The process it shows, so an agent's row is named as in Desktops (who runs, which project), not by
                 its command line. -->
            {@const memberNode = row.member.node}
            {@const proc = memberNode.kind === 'process'
              ? desktopStore.desktops.find((d) => d.id === memberNode.desktopId)?.processes.find((p) => p.id === memberNode.processId)
              : undefined}
            <!-- svelte-ignore a11y_no_static_element_interactions (the treeitem inside owns the role) -->
            <div
              class="leaf-wrap"
              style:--indent="{row.level === 3 ? 30 : 16}px"
              data-prow={row.key}
              onkeydown={(e) => handleKeydown(e, row)}
              onfocusin={() => { stopKey = row.key; }}
              oncontextmenu={(e) => { e.preventDefault(); void openMenu(row, e.clientX, e.clientY); }}
            >
              <NodeRow
                node={memberNode}
                process={proc}
                now={railClock.now}
                tabStop={row.key === stop}
                level={row.level}
                posinset={sib.pos}
                setsize={sib.size}
                crumb={row.member.desktopName}
                onActivate={() => activate(row)}
              />
            </div>
          {:else if row.kind === 'recent'}
            {@const st = starting[row.recent.key]}
            <!-- svelte-ignore a11y_click_events_have_key_events (keys on keydown) -->
            <div
              class="parent recent"
              role="treeitem"
              aria-level={1}
              aria-posinset={sib.pos}
              aria-setsize={sib.size}
              aria-selected={false}
              aria-label={recentName(row.recent)}
              tabindex={row.key === stop ? 0 : -1}
              data-prow={row.key}
              data-kind="recent"
              data-testid="project-recent"
              onkeydown={(e) => handleKeydown(e, row)}
              onfocus={() => { stopKey = row.key; }}
              onclick={() => activate(row)}
              oncontextmenu={(e) => { e.preventDefault(); void openMenu(row, e.clientX, e.clientY); }}
            >
              <span class="chev none" aria-hidden="true"><RailIcon name="chev" /></span>
              <span class="tile" aria-hidden="true"><RailIcon name="folder" /></span>
              <span class="tx">
                <span class="l1"><span class="t">{row.recent.name}</span>{@render unreadBadge(row.recent.key)}</span>
                <span class="m" title={st ? undefined : `${recentHosts(row.recent)} · ${agoText(row.recent.lastActive)}\n${recentHostsTitle(row.recent)}`}>
                  {#if st === 'connecting'}connecting…{:else if st}<span class="err">{st.failed}</span>{:else}<span>{recentHosts(row.recent)}</span> · <When at={row.recent.lastActive}>{agoText(row.recent.lastActive)}</When>{/if}
                </span>
                {#if work.has(row.recent.key)}<span class="m" data-testid="recent-work">{waitingIn(row.recent.key)}</span>{/if}
              </span>
              {#if st !== 'connecting'}
                <span class="new" aria-hidden="true">{st ? 'Retry' : 'New session'}{#if row.key === stop}<kbd title="Enter">↵</kbd>{/if}</span>
              {/if}
            </div>
          {:else}
            {@const emptyPin = row.kind === 'project' && isEmptyPinned(row.group)}
            {@const st = row.kind === 'project' ? starting[row.group.key] : undefined}
            <!-- svelte-ignore a11y_click_events_have_key_events (keys on keydown) -->
            <div
              class="parent"
              class:l2={row.level === 2}
              role="treeitem"
              aria-level={row.level}
              aria-posinset={sib.pos}
              aria-setsize={sib.size}
              aria-selected={false}
              aria-expanded={emptyPin ? undefined : row.open}
              aria-label={row.kind === 'project' ? projectName(row.group) : undefined}
              tabindex={row.key === stop ? 0 : -1}
              data-prow={row.key}
              data-kind={row.kind}
              onkeydown={(e) => handleKeydown(e, row)}
              onfocus={() => { stopKey = row.key; }}
              onclick={() => activate(row)}
              oncontextmenu={(e) => { e.preventDefault(); void openMenu(row, e.clientX, e.clientY); }}
            >
              <span class="chev" class:open={row.open} class:none={emptyPin} aria-hidden="true"><RailIcon name="chev" /></span>
              <span class="tile" aria-hidden="true">
                <RailIcon name={row.kind === 'checkout' ? 'branch' : 'folder'} />
              </span>
              <span class="tx">
                {#if row.kind === 'project'}
                  <span class="l1">
                    {#if emptyPin}
                      <span class="t">{row.group.name}</span>
                    {:else}
                      {@const key = row.group.key}
                      <!-- The project's name opens its page; the rest of the row folds it.
                           The keyboard's way is the row's menu ("Open the project"). -->
                      <button
                        type="button"
                        class="t open-summary"
                        tabindex={-1}
                        aria-hidden="true"
                        title="Open the project"
                        data-testid="project-open-summary"
                        onclick={(e) => { e.stopPropagation(); openProject(key); }}
                      >{row.group.name}</button>
                    {/if}
                    {#if row.group.pinned}<span class="pinned" title="Pinned"><RailIcon name="pin" size={10} /></span>{/if}
                    {@render unreadBadge(row.group.key)}
                  </span>
                  <span class="m">
                    {#if emptyPin}
                      {#if st === 'connecting'}
                        connecting {hostLabelOf(row.group.pin?.hostKey, row.group.pin?.hostLabel)}…
                      {:else if st}
                        <span class="err">{st.failed}</span>
                      {:else}
                        pinned · no sessions
                      {/if}
                    {:else if row.group.kind === 'folder'}
                      {[hostLabelOf(row.group.checkouts[0]?.hostKey, row.group.checkouts[0]?.hostLabel), row.group.checkouts[0]?.root].filter(Boolean).join(' · ')}
                    {:else}
                      {[row.group.owner, row.group.checkouts.length === 1 ? row.group.checkouts[0].branch : `${row.group.checkouts.length} checkouts`].filter(Boolean).join(' · ')}
                    {/if}
                  </span>
                  {@const plan = planOf(row.group.key)}
                  {#if plan}
                    <span class="plan-line" data-tone={plan.tone} data-testid="project-plan-line">
                      <span class="ps" title={plan.text}>{plan.text}</span>
                      {#if plan.next}<span class="pn" title="When the next piece of work here is likely done">next {plan.next}</span>{/if}
                    </span>
                  {/if}
                {:else if row.kind === 'checkout'}
                  <span class="l1">
                    {#if row.checkout.hostLabel}<HostTag label={hostLabelOf(row.checkout.hostKey, row.checkout.hostLabel)} title={`on ${hostTitleOf(row.checkout.hostKey, row.checkout.hostLabel)}`} />{/if}
                    <span class="t">{row.checkout.branch ?? (row.checkout.detached ? 'detached' : 'checkout')}</span>
                  </span>
                  {#if row.checkout.showPath || row.checkout.isLinkedWorktree}
                    <span class="m" title={row.checkout.root}>{row.checkout.isLinkedWorktree ? 'worktree · ' : ''}{row.checkout.root}</span>
                  {/if}
                {:else}
                  <span class="l1">
                    {#if row.folder.hostKey}<HostTag label={hostLabelOf(row.folder.hostKey, row.folder.hostLabel)} title={`on ${hostTitleOf(row.folder.hostKey, row.folder.hostLabel)}`} />{/if}
                    <span class="t" title={row.folder.path ?? ''}>{row.folder.path ?? 'unknown folder'}</span>
                  </span>
                {/if}
              </span>
              {#if emptyPin && st !== 'connecting'}
                <span class="new" aria-hidden="true">{st ? 'Retry' : 'New session'}{#if row.key === stop}<kbd title="Enter">↵</kbd>{/if}</span>
              {/if}
            </div>
          {/if}
        {/each}
      </div>
      {#if tree === 'recent' && view.recent.length > RECENT_PREVIEW}
        <button type="button" class="more" data-testid="projects-recent-more" onclick={() => (showAllRecent = !showAllRecent)}>
          {showAllRecent ? 'Show fewer' : `Show all ${view.recent.length}`}
        </button>
      {/if}
    {/if}
  {/each}

  {#snippet unreadBadge(key: string)}
    {@const n = notices.unreadCount(key)}
    {#if n > 0}
      <!-- Mouse access to the queue; the row's menu and the Inbox are the keyboard's (the count is in its label). -->
      <button
        type="button"
        class="notice-badge"
        tabindex={-1}
        aria-hidden="true"
        title={`${n} unread ${n === 1 ? 'notice' : 'notices'}`}
        data-testid="project-notice-count"
        onclick={(e) => { e.stopPropagation(); notices.openPanel(key); }}
      >{n}</button>
    {/if}
  {/snippet}

  <!-- Review panels waiting on the user, and each project's archive of the ones closed. -->
  <ReviewsSection />
</div>

<style>
  .open-summary {
    all: unset;
    cursor: pointer;
  }

  .open-summary:hover {
    text-decoration: underline;
  }

  .projects {
    outline: none;
    display: flex;
    flex-direction: column;
    padding-bottom: 8px;
  }

  .live {
    padding: 4px 8px 6px;
    border-bottom: 1px solid var(--border-color);
    margin-bottom: 4px;
  }

  .sec {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 10px 10px 4px;
    font-size: var(--fs-meta);
    font-weight: 600;
    color: var(--text-muted);
  }

  .sec .line {
    flex: 1;
    height: 1px;
    background: var(--border);
  }

  .parent {
    display: flex;
    align-items: flex-start;
    gap: 8px;
    min-height: 26px;
    margin: 0 6px 0 0;
    padding: 4px 6px 4px 0;
    border-radius: 4px;
    font-size: var(--fs-meta);
    line-height: 1.35;
    color: var(--text-primary);
    cursor: default;
    outline: none;
  }

  .parent.l2 {
    padding-left: 14px;
  }

  .parent:hover {
    background: var(--rail-hover);
  }

  .parent:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  .chev {
    flex: none;
    width: 12px;
    height: 18px;
    display: grid;
    place-items: center;
    color: var(--text-muted);
    transition: transform 0.1s;
  }

  .chev.open {
    transform: rotate(90deg);
  }

  .chev.none {
    visibility: hidden;
  }

  .tile {
    flex: none;
    width: 14px;
    height: 18px;
    display: grid;
    place-items: center;
    color: var(--text-muted);
  }

  .tx {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
    gap: 1px;
  }

  .l1 {
    display: flex;
    align-items: baseline;
    gap: 6px;
    min-width: 0;
  }

  .t {
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
    font-weight: 600;
  }

  .parent.l2 .t {
    font-weight: 400;
  }

  .pinned {
    display: grid;
    color: var(--text-muted);
  }

  .notice-badge {
    flex: none;
    min-width: 16px;
    padding: 0 4px;
    border: none;
    border-radius: 8px;
    background: var(--accent-blue);
    color: var(--bg-primary);
    font: inherit;
    font-size: 10px;
    font-weight: 600;
    line-height: 14px;
    cursor: pointer;
  }

  .m {
    color: var(--text-muted);
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  /* What the project comes to. The time gives way first: it is on the page too. */
  .plan-line {
    display: flex;
    flex-wrap: wrap;
    gap: 0 8px;
    height: 1.35em;
    overflow: hidden;
    color: var(--text-muted);
  }

  .ps {
    flex: 1 1 auto;
    max-width: 100%;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  .plan-line[data-tone='need'] .ps {
    color: var(--tx-needs);
  }

  .pn {
    flex: none;
    white-space: nowrap;
  }

  .err {
    color: var(--tx-error);
  }

  .new {
    flex: none;
    align-self: center;
    display: flex;
    align-items: center;
    gap: 4px;
    padding: 1px 6px;
    border: 1px solid var(--border);
    border-radius: 4px;
    color: var(--text-primary);
    font-size: var(--fs-meta);
  }

  .new kbd {
    font-family: var(--font-ui);
    color: var(--text-muted);
  }

  .leaf-wrap {
    padding-left: var(--indent);
    outline: none;
  }

  /* An info line: one line, quieter than a leaf. Name elides first; state and age never do. */
  .run {
    display: flex;
    align-items: center;
    gap: 6px;
    min-height: 20px;
    margin: 0 6px 0 0;
    padding: 1px 6px 1px 18px;
    border-radius: 4px;
    font-size: var(--fs-meta);
    line-height: 1.3;
    color: var(--text-muted);
    cursor: pointer;
    outline: none;
  }

  .run:hover {
    background: var(--rail-hover);
    color: var(--text-primary);
  }

  .run:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  .rk {
    flex: none;
    display: grid;
    place-items: center;
    width: 12px;
  }

  .rn {
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  .rs {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  .run.failed .rs,
  .run.failed .rk {
    color: var(--tx-error);
  }

  /* A verdict (failing tests): informative, never the error colour. */
  .run.finding .rs {
    color: var(--intent-info);
  }

  .run.live .rs {
    color: var(--text-primary);
  }

  .ra {
    flex: none;
    font-variant-numeric: tabular-nums;
  }

  .run-more {
    padding: 0 6px 2px 36px;
    font-size: var(--fs-meta);
    color: var(--text-muted);
  }

  .parent.other {
    margin-top: 6px;
  }

  .count {
    flex: none;
    color: var(--text-muted);
    font-weight: 400;
  }

  .empty {
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 8px;
    padding: 24px 16px;
    text-align: center;
    font-size: var(--fs-meta);
    color: var(--text-muted);
  }

  .pin-btn {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 3px 10px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--surface-overlay);
    color: var(--text-primary);
    font: inherit;
    cursor: pointer;
  }

  .more {
    align-self: flex-start;
    margin: 2px 0 0 26px;
    padding: 1px 6px;
    border: none;
    background: none;
    color: var(--text-muted);
    font: inherit;
    font-size: var(--fs-meta);
    cursor: pointer;
  }

  .more:hover {
    color: var(--text-primary);
  }

  .pin-btn:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }
</style>
