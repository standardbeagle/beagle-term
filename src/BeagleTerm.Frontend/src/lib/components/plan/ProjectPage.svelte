<script lang="ts">
  /**
   * One project: what comes next, what waits, its pieces of work with their stage and time, and then everything its sources
   * tell. Each source is optional and says in one line that it is not there. A piece's detail opens beside the page.
   */
  import { onMount } from 'svelte';
  import { compareNames, count } from '$lib/utils/formats.svelte';
  import { cautions, isAway, isLeast, morePieces, shownOf } from '$lib/utils/plan-overview';
  import { backlogOf, mergeWork, nextStep, terminalsHere } from '$lib/utils/plan-project';
  import { rangeText, silentHosts, tileState, type PlanAttentionItem } from '$lib/utils/project-plan';
  import { windowKeyOf } from '$lib/utils/rail-projects';
  import { allRows, countWords, workParts } from '$lib/utils/work-list';
  import type { PlanAxis } from '$lib/utils/plan-time';
  import { capitalized, least, notListed, plural } from '$lib/utils/plan-words';
  import { projectRootOf } from '$lib/utils/ui-actions';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { openTerminalOf, openWebPage } from '$lib/stores/plan-open';
  import { planView } from '$lib/stores/plan-view.svelte';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import { projectPanel, projectSummaryStore } from '$lib/stores/project-summary.svelte';
  import { addWork } from '$lib/stores/add-work.svelte';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { pickerProjectsOf } from '$lib/stores/picker-projects';
  import { MAY_NOT_WORK, planAccess } from '$lib/stores/plan-access.svelte';
  import { workActs } from '$lib/stores/work-acts.svelte';
  import { createWorkMove } from '$lib/stores/work-move.svelte';
  import { actionRoute } from '$lib/stores/ui-actions-wiring';
  import { unplacedStore } from '$lib/stores/unplaced.svelte';
  import type { PromptChoice } from '$lib/types/project-summary';
  import ContextMenu, { type ContextMenuItem } from '../ContextMenu.svelte';
  import PromptChoices from '../project/PromptChoices.svelte';
  import UiActionButtons from '../UiActionButtons.svelte';
  import AttentionList from './AttentionList.svelte';
  import MoveTop from './MoveTop.svelte';
  import MoveUndo from './MoveUndo.svelte';
  import PieceDetail from './PieceDetail.svelte';
  import PieceRow from './PieceRow.svelte';
  import PlanFrame from './PlanFrame.svelte';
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
  /** The terminals and checks are of the summary: a "Read again" without it kept a project on screen that no host had any more. */
  const readAgain = async () => { await Promise.all([projectPlanStore.refresh(), projectSummaryStore.refresh(), backlogStore.refreshAll()]); };
  onMount(() => unplacedStore.start());

  const o = $derived(projectPlanStore.overview);
  const project = $derived(projectPlanStore.project(key));
  const view = $derived(projectSummaryStore.byKey(key) ?? null);
  const hosts = $derived(projectPlanStore.work(key));
  const work = $derived(mergeWork(hosts));
  const unread = $derived(silentHosts(hosts));
  const sources = $derived(project ? projectPlanStore.sources(now, key) : []);
  const manyHosts = $derived(projectPlanStore.hosts.overview.length > 1 || backlogStore.hosts.length > 1);
  const away = $derived(project !== null && isAway(project));

  const needsYou = $derived((o?.needsYou ?? []).filter((i) => i.projectKey === key));
  const forAgents = $derived((o?.forAgents ?? []).filter((i) => i.projectKey === key));
  const pieces = $derived(work?.pieces ?? project?.pieces ?? []);
  const piecesTotal = $derived(work?.piecesTotal ?? project?.piecesTotal ?? 0);
  const next = $derived(nextStep(needsYou, forAgents, pieces, backlogOf(projectPlanStore.lines, key, now)));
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
  /** This project as each host with a backlog keys it. */
  const queues = $derived(pickerProjectsOf(backlogStore.hosts).filter((p) => windowKeyOf(p.project, p.hostKey) === key).flatMap((p) => {
    const host = backlogStore.host(p.hostKey);
    return host ? [{ hostKey: p.hostKey, project: p.project, name: p.name, paused: host.paused.projects.includes(p.project) }] : [];
  }));
  /** A backlog can hold work of a project that no terminal is open in, and that is not read. */
  const name = $derived(project?.name ?? view?.name ?? queues[0]?.name ?? (rows[0]?.item.projectName || 'Project'));
  const paused = $derived(queues.length > 0 && queues.every((q) => q.paused));
  function togglePause() { for (const q of queues) if (q.paused === paused) void workActs.pause(q.hostKey, paused, q.project, name); }

  const others = $derived([...(o?.projects ?? [])].sort((a, b) => compareNames(a.name, b.name)));

  let all = $state(false);
  let more = $state(false);
  let refused = $state<string | null>(null);
  const list = $derived(shownOf(pieces, all, MOST));
  const go = async (what: Promise<string | null>) => { refused = await what; };

  // ---- the menu ----
  let menuButton = $state<HTMLButtonElement>();
  let menuAt = $state<{ x: number; y: number } | null>(null);
  const menu = $derived.by((): ContextMenuItem[] => {
    const url = project?.url;
    return [
      ...(view ? [{ label: 'Open the earlier project panel', action: () => { menuButton?.focus(); projectPanel.open(key); }, testId: 'open-earlier-panel' }] : []),
      ...(url ? [{ label: 'Open the repository in your browser', action: () => void go(openWebPage(url)) }] : [])
    ];
  });
  function openMenu() {
    const r = menuButton!.getBoundingClientRect();
    menuAt = { x: r.left, y: r.bottom + 4 };
  }
  function closeMenu() {
    menuAt = null;
    // An item that opened something has given it the keyboard.
    if (!projectPanel.isOpen) menuButton?.focus();
  }

  const places = $derived((view?.parts ?? []).flatMap((p) => {
    const path = projectRootOf(p.summary);
    const sessionManagerId = actionRoute(p.hostKey);
    return path && sessionManagerId ? [{ id: `${p.hostKey} ${path}`, label: hostLabelOf(p.hostKey, p.hostLabel), place: { sessionManagerId, target: 'project' as const, path } }] : [];
  }));

  /** The question that a terminal's own screen asks. A notice or a card of the same terminal is another one. */
  const promptOf = (i: PlanAttentionItem) => {
    if (!i.owner || i.noticeId !== null || i.surfaceId !== null) return null;
    const t = view?.terminals.find((x) => x.processId === i.owner!.processId);
    return t?.prompt ? t : null;
  };
  async function answer(at: { hostKey: string; processId: string }, promptId: string, choice: PromptChoice) {
    const r = await projectSummaryStore.answer(at, promptId, choice);
    void projectSummaryStore.refresh();
    void projectPlanStore.refresh();
    return r;
  }
