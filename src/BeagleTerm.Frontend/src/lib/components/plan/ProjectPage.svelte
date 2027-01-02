<script lang="ts">
  /**
   * One project in tabs, each about one thing and as large as the page: it opens on what goes on now. Each source is optional and says in one
   * line that it is not there. The detail of a piece or a task opens beside the page.
   */
  import { onMount, tick } from 'svelte';
  import { cautions, isAway, isLeast, onHost, projectsKnown, waitingTerminalsAsItems } from '$lib/utils/plan-overview';
  import { backlogOf, failingChecks, mergeWork, nextStep, terminalsHere, promptOf } from '$lib/utils/plan-project';
  import { rangeText, silentHosts, summarySourceOf, tileState } from '$lib/utils/project-plan';
  import { windowKeyOf } from '$lib/utils/rail-projects';
  import { allRows, countWords, workParts } from '$lib/utils/work-list';
  import { capitalized, least, plural } from '$lib/utils/plan-words';
  import { count } from '$lib/utils/formats.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import ProjectTalk from './ProjectTalk.svelte';
  import { planShell } from '$lib/stores/plan-shell';
  import { planView } from '$lib/stores/plan-view.svelte';
  import { registerNavView, stepIndex, type NavAnswer } from '$lib/stores/view-nav';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import { proofStore } from '$lib/stores/proof.svelte';
  import ProjectSummaries from './ProjectSummaries.svelte';
  import { projectGoalsStore } from '$lib/stores/project-goals.svelte';
  import { pickedGoal, type PieceOf, groupsIn } from '$lib/utils/plan-goals';
  import { projectSummaryStore } from '$lib/stores/project-summary.svelte';
  import { addWork } from '$lib/stores/add-work.svelte';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { pickerProjectsOf } from '$lib/stores/picker-projects';
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import { workActs } from '$lib/stores/work-acts.svelte';
  import { createWorkMove } from '$lib/stores/work-move.svelte';
  import ContextMenu, { type ContextMenuItem } from '../ContextMenu.svelte';
  import GoalPanel from './GoalPanel.svelte';
  import GoalUndo from './GoalUndo.svelte';
  import LeftoverBranches from './LeftoverBranches.svelte';
  import MoveTop from './MoveTop.svelte';
  import MoveUndo from './MoveUndo.svelte';
  import PieceDetail from './PieceDetail.svelte';
  import PlanFrame from './PlanFrame.svelte';
  import ProjectCounts from './ProjectCounts.svelte';
  import ProjectLists from './ProjectLists.svelte';
  import ProjectMore from './ProjectMore.svelte';
  import ProjectTile from './ProjectTile.svelte';
  import WorkDetail from './WorkDetail.svelte';
  import PlanTabs from './PlanTabs.svelte';
  import TaskView from './graph/TaskView.svelte';
  import { PROJECT_TABS, tabOf, type ProjectTab } from '$lib/stores/project-tabs';
  import { taskGraphStore } from '$lib/stores/task-graph.svelte';
  import { taskView } from '$lib/stores/task-view.svelte';
  import type { TaskNode } from '$lib/utils/task-graph';
  import { hasTerminal } from '$lib/utils/backlog';
  import BacklogArea from './tabs/BacklogArea.svelte';
  import NothingStarts from './tabs/NothingStarts.svelte';
  import NowTab from './tabs/NowTab.svelte';
  import NeedsArea from './tabs/NeedsArea.svelte';
  import PiecesArea from './tabs/PiecesArea.svelte';
  import PlacesArea from './tabs/PlacesArea.svelte';
  import type { PlanPageProps } from './pages';

  let { now }: PlanPageProps = $props();

  // PlanHost mounts the page anew for another project.
  const key = planView.projectKey ?? '';

  $effect(() => projectPlanStore.startWork(key));
  $effect(() => projectPlanStore.start('machines', 'accounts', 'backlog'));
  $effect(() => projectSummaryStore.start());
  $effect(() => projectGoalsStore.start());
  $effect(() => proofStore.start());
  $effect(() => taskGraphStore.start());
  /** The terminals and checks are of the summary: a "Read again" without it kept a project on screen that no host had any more. */
  const readAgain = async () => { await Promise.all([projectPlanStore.refresh(), projectSummaryStore.refresh(), backlogStore.refreshAll(), projectGoalsStore.refresh(), taskGraphStore.refresh()]); };
  onMount(planShell.watchTerminals);
  const { UntakenAnswers } = planShell;

  const o = $derived(projectPlanStore.overview);
  const project = $derived(projectPlanStore.project(key));
  const view = $derived(projectSummaryStore.byKey(key) ?? null);
  const hosts = $derived(projectPlanStore.work(key));
  const work = $derived(mergeWork(hosts));
  const unread = $derived(silentHosts(hosts));
  /** Its own hosts' summaries: the agents, notices and checks of this page. */
  const summary = $derived.by(() => {
    const own = new Set([...(project?.parts ?? []), ...(view?.parts ?? [])].map((p) => p.hostKey));
    const reads = projectSummaryStore.hosts.filter((h) => own.has(h.hostKey))
      .map((h) => ({ at: projectSummaryStore.lastRead(h.hostKey), error: h.error, unsupported: h.unsupported }));
    return own.size > 0 ? summarySourceOf(reads, projectSummaryStore.error, now) : null;
  });
  const sources = $derived([...(project ? projectPlanStore.sources(now, key) : []), ...(summary ? [summary] : [])]);
  const manyHosts = $derived(projectPlanStore.hosts.overview.length > 1 || backlogStore.hosts.length > 1);
  const away = $derived(project !== null && isAway(project));

  /** Of a folder that the overview does not have, the summary still knows whose terminal asks, but not what a plan asks. */
  const needsYou = $derived.by(() => {
    const here = (o?.needsYou ?? []).filter((i) => i.projectKey === key);
    return project || !view ? here : [...here.filter((i) => i.itemId !== null), ...waitingTerminalsAsItems(view, now)];
  });
  const needsYouTotal = $derived(project?.counts.needsYou ?? needsYou.length);
  const forAgents = $derived((o?.forAgents ?? []).filter((i) => i.projectKey === key));
  const pieces = $derived.by(() => {
    const read = work?.pieces ?? project?.pieces ?? [];
    return project ? read.map((x) => projectGoalsStore.withGoal(project, x)) : read;
  });
  /** Every goal with its open pieces, those of this page as the page has read them. */
  const goals = $derived(projectGoalsStore.groupsOf(project ? { ...project, pieces } : null));
  const goal = $derived(pickedGoal(planView.pieceId, goals));
  const goalsHere = $derived([...groupsIn(goals.open, key), ...groupsIn(goals.done, key)]);
  const piecesTotal = $derived(work?.piecesTotal ?? project?.piecesTotal ?? 0);
  /** In the words of the question that the buttons below answer. */
  const next = $derived.by(() => nextStep(needsYou.map((i) => ({ ...i, title: promptOf(view, i)?.question ?? i.title })), forAgents, pieces, backlogOf(projectPlanStore.lines, key, now)));
  const finish = $derived.by(() => {
    const n = project?.next;
    const f = n?.finish;
    // The merge queue says what is next where nothing measured says when.
    if (n && f?.state === 'no-basis') return { title: n.title, when: 'with no basis for a time yet' };
    return n && f && f.halfBy !== null && f.mostBy !== null && f.mostBy > now ? { title: n.title, when: rangeText(Math.max(now, f.halfBy), f.mostBy, now) } : null;
  });
  const terminals = $derived(terminalsHere(view, pieces, now, manyHosts));
  const picked = $derived(pieces.find((p) => p.id === planView.pieceId) ?? null);
  // ---- its part of the backlog ----
  const move = createWorkMove(() => now);
  const parts = $derived(workParts(backlogStore.hosts, projectPlanStore.lines, (h) => hostLabelOf(h), key));
  const rows = $derived(allRows(parts));
  const pickedWork = $derived(picked ? null : (rows.find((r) => r.item.id === planView.pieceId) ?? null));
  /** The item whose title and prompt are being changed in its detail. */
  let editing = $state<string | null>(null);
  // With another detail, or none, the form is gone, and does not come back by itself.
  $effect(() => { if (editing !== null && planView.pieceId !== editing) editing = null; });
  /** This project as each host with a backlog keys it. */
  const queues = $derived(pickerProjectsOf(backlogStore.hosts).filter((p) => windowKeyOf(p.project, p.hostKey) === key).flatMap((p) => {
    const host = backlogStore.host(p.hostKey);
    return host ? [{ hostKey: p.hostKey, project: p.project, name: p.name, paused: host.paused.projects.includes(p.project) }] : [];
  }));
  /** A backlog can hold work of a project that no terminal is open in, and that is not read. */
  const name = $derived(project?.name ?? view?.name ?? queues[0]?.name ?? (rows[0]?.item.projectName || 'Project'));
  const isHere = $derived(project !== null || view !== null || rows.length > 0 || queues.length > 0);
  const paused = $derived(queues.length > 0 && queues.every((q) => q.paused));
  function togglePause() { for (const q of queues) if (q.paused === paused) void workActs.pause(q.hostKey, paused, q.project, name); }

  const others = $derived(projectsKnown(o?.projects ?? [], projectSummaryStore.projects));

  // ---- the tabs: what goes on now comes first each time, unless a link asks for a section of another ----
  const picture = $derived(taskGraphStore.picture(key));
  const ownTasks = $derived(picture.tasks.filter((t) => t.projectKey === key));
  const startAt = planView.takeSection();
  let tab = $state<ProjectTab>(tabOf(startAt));
  const failing = $derived(view ? failingChecks(view) : 0);
  const has = $derived<Record<ProjectTab, boolean>>({
    now: true, tasks: queues.length > 0 || rows.length > 0 || ownTasks.length > 0, pieces: project !== null, checks: true,
    folders: view !== null || queues.length > 0, time: view !== null || proofStore.summariesOf(key).length > 0, prompts: view !== null
  });
  const tabs = $derived.by(() => {
    const openTasks = ownTasks.filter((t) => t.state !== 'finished');
    const asking = openTasks.filter((t) => t.state === 'needs-you').length;
    const note: Partial<Record<ProjectTab, string | null>> = {
      now: project?.counts.running ? `${least(project.counts.running, isLeast(project, 'running'))} running` : null,
      tasks: openTasks.length > 0 ? count(openTasks.length) : null, pieces: piecesTotal > 0 ? count(piecesTotal) : null, checks: failing > 0 ? `${count(failing)} failed` : null
    };
    const need: Partial<Record<ProjectTab, string | null>> = { now: needsYouTotal > 0 ? `${count(needsYouTotal)} ${needsYouTotal === 1 ? 'needs' : 'need'} you` : null, tasks: asking > 0 ? count(asking) : null };
    return PROJECT_TABS.filter((t) => has[t.id]).map((t) => ({ ...t, note: note[t.id], need: need[t.id] }));
  });
  /** A tab can go with its last content, or its link be from before. */
  const shown = $derived(has[tab] ? tab : 'now');
  const sectionsOf = (id: ProjectTab) => PROJECT_TABS.find((t) => t.id === id)!.sections;
  const PANEL = 'project-tab';
  /** Tasks run in terminals of their own: those are not listed once more. */
  const asTasks = $derived(new Set(rows.filter((r) => hasTerminal(r.item) && ownTasks.some((t) => t.id === r.item.id && t.state === 'running')).flatMap((r) => (r.item.processId ? [r.item.processId] : []))));
  let refused = $state<string | null>(null);
  function openPiece(p: PieceOf) {
    if (p.project.key === key) planView.pick(p.piece.id);
    else planView.open('project', { projectKey: p.project.key, pieceId: p.piece.id });
  }
  const go = async (what: Promise<string | null>) => { refused = await what; };

  // ---- the menu ----
  let menuButton = $state<HTMLButtonElement>();
  let menuAt = $state<{ x: number; y: number } | null>(null);
  const menu = $derived.by((): ContextMenuItem[] => {
    const url = project?.url;
    return [
      ...(url ? [{ label: 'Open the repository in your browser', action: () => void go(planShell.openWebPage(url)) }] : [])
    ];
  });
  function openMenu() {
    const r = menuButton!.getBoundingClientRect();
    menuAt = { x: r.left, y: r.bottom + 4 };
  }
  function closeMenu() {
    menuAt = null;
    menuButton?.focus();
  }

  // ---- what its computers told, and which did not ----
  const on = $derived([...new Map([...(project?.parts ?? []), ...(view?.parts ?? [])].map((p) => [p.hostKey, hostLabelOf(p.hostKey, p.hostLabel)])).values()]);
  const sentence = (text: string) => `${text.replace(/\.$/, '')}.`;
  const summaryFaults = $derived(projectSummaryStore.hosts.flatMap((h) => (h.error ? [{ key: h.hostKey, label: hostLabelOf(h.hostKey, h.label), text: h.error }] : [])));
  /** Its own hosts whose agents, notices and checks are missing from what is counted here. */
  const notCounted = $derived(summaryFaults.filter((f) => project?.parts.some((p) => p.hostKey === f.key)));
  /** Why the page can be empty: each host that did not answer, once. */
  const faults = $derived([...new Map([
    ...summaryFaults, ...projectPlanStore.silent('overview').map((h) => ({ key: h.hostKey, label: h.hostLabel, text: h.text }))
  ].map((f) => [f.key, f])).values()]);

  // ---- the leader's project commands (rail/leader-entry.ts) ----
  let frame = $state<HTMLElement>();
  /** What next and previous section stop at, in the order of the open tab. */
  const sections = (): HTMLElement[] => [...(frame?.querySelectorAll<HTMLElement>('[data-plan-section]') ?? [])];
  function goTo(section: HTMLElement | undefined) {
    section?.focus({ preventScroll: true });
    section?.scrollIntoView({ block: 'nearest' });
  }
  async function goToSection(id: string) {
    tab = tabOf(id);
    if (id === 'project-backlog') taskView.look = 'line';
    await tick();
    const section = sections().find((s) => s.dataset.planSection === id);
    goTo(section);
    return section !== undefined;
  }
  /** The button that leads there is gone with its tab, so the keyboard goes on from the new one. */
  async function openTasks() {
    wanted = null;
    tab = 'tasks';
    await tick();
    document.getElementById(`${PANEL}-tasks`)?.focus();
  }
  /** What a task here waits for can be another project's, and its detail is on that one's page. */
  function pickTask(t: TaskNode) {
    if (t.projectKey !== key) planView.open('project', { projectKey: t.projectKey, pieceId: t.id });
    else planView.pick(planView.pieceId === t.id ? null : t.id);
  }
  const sectionNow = () => sections().find((s) => s.contains(document.activeElement));

  /** On past the last section of a tab to the first of the next one that has any. */
  async function stepSection(step: 1 | -1): Promise<NavAnswer> {
    const all = sections();
    const to = stepIndex(all.findIndex((s) => s.contains(document.activeElement)), step, all.length);
    if (all.length > 0 && to !== null) return goTo(all[to]);
    const [from, kept] = [shown, document.activeElement as HTMLElement | null];
    for (let i = tabs.findIndex((t) => t.id === shown) + step; i >= 0 && i < tabs.length; i += step) {
      tab = tabs[i].id;
      await tick();
      const there = sections();
      if (there.length > 0) return goTo(there.at(step === 1 ? 0 : -1));
    }
    if (tab !== from) { tab = from; await tick(); }
    if (kept?.isConnected) kept.focus({ preventScroll: true }); else goTo(sections().at(step === 1 ? -1 : 0));
    return step === 1 ? 'This is the last section' : 'This is the first section';
  }

  /** In the order of the lists of projects; the keyboard stays on the part of the page it is on. */
  function stepProject(step: 1 | -1): NavAnswer {
    const { projects } = projectSummaryStore;
    const to = stepIndex(projects.findIndex((p) => p.key === key), step, projects.length);
    if (to === null) return step === 1 ? 'This is the last project' : 'This is the first project';
    planView.open('project', { projectKey: projects[to].key, section: sectionNow()?.dataset.planSection });
  }

  /** The terminal of the row the keyboard is on, else the first that opens: one that waits for the user comes first. */
  async function goToTerminal(): Promise<NavAnswer> {
    const at = document.activeElement?.closest<HTMLElement>('[data-process-id]');
    const row = at && frame?.contains(at) ? at.dataset.processId : undefined;
    let first: string | null = null;
    for (const id of row ? [row] : terminals.map((t) => t.processId)) {
      const why = await planShell.openTerminal(id);
      if (why === null) return null;
      first ??= why;
    }
    return first ?? 'This project has no terminal running';
  }

  onMount(() => registerNavView('project', {
    nextSection: () => stepSection(1), prevSection: () => stepSection(-1), terminal: goToTerminal,
    nextProject: () => stepProject(1), prevProject: () => stepProject(-1)
  }));
  // After the frame has put the keyboard on the title, where it stays when this project has no such part.
  // Its part may be read only later: then the keyboard goes there once it is, unless it has gone elsewhere by then.
  let wanted = startAt;
  $effect(() => {
    void [shown, project, view, work, rows, picture];
    if (!wanted) return;
    const at = document.activeElement;
    if (at && at !== document.body && !at.matches('.title')) { wanted = null; tab = shown; }
    else void goToSection(wanted).then((found) => { if (found) wanted = null; });
  });
