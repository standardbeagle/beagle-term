<script lang="ts">
  /**
   * One project: what comes next, what waits, its pieces of work with their stage and time, and then everything its sources
   * tell. Each source is optional and says in one line that it is not there. A piece's detail opens beside the page.
   */
  import { onMount, tick } from 'svelte';
  import { clock, count } from '$lib/utils/formats.svelte';
  import { attentionAct, cautions, isAway, isLeast, morePieces, onHost, projectsKnown, shownOf, waitingTerminalsAsItems } from '$lib/utils/plan-overview';
  import { backlogOf, failingChecks, mergeWork, nextStep, terminalsHere } from '$lib/utils/plan-project';
  import { rangeText, silentHosts, summarySourceOf, tileState, type PlanAttentionItem, type PlanPiece } from '$lib/utils/project-plan';
  import { windowKeyOf } from '$lib/utils/rail-projects';
  import { allRows, countWords, workParts } from '$lib/utils/work-list';
  import type { PlanAxis } from '$lib/utils/plan-time';
  import { capitalized, least, notListed, plural } from '$lib/utils/plan-words';
  import { projectRootOf } from '$lib/utils/ui-actions';
  import { hostLabelOf } from '$lib/utils/host-name';
  import ProjectTalk from './ProjectTalk.svelte';
  import { planShell } from '$lib/stores/plan-shell';
  import { planView } from '$lib/stores/plan-view.svelte';
  import { registerNavView, stepIndex, type NavAnswer } from '$lib/stores/view-nav';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import { proofStore } from '$lib/stores/proof.svelte';
  import ProjectSummaries from './ProjectSummaries.svelte';
  import { projectGoalsStore } from '$lib/stores/project-goals.svelte';
  import { goalProgress, groupsIn, pickedGoal, type PieceOf } from '$lib/utils/plan-goals';
  import { projectSummaryStore } from '$lib/stores/project-summary.svelte';
  import { addWork } from '$lib/stores/add-work.svelte';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { pickerProjectsOf } from '$lib/stores/picker-projects';
  import { MAY_NOT_WORK, planAccess } from '$lib/stores/plan-access.svelte';
  import { workActs } from '$lib/stores/work-acts.svelte';
  import { createWorkMove } from '$lib/stores/work-move.svelte';
  import type { PromptChoice } from '$lib/types/project-summary';
  import ContextMenu, { type ContextMenuItem } from '../ContextMenu.svelte';
  import PromptChoices from '../project/PromptChoices.svelte';
  import AttentionList from './AttentionList.svelte';
  import PromptCacheNote from '$lib/components/PromptCacheNote.svelte';
  import GoalHead from './GoalHead.svelte';
  import GoalPanel from './GoalPanel.svelte';
  import GoalUndo from './GoalUndo.svelte';
  import LeftoverBranches from './LeftoverBranches.svelte';
  import MoveTop from './MoveTop.svelte';
  import MoveUndo from './MoveUndo.svelte';
  import PieceDetail from './PieceDetail.svelte';
  import PieceRow from './PieceRow.svelte';
  import PlanFrame from './PlanFrame.svelte';
  import ProjectCounts from './ProjectCounts.svelte';
  import ProjectLists from './ProjectLists.svelte';
  import ProjectMore from './ProjectMore.svelte';
  import ProjectTile from './ProjectTile.svelte';
  import TimeAxis from './TimeAxis.svelte';
  import TimeLegend from './TimeLegend.svelte';
  import WorkDetail from './WorkDetail.svelte';
  import WorkLists from './WorkLists.svelte';
  import WorkSources from './WorkSources.svelte';
  import type { PlanPageProps } from './pages';

  let { now }: PlanPageProps = $props();

  const STAGES = 'task, branch, pull request, checks, merge';
  const MOST = 12;
  const axis = $derived<PlanAxis>({ now, spanMs: 12 * 3_600_000 });
  // PlanHost mounts the page anew for another project.
  const key = planView.projectKey ?? '';

  $effect(() => projectPlanStore.startWork(key));
  $effect(() => projectPlanStore.start('machines', 'accounts', 'backlog'));
  $effect(() => projectSummaryStore.start());
  $effect(() => projectGoalsStore.start());
  $effect(() => proofStore.start());
  /** The terminals and checks are of the summary: a "Read again" without it kept a project on screen that no host had any more. */
  const readAgain = async () => { await Promise.all([projectPlanStore.refresh(), projectSummaryStore.refresh(), backlogStore.refreshAll(), projectGoalsStore.refresh()]); };
  onMount(planShell.watchTerminals);
  const { Actions, UntakenAnswers } = planShell;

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
  /** Without one goal here it is one list, as it is without goals at all. */
  const anyGoal = $derived(goalsHere.length > 0);
  const piecesTotal = $derived(work?.piecesTotal ?? project?.piecesTotal ?? 0);
  /** In the words of the question that the buttons below answer. */
  const next = $derived.by(() => nextStep(needsYou.map((i) => ({ ...i, title: promptOf(i)?.question ?? i.title })), forAgents, pieces, backlogOf(projectPlanStore.lines, key, now)));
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
  const paused = $derived(queues.length > 0 && queues.every((q) => q.paused));
  const unfetched = $derived(queues.flatMap((q) => (backlogStore.host(q.hostKey)?.fetchTroubles ?? []).filter((t) => t.project === q.project).map((t) => ({ ...t, hostKey: q.hostKey }))));
  function togglePause() { for (const q of queues) if (q.paused === paused) void workActs.pause(q.hostKey, paused, q.project, name); }

  const others = $derived(projectsKnown(o?.projects ?? [], projectSummaryStore.projects));

  let all = $state(false);
  /** A part that is behind the fold opens it. */
  const startAt = planView.takeSection();
  let more = $state(startAt?.startsWith('more-') ?? false);
  let refused = $state<string | null>(null);
  const inOrder = $derived(anyGoal ? [...goalsHere.flatMap((g) => g.open.map((x) => x.piece)), ...pieces.filter((x) => !x.goal)] : pieces);
  const list = $derived(shownOf(inOrder, all, MOST));
  const underOf = (id: string | null) => list.shown.filter((x) => (x.goal?.id ?? null) === id);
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

  const places = $derived((view?.parts ?? []).flatMap((p) => {
    const path = projectRootOf(p.summary);
    const sessionManagerId = planShell.actionRoute(p.hostKey);
    return path && sessionManagerId ? [{ id: `${p.hostKey} ${path}`, label: hostLabelOf(p.hostKey, p.hostLabel), place: { sessionManagerId, target: 'project' as const, path } }] : [];
  }));

  const askerOf = (i: PlanAttentionItem) => (i.owner ? view?.terminals.find((t) => t.processId === i.owner!.processId && t.hostKey === i.hostKey) : undefined);
  /** The question that a terminal's own screen asks. A notice or a card of the same terminal is another one. */
  const onScreen = (i: PlanAttentionItem) => i.noticeId === null && i.surfaceId === null && i.itemId === null;
  const promptOf = (i: PlanAttentionItem) => (onScreen(i) ? (askerOf(i)?.prompt ?? null) : null);
  async function answer(at: { hostKey: string; processId: string }, promptId: string, choice: PromptChoice) {
    const r = await projectSummaryStore.answer(at, promptId, choice);
    void projectSummaryStore.refresh();
    void projectPlanStore.refresh();
    return r;
  }

  // ---- what its computers told, and which did not ----
  const on = $derived([...new Map([...(project?.parts ?? []), ...(view?.parts ?? [])].map((p) => [p.hostKey, hostLabelOf(p.hostKey, p.hostLabel)])).values()]);
  const failing = $derived(view ? failingChecks(view) : 0);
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
  /** What next and previous section stop at, in the order of the page. */
  const sections = (): HTMLElement[] => [...(frame?.querySelectorAll<HTMLElement>('[data-plan-section]') ?? [])];
  function goTo(section: HTMLElement | undefined) {
    section?.focus({ preventScroll: true });
    section?.scrollIntoView({ block: 'nearest' });
  }
  const goToSection = (id: string) => goTo(sections().find((s) => s.dataset.planSection === id));
  const sectionNow = () => sections().find((s) => s.contains(document.activeElement));

  function stepSection(step: 1 | -1): NavAnswer {
    const all = sections();
    if (all.length === 0) return 'This project has nothing to show yet';
    const to = stepIndex(all.findIndex((s) => s.contains(document.activeElement)), step, all.length);
    if (to === null) return step === 1 ? 'This is the last section' : 'This is the first section';
    goTo(all[to]);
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
  onMount(() => { if (startAt) void tick().then(() => goToSection(startAt)); });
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

{#snippet inPlace(i: PlanAttentionItem)}
  {@const t = askerOf(i)}
  {@const prompt = promptOf(i)}
  {#if t}
    {@const program = t.agent && t.agent !== i.owner?.name ? t.agent : null}
    {@const where = attentionAct(i).act === 'terminal' ? planShell.whereOpens(t.processId) : null}
    {#if program || t.branch}<p class="asker" data-testid="asked-by">{[program, t.branch && `on branch ${t.branch}`].filter(Boolean).join(', ')}</p>{/if}
    {#if t.root && !prompt?.detail.includes(t.root)}<p class="asker" data-testid="asked-in">Working in {t.root}</p>{/if}
    {#if where}<p class="asker" data-testid="asked-where">{where}</p>{/if}
    <PromptCacheNote record={planShell.promptCache(t.processId)} {now} />
    <!-- Also while the screen is between two questions: it says what came of the press. -->
    {#if onScreen(i)}<PromptChoices {prompt} agent={t.agent} mayNot={planAccess.mayNotAnswer} onAnswer={(id, choice) => answer(t, id, choice)} />{/if}
  {/if}
{/snippet}

{#snippet hostFaults()}
  <div data-testid="project-host-faults">
    {#if projectSummaryStore.error}<p>Its terminals and checks could not be read: {sentence(projectSummaryStore.error)}</p>{/if}
    {#each faults as f (f.key)}<p><b>{f.label}</b>: {sentence(f.text)}</p>{/each}
  </div>
{/snippet}

{#snippet rowsOf(shown: PlanPiece[])}
  {#each shown as x (x.id)}
    <PieceRow piece={x} {axis} {now} {manyHosts} open={planView.pieceId === x.id} onOpen={() => planView.pick(planView.pieceId === x.id ? null : x.id)} />
  {/each}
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

<PlanFrame bind:frame title={name} {sources} {actions} back={{ label: 'All projects', go: () => planView.open('overview') }}
  onRefresh={readAgain} detail={goal || (picked && project) || pickedWork ? detail : undefined}>
  {#if refused}<p class="refused" role="alert">{refused}</p>{/if}
  {#if !project && !view && rows.length === 0 && queues.length === 0}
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
    {#if projectPlanStore.error('overview')}<p class="caution" role="status">This could not be read again: {projectPlanStore.error('overview')}</p>{/if}
    {#if project && o}{#each cautions({ ...o, projects: [project], reading: 0, terminalsNotPlaced: work?.terminalsNotPlaced ?? 0 }, sources) as c (c)}<p class="caution" data-testid="plan-caution">{c}</p>{/each}{/if}
    {#each unread as h (h.hostKey)}<p class="caution" data-testid="project-unread">What {h.hostLabel} knows of this project could not be read: {h.text}.</p>{/each}
    {#each notCounted as f (f.key)}<p class="caution" data-testid="project-not-counted">The agents, notices and checks of {f.label} are not known now: {sentence(f.text)}</p>{/each}
    {#if projectSummaryStore.error}<p class="caution" data-testid="project-not-counted">Its agents, notices and checks could not be read{view ? ' again' : ''}: {sentence(projectSummaryStore.error)}</p>{/if}
    {#if !project}<p class="caution" data-testid="project-little">{view ? 'This is a folder without a repository, or it is not read yet, so only its terminals and checks are known.' : 'No terminal is open in it and it is not read yet, so only its backlog is known.'}</p>{/if}

    {#if project || needsYou.length > 0}
      <div class="waiting">
        <section tabindex="-1" aria-labelledby="project-needs" data-plan-section="project-needs">
          <div class="sec"><h3 id="project-needs">Needs you</h3>
            <span>{needsYouTotal === 0 ? '0. No question, permission or sign-in waits for you' : count(needsYouTotal)}</span></div>
          {#if needsYou.length > 0}<AttentionList items={needsYou} total={needsYouTotal} {now} {manyHosts} forUser under={inPlace} asksNow={(i) => promptOf(i)?.question ?? null} inPlace={(i) => promptOf(i) !== null && !planAccess.mayNotAnswer} />{/if}
        </section>
        {#if project && forAgents.length > 0}
          <section tabindex="-1" aria-labelledby="project-agents" data-plan-section="project-agents">
            <div class="sec"><h3 id="project-agents">An agent should pick this up</h3><span>{capitalized(least(project.counts.forAgents, isLeast(project, 'forAgents')))}. Nothing for you to do</span></div>
            <AttentionList items={forAgents} total={project.counts.forAgents} atLeast={isLeast(project, 'forAgents')} {now} {manyHosts} />
          </section>
        {/if}
      </div>
    {/if}

    {#if project}
      <section class="work" class:beside={picked !== null || goal !== null} tabindex="-1" aria-label="Pieces of work" data-plan-section="project-work">
        {#if pieces.length > 0}
          <div class="legend"><TimeLegend /></div>
          <div class="heads" aria-hidden="true"><span>Piece of work</span><span class="stage-head">Stage: {STAGES}</span><TimeAxis {axis} /><span>Done by</span></div>
          <h3 class="narrow">Pieces of work</h3>
          <p class="squares-key">The five squares are the stages: {STAGES}.</p>
          {#if anyGoal}
            {#each goalsHere as g (g.goal.goal.id)}
              {@const shown = underOf(g.goal.goal.id)}
              {#if shown.length > 0}<div class="group" data-testid="goal-group"><GoalHead group={g} progress={goalProgress(g, projectGoalsStore.whole)} {now} />{@render rowsOf(shown)}</div>{/if}
            {/each}
            {@const none = underOf(null)}
            {#if none.length > 0}<div class="group" data-testid="goal-none"><h3>No goal set</h3>{@render rowsOf(none)}</div>{/if}
          {:else}{@render rowsOf(list.shown)}{/if}
          {#if list.hidden.length > 0 || all}
            <button type="button" class="plan-link" aria-expanded={all} onclick={() => { all = !all; }}>{all ? 'Show fewer' : `Show ${count(list.hidden.length)} more`}</button>
          {/if}
          {#if piecesTotal > pieces.length && list.hidden.length === 0}<p class="caution cut">{notListed(piecesTotal - pieces.length, (work?.piecesLeast ?? false) || (project ? morePieces(project) : false))}</p>{/if}
        {:else}
          <h3>Pieces of work</h3>
          <p class="caution cut">{piecesTotal > 0 ? 'Its pieces of work are not read yet.' : 'Nothing is open in this project.'}</p>
        {/if}
      </section>
    {/if}

    {#if UntakenAnswers}<UntakenAnswers windowKey={key} {now} {manyHosts} />{/if}
    <LeftoverBranches {queues} {now} {manyHosts} />
    <MoveTop {move} />
    <section class="backlog" tabindex="-1" aria-labelledby="project-backlog" data-testid="project-backlog" data-plan-section="project-backlog">
      <div class="sec"><h3 id="project-backlog">Backlog</h3><span>{countWords(parts) || 'Nothing waits or runs'}</span></div>
      {#if planAccess.isRefused}<p class="caution" data-testid="work-may-not">{MAY_NOT_WORK}</p>{/if}
      {#if paused}<p class="caution" data-testid="project-paused">This project is paused: nothing new starts in it.</p>{/if}
      {#each unfetched as t (`${t.hostKey} ${t.branch}`)}<p class="caution" data-testid="project-unfetched">The branch {t.branch} could not be fetched from its remote since {clock(t.since, now)}{manyHosts ? ` (${hostLabelOf(t.hostKey)})` : ''}: {count(t.failures)} tries failed. {t.nextAt > now ? `The next one is at ${clock(t.nextAt, now)}, or at once when you start or plan an item` : 'It is tried again soon'}.</p>{/each}
      {#if projectPlanStore.error('backlog') && rows.length === 0}<p class="caution">It could not be read: {projectPlanStore.error('backlog')}</p>{/if}
      <WorkLists {parts} {now} {move} {manyHosts} showProject={false} picked={planView.pieceId} onPick={(id) => planView.pick(id)} onEdit={(id) => { planView.pick(id); editing = id; }} />
      <WorkSources {queues} {name} {now} />
    </section>
    <ProjectSummaries project={key} {manyHosts} />
    <MoveUndo {move} />
    <GoalUndo />

    <ProjectLists {name} {project} {work} {view} {pieces} {now} {manyHosts} />

    {#if Actions && places.length > 0}
      <div class="places">{#each places as a (a.id)}<Actions place={a.place} label={`Actions on ${a.label}`} />{/each}</div>
    {/if}
    {#if view}
      <div class="fold">
        <button type="button" class="plan-btn" aria-expanded={more} data-testid="project-more" data-plan-section="project-more" onclick={() => { more = !more; }}>{more ? 'Hide prompts, folders, time and resources' : 'Prompts, folders, time and resources'}</button>
        {#if !more && failing > 0}<span data-tone="trouble" data-testid="project-failing">{plural(failing, 'check', 'checks')} failed</span>{/if}
        {#if more}<ProjectMore {view} {now} />{/if}
      </div>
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
  .hosts, .asker { font-size: 0.88em; color: var(--text-muted); overflow-wrap: anywhere; }
  .asker { margin: 0; }
  .caution { margin: -4px 0 12px; max-width: 78ch; font-size: 0.9em; color: var(--text-muted); overflow-wrap: anywhere; }
  .caution.cut { margin-top: 5px; }

  .backlog { margin-top: 24px; }
  .waiting { max-width: 62em; margin-bottom: 20px; }
  .waiting section + section { margin-top: 14px; }
  .sec { display: flex; flex-wrap: wrap; align-items: baseline; gap: 0 10px; margin-bottom: 6px; }
  .sec span { font-size: 0.86em; color: var(--text-muted); }

  /* The page's columns, as on All projects, without the project's own. */
  .work { --col-gap: 14px; --piece-cols: minmax(13em, 1.5fr) 14.6em minmax(11em, 1.3fr) 13.4em; }
  .heads {
    position: sticky; top: -14px; z-index: 3; display: grid; grid-template-columns: var(--piece-cols); gap: 0 var(--col-gap); align-items: end;
    padding: 6px 0 4px; border-bottom: 1px solid var(--border-strong); background: var(--surface-base); color: var(--text-muted);
  }
  .heads span { font-size: 0.82em; line-height: 1.25; }
  .group { padding: 7px 0 5px; border-bottom: 1px solid var(--border); }
  .squares-key, .narrow { display: none; }
  .squares-key { margin: 0 0 6px; font-size: 0.82em; color: var(--text-muted); }

  .places { display: flex; flex-wrap: wrap; gap: 8px 16px; margin-top: 22px; }
  .fold { margin-top: 22px; padding-top: 14px; border-top: 1px solid var(--border); }
  /* By its class too: the frame's own rule for buttons keeps their words on one line. */
  .fold > button.plan-btn { white-space: normal; text-align: left; margin-right: 10px; }

  .lone { max-width: 60ch; margin: 9vh auto 0; line-height: 1.6; }
  .lone h3 { font-size: 1.2em; margin-bottom: 6px; }
  .lone p { margin: 0 0 10px; overflow-wrap: anywhere; }

  @container plan-page (max-width: 88em) {
    .work { --col-gap: 10px; --piece-cols: minmax(9em, 1.4fr) 13.6em minmax(7em, 1fr) 11.4em; }
  }
  /* A detail is open: it says the stage, and the times keep their room beside it. */
  @container plan-page (min-width: 53.01em) and (max-width: 88em) {
    .beside { --piece-cols: minmax(9em, 1.4fr) minmax(9em, 1.3fr) 11.4em; }
    .beside .stage-head, .beside :global(.piece > .stage) { display: none; }
  }
  @container plan-page (max-width: 53em) {
    .heads, .legend { display: none; }
    .squares-key, .narrow { display: block; }
    .narrow { margin-bottom: 4px; }
  }
</style>