</script>

{#snippet actions()}
  {#if others.length > 1}
    <label class="pick"><span class="plan-sr">Project</span>
      <select class="plan-btn" value={key} data-testid="project-picker" onchange={(e) => planView.open('project', { projectKey: e.currentTarget.value })}>
        {#if !project}<option value={key}>{name}</option>{/if}
        {#each others as p (p.key)}<option value={p.key}>{p.name}</option>{/each}
      </select>
    </label>
  {/if}
  {#if queues.length > 0}
    {#if planAccess.mayManage}<button type="button" class="plan-btn" data-testid="project-pause" onclick={togglePause}>{paused ? 'Resume project' : 'Pause project'}</button>{/if}
    {#if planAccess.mayMove}<button type="button" class="plan-btn" data-testid="project-add" onclick={() => addWork.open({ hostKey: queues[0].hostKey, project: queues[0].project })}>Add work</button>{/if}
  {/if}
  {#if terminals.length > 0}
    <button type="button" class="plan-btn" onclick={() => go(openTerminalOf(terminals[0].processId))}>{terminals.length === 1 ? 'Show its terminal' : terminals[0].state.tone === 'need' ? 'Show the waiting terminal' : 'Show a terminal'}</button>
  {/if}
  {#if menu.length > 0}
    <button type="button" class="plan-btn" aria-haspopup="menu" aria-expanded={menuAt !== null} data-testid="project-menu" bind:this={menuButton} onclick={openMenu}>More</button>
  {/if}
{/snippet}

{#snippet inPlace(i: PlanAttentionItem)}
  {@const t = promptOf(i)}
  {#if t}<PromptChoices prompt={t.prompt ?? null} agent={t.agent} onAnswer={(id, choice) => answer(t, id, choice)} />{/if}
{/snippet}

{#snippet detail()}
  {#if picked && project && o}
    {#key picked.id}
      <PieceDetail piece={picked} {project} overview={o} accounts={projectPlanStore.accounts} {now} {manyHosts} onClose={() => planView.pick(null)} />
    {/key}
  {:else if pickedWork}
    {#key pickedWork.key}
      <WorkDetail row={pickedWork} {now} {manyHosts} plans={backlogStore.host(pickedWork.hostKey)?.plans} {move} onClose={() => planView.pick(null)} />
    {/key}
  {/if}
{/snippet}

<PlanFrame title={name} {sources} {actions} back={{ label: 'All projects', go: () => planView.open('overview') }}
  onRefresh={readAgain} detail={(picked && project) || pickedWork ? detail : undefined}>
  {#if refused}<p class="refused" role="alert">{refused}</p>{/if}
  {#if !project && !view && rows.length === 0 && queues.length === 0}
    {@const failed = projectPlanStore.error('overview')}
    <div class="lone" data-testid="project-not-here">
      {#if !failed && (!projectPlanStore.loaded('overview') || (o?.reading ?? 0) > 0)}
        <p role="status">Reading the project</p>
      {:else if failed || !o}
        <h3>The project could not be read</h3>
        {#if failed}<p>{failed}</p>{/if}
        {#each projectPlanStore.silent('overview') as h (h.hostKey)}<p><b>{h.hostLabel}</b>: {h.text}.</p>{/each}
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
      </div>
    </div>
    {#if projectPlanStore.error('overview')}<p class="caution" role="status">This could not be read again: {projectPlanStore.error('overview')}</p>{/if}
    {#if project && o}{#each cautions({ ...o, projects: [project], reading: 0, terminalsNotPlaced: work?.terminalsNotPlaced ?? 0 }, sources) as c (c)}<p class="caution" data-testid="plan-caution">{c}</p>{/each}{/if}
    {#each unread as h (h.hostKey)}<p class="caution" data-testid="project-unread">What {h.hostLabel} knows of this project could not be read: {h.text}.</p>{/each}
    {#if !project}<p class="caution" data-testid="project-little">{view ? 'This is a folder without a repository, or it is not read yet, so only its terminals and checks are known.' : 'No terminal is open in it and it is not read yet, so only its backlog is known.'}</p>{/if}

    {#if project}
      <div class="waiting">
        <section aria-labelledby="project-needs">
          <div class="sec"><h3 id="project-needs">Needs you</h3>
            <span>{project.counts.needsYou === 0 ? '0. No question, permission or sign-in waits for you' : count(project.counts.needsYou)}</span></div>
          {#if needsYou.length > 0}<AttentionList items={needsYou} total={project.counts.needsYou} {now} {manyHosts} forUser under={inPlace} />{/if}
        </section>
        {#if forAgents.length > 0}
          <section aria-labelledby="project-agents">
            <div class="sec"><h3 id="project-agents">An agent should pick this up</h3><span>{capitalized(least(project.counts.forAgents, isLeast(project, 'forAgents')))}. Nothing for you to do</span></div>
            <AttentionList items={forAgents} total={project.counts.forAgents} atLeast={isLeast(project, 'forAgents')} {now} {manyHosts} />
          </section>
        {/if}
      </div>

      <section class="work" class:beside={picked !== null} aria-label="Pieces of work">
        {#if pieces.length > 0}
          <div class="legend"><TimeLegend /></div>
          <div class="heads" aria-hidden="true"><span>Piece of work</span><span class="stage-head">Stage: {STAGES}</span><TimeAxis {axis} /><span>Done by</span></div>
          <h3 class="narrow">Pieces of work</h3>
          <p class="squares-key">The five squares are the stages: {STAGES}.</p>
          {#each list.shown as x (x.id)}
            <PieceRow piece={x} {axis} {now} {manyHosts} open={planView.pieceId === x.id} onOpen={() => planView.pick(planView.pieceId === x.id ? null : x.id)} />
          {/each}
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

    <MoveTop {move} />
    <section class="backlog" aria-labelledby="project-backlog" data-testid="project-backlog">
      <div class="sec"><h3 id="project-backlog">Backlog</h3><span>{countWords(parts) || 'Nothing waits or runs'}</span></div>
      {#if planAccess.isRefused}<p class="caution" data-testid="work-may-not">{MAY_NOT_WORK}</p>{/if}
      {#if paused}<p class="caution" data-testid="project-paused">This project is paused: nothing new starts in it.</p>{/if}
      {#if projectPlanStore.error('backlog') && rows.length === 0}<p class="caution">It could not be read: {projectPlanStore.error('backlog')}</p>{/if}
      <WorkLists {parts} {now} {move} {manyHosts} showProject={false} picked={planView.pieceId} onPick={(id) => planView.pick(id)} />
      <WorkSources {queues} {name} {now} />
    </section>
    <MoveUndo {move} />

    <ProjectLists {name} {project} {work} {view} {pieces} {now} {manyHosts} />

    {#if places.length > 0}
      <div class="places">{#each places as a (a.id)}<UiActionButtons place={a.place} label={`Actions on ${a.label}`} />{/each}</div>
    {/if}
    {#if view}
      <div class="fold">
        <button type="button" class="plan-btn" aria-expanded={more} data-testid="project-more" onclick={() => { more = !more; }}>{more ? 'Hide prompts, folders, time and resources' : 'Prompts, folders, time and resources'}</button>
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
  .squares-key, .narrow { display: none; }
  .squares-key { margin: 0 0 6px; font-size: 0.82em; color: var(--text-muted); }

  /* Its words are wider than a phone in some fonts. */
  .fold > button.plan-btn { max-width: 100%; white-space: normal; }
  .places { display: flex; flex-wrap: wrap; gap: 8px 16px; margin-top: 22px; }
  .fold { margin-top: 22px; padding-top: 14px; border-top: 1px solid var(--border); }
  .fold > button { white-space: normal; text-align: left; }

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