</script>

{#snippet actions()}
  {#if others.length > 1}
    <label class="pick"><span class="plan-sr">Project</span>
      <select class="plan-btn" value={key} data-testid="project-picker" onchange={(e) => planView.open('project', { projectKey: e.currentTarget.value })}>
        {#if !others.some((p) => p.key === key)}<option value={key}>{name}</option>{/if}
        {#each others as p (p.key)}<option value={p.key}>{p.name}</option>{/each}
      </select>
    </label>
  {/if}
  {#if queues.length > 0}
    {#if planAccess.mayManage}<button type="button" class="plan-btn" data-testid="project-pause" onclick={togglePause}>{paused ? 'Resume project' : 'Pause project'}</button>{/if}
    {#if planAccess.mayMove}<button type="button" class="plan-btn" data-testid="project-add" onclick={() => addWork.open({ hostKey: queues[0].hostKey, project: queues[0].project })}>Add work</button>{/if}
    {#if planShell.openTalk}<ProjectTalk places={queues} />{/if}
  {/if}
  {#if terminals.length > 0}
    <button type="button" class="plan-btn" onclick={() => go(planShell.openTerminal(terminals[0].processId))}>{terminals.length === 1 ? 'Show its terminal' : terminals[0].state.tone === 'need' ? 'Show the waiting terminal' : 'Show a terminal'}</button>
  {/if}
  {#if menu.length > 0}
    <button type="button" class="plan-btn" aria-haspopup="menu" aria-expanded={menuAt !== null} data-testid="project-menu" bind:this={menuButton} onclick={openMenu}>More</button>
  {/if}
{/snippet}

{#snippet hostFaults()}
  <div data-testid="project-host-faults">
    {#if projectSummaryStore.error}<p>Its terminals and checks could not be read: {sentence(projectSummaryStore.error)}</p>{/if}
    {#each faults as f (f.key)}<p><b>{f.label}</b>: {sentence(f.text)}</p>{/each}
  </div>
{/snippet}

{#snippet detail()}
  {#if goal}
    {#key planView.pieceId}<GoalPanel group={goal} {now} onPiece={openPiece} onClose={() => planView.pick(null)} />{/key}
  {:else if picked && project && o}
    {#key picked.id}
      <PieceDetail piece={picked} project={{ ...project, pieces, piecesTotal }} overview={o} accounts={projectPlanStore.accounts} {now} {manyHosts} tasks={work?.tasks.tasks} onClose={() => planView.pick(null)} />
    {/key}
  {:else if pickedWork}
    {#key pickedWork.key}
      <WorkDetail row={pickedWork} {now} {manyHosts} plans={backlogStore.host(pickedWork.hostKey)?.plans} {move} onClose={() => planView.pick(null)}
        editing={editing === pickedWork.item.id} onEdit={(on) => { editing = on ? pickedWork.item.id : null; }} />
    {/key}
  {/if}
{/snippet}

{#snippet tabBar()}<PlanTabs label="Parts of the project" {tabs} value={shown} panel={PANEL} onPick={(id) => { wanted = null; tab = id; }} />{/snippet}
{#snippet needs()}
  {#if project || needsYou.length > 0}
    <NeedsArea {project} {view} {needsYou} total={needsYouTotal} {forAgents} {now} {manyHosts} />
  {/if}
  {#if UntakenAnswers}<UntakenAnswers windowKey={key} {now} {manyHosts} />{/if}
{/snippet}
{#snippet lists()}<ProjectLists {name} {project} {work} {view} {pieces} {now} {manyHosts} show={['project-terminals']} shownAsTasks={asTasks} />{/snippet}
{#snippet merged()}<ProjectLists {name} {project} {work} {view} {pieces} {now} {manyHosts} show={['project-merged']} />{/snippet}
{#snippet line()}
  <MoveTop {move} />
  <BacklogArea {queues} {name} {parts} {paused} {move} {now} {manyHosts} onEdit={(id) => { planView.pick(id); editing = id; }} />
  <MoveUndo {move} />
{/snippet}

<PlanFrame bind:frame title={name} {sources} {actions} back={{ label: 'All projects', go: () => planView.open('overview') }}
  onRefresh={readAgain} tabs={isHere ? tabBar : undefined} panel={isHere ? { id: PANEL, tab: `${PANEL}-${shown}` } : undefined} fill={isHere && shown === 'tasks'} detail={goal || (picked && project) || pickedWork ? detail : undefined}>
  {#if refused}<p class="refused" role="alert">{refused}</p>{/if}
  {#if !isHere}
    {@const failed = projectPlanStore.error('overview')}
    <div class="lone" data-testid="project-not-here">
      {#if !failed && (!projectPlanStore.loaded('overview') || (o?.reading ?? 0) > 0 || !(projectSummaryStore.loaded || projectSummaryStore.error))}
        <p role="status">Reading the project</p>
        {@render hostFaults()}
      {:else if failed || !o}
        <h3>The project could not be read</h3>
        {#if failed}<p>{failed}</p>{/if}
        {@render hostFaults()}
        <button type="button" class="plan-btn" onclick={readAgain}>Read again</button>
      {:else if faults.length > 0 || projectSummaryStore.error}
        <h3>No computer that answered has this project now</h3>
        {@render hostFaults()}
        <button type="button" class="plan-btn" onclick={readAgain}>Read again</button>
      {:else}
        <h3>No connected computer has this project now</h3>
        <p>It appears again when a terminal opens in it, or when its computer connects.</p>
      {/if}
    </div>
  {:else}
    {#if shown === 'now'}
      <div class="lead">
        <ProjectTile {name} state={project ? tileState(project.counts, away) : 'quiet'} />
        <div>
          <p class="next" data-testid="project-next">
            {#if next}<b data-tone={next.tone}>{next.lead}:</b> {next.what}
            {:else if project && project.counts.running > 0}<b>Nothing waits.</b> {capitalized(plural(project.counts.running, 'piece is', 'pieces are', isLeast(project, 'running')))} being worked on.
            {:else if !project && countWords(parts)}<b>In its backlog:</b> {countWords(parts)}.
            {:else}<b>Nothing waits, and nothing runs.</b>{/if}
          </p>
          {#if finish}<p>Next to finish: {finish.title}, {finish.when}.</p>{/if}
          {#if project?.counts.late}<p data-tone="trouble" data-testid="project-late">{capitalized(plural(project.counts.late, 'piece is', 'pieces are', isLeast(project, 'late')))} late.</p>{/if}
          {#if view}<ProjectCounts {view} onChecks={view.checks.trends.length > 0 ? () => goToSection('project-checks') : undefined} />{/if}
          {#if on.length > 0}<p class="hosts" data-testid="project-hosts">{capitalized(onHost(on))}</p>{/if}
        </div>
      </div>
      {#if projectPlanStore.error('overview')}<p class="plan-caution" role="status">This could not be read again: {projectPlanStore.error('overview')}</p>{/if}
      {#if project && o}{#each cautions({ ...o, projects: [project], reading: 0, terminalsNotPlaced: work?.terminalsNotPlaced ?? 0 }, sources) as c (c)}<p class="plan-caution" data-testid="plan-caution">{c}</p>{/each}{/if}
      {#each unread as h (h.hostKey)}<p class="plan-caution" data-testid="project-unread">What {h.hostLabel} knows of this project could not be read: {h.text}.</p>{/each}
      {#each notCounted as f (f.key)}<p class="plan-caution" data-testid="project-not-counted">The agents, notices and checks of {f.label} are not known now: {sentence(f.text)}</p>{/each}
      {#if projectSummaryStore.error}<p class="plan-caution" data-testid="project-not-counted">Its agents, notices and checks could not be read{view ? ' again' : ''}: {sentence(projectSummaryStore.error)}</p>{/if}
      {#if !project}<p class="plan-caution" data-testid="project-little">{view ? 'This is a folder without a repository, or it is not read yet, so only its terminals and checks are known.' : 'No terminal is open in it and it is not read yet, so only its backlog is known.'}</p>{/if}

      <NothingStarts {queues} {paused} {now} {manyHosts} />
      <NowTab project={key} {picture} {now} {needs} terminals={lists} {merged} onTasks={openTasks} />
    {:else if shown === 'tasks'}
      <TaskView project={key} {now} picked={planView.pieceId} onPick={pickTask} line={queues.length > 0 || rows.length > 0 ? line : undefined} />
    {:else if shown === 'pieces' && project}
      <PiecesArea {project} {work} {pieces} total={piecesTotal} goals={goalsHere} beside={picked !== null || goal !== null} {now} {manyHosts} />
      <GoalUndo />
      <div class="below"><ProjectLists {name} {project} {work} {view} {pieces} {now} {manyHosts} show={sectionsOf('pieces')} /></div>
    {:else if shown === 'checks'}
      <ProjectLists {name} {project} {work} {view} {pieces} {now} {manyHosts} show={sectionsOf('checks')} />
      {#if view}<div class="below"><ProjectMore {view} {now} show={sectionsOf('checks')} /></div>{/if}
    {:else if shown === 'folders'}
      <div class="stack">
        <LeftoverBranches {queues} {now} {manyHosts} />
        <PlacesArea {view} />
        {#if view}<ProjectMore {view} {now} show={sectionsOf('folders')} />{/if}
      </div>
    {:else if shown === 'time'}
      <div class="stack">
        {#if view}<ProjectMore {view} {now} show={sectionsOf('time')} />{/if}
        <ProjectSummaries project={key} {manyHosts} />
      </div>
    {:else if view}
      <ProjectMore {view} {now} show={sectionsOf('prompts')} />
    {/if}
  {/if}
</PlanFrame>
{#if menuAt}<ContextMenu items={menu} x={menuAt.x} y={menuAt.y} label="More for this project" onClose={closeMenu} />{/if}

<style>
  h3 { margin: 0; font-size: 1em; font-weight: 650; }
  .pick { min-width: 0; }
  select { max-width: min(18em, 60cqw); text-overflow: ellipsis; background: var(--surface-base); }
  .refused { margin: 0 0 10px; color: var(--tx-trouble); }
  .lead { display: flex; align-items: flex-start; gap: 11px; margin-bottom: 14px; max-width: 78ch; }
  .lead > div { min-width: 0; }
  .lead p { margin: 0 0 2px; overflow-wrap: anywhere; line-height: 1.45; }
  .lead .next { font-size: 1.08em; }
  .hosts { font-size: 0.88em; color: var(--text-muted); overflow-wrap: anywhere; }

  .below { margin-top: 24px; }
  .stack { display: grid; gap: 24px; }

  .lone { max-width: 60ch; margin: 9vh auto 0; line-height: 1.6; }
  .lone h3 { font-size: 1.2em; margin-bottom: 6px; }
  .lone p { margin: 0 0 10px; overflow-wrap: anywhere; }
</style>
