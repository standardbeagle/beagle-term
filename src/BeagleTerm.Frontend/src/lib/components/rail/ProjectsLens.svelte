<script lang="ts" module>
  export { projectRows } from './project-rows';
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
  import { hostLabelOf, hostTitleOf, sameComputer } from '$lib/utils/host-name';
  import { hostUriOf } from '$lib/utils/connection-summary';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { countWords, partOf, workParts, type WorkPart, type WorkRow } from '$lib/utils/work-list';
  import { isEmptyPinned, windowKeyOf, type ProjectGroup, type ProjectPin, type RecentProject } from '$lib/utils/rail-projects';
  import { cdCommand, startSessionRunning } from '$lib/utils/start-session';
  import type { ContextMenuItem } from '../ContextMenu.svelte';
  import When from '../When.svelte';
  import NodeRow from './NodeRow.svelte';
  import HostTag from './HostTag.svelte';
  import InfoRow from './InfoRow.svelte';
  import { projectRows, RECENT_PREVIEW, type ProjectRow } from './project-rows';
  import { actionPlaceOf, createProjectRowMenu, recentPin } from './project-row-menu';
  import { agoText, runsPhrase } from './run-line-words';
  import RailIcon from './rail-icons.svelte';
  import ReviewsSection from './ReviewsSection.svelte';
  import ProjectNotices from './ProjectNotices.svelte';
  import { notices } from '$lib/stores/posts.svelte';
  import { runLineSources } from '$lib/stores/run-line-sources.svelte';
  import { projectSummaryStore } from '$lib/stores/project-summary.svelte';
  import { planView } from '$lib/stores/plan-view.svelte';
  import ProjectDockLines from '../project/ProjectDockLines.svelte';
  import { minuteClock } from '$lib/stores/activity-clock.svelte';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import { railStatus } from '$lib/utils/plan-overview';
  import PlanNav from './PlanNav.svelte';
  import { actionsWhenAsked } from '$lib/stores/ui-actions-wiring';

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

  const menuFor = createProjectRowMenu({ projects, hasWork: (key) => work.has(key), openProject: (key) => openProject(key), newSessionHere });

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
      `last active ${agoText(r.lastActive, railClock.now)}`, waitingIn(r.key), unreadPhrase(r.key), tail].filter(Boolean).join(', ');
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
          {#if row.kind === 'run' || row.kind === 'work'}
            <InfoRow {row} {...sib} tabStop={row.key === stop} now={railClock.now} onkeydown={(e) => handleKeydown(e, row)} onfocus={() => { stopKey = row.key; }}
              onactivate={() => activate(row)} onmenu={(x, y) => void openMenu(row, x, y)} />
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
                <span class="m" title={st ? undefined : `${recentHosts(row.recent)} · ${agoText(row.recent.lastActive, railClock.now)}\n${recentHostsTitle(row.recent)}`}>
                  {#if st === 'connecting'}connecting…{:else if st}<span class="err">{st.failed}</span>{:else}<span>{recentHosts(row.recent)}</span> · <When at={row.recent.lastActive}>{agoText(row.recent.lastActive, railClock.now)}</When>{/if}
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
