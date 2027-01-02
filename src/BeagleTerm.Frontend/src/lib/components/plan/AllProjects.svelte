<script lang="ts">
  /**
   * "All projects": what needs the user and what an agent should pick up beside the room on machines and accounts, then the tasks of every
   * project as a picture, or the pieces of work by project or goal. What waits for whom, the stages and the times are the daemon's.
   */
  import { onMount } from 'svelte';
  import { SvelteSet } from 'svelte/reactivity';
  import { count } from '$lib/utils/formats.svelte';
  import { accountRooms, cautions, computerRooms, isAway, leadSentence, morePieces, moreWords, projectGroups, shownOf } from '$lib/utils/plan-overview';
  import { capitalized, least, notListed } from '$lib/utils/plan-words';
  import { tileState, type PlanPiece, type PlanProject } from '$lib/utils/project-plan';
  import type { PlanAxis } from '$lib/utils/plan-time';
  import { hasPlanPage, planView } from '$lib/stores/plan-view.svelte';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import { projectGoalsStore } from '$lib/stores/project-goals.svelte';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { windowKeyOf } from '$lib/utils/rail-projects';
  import { planGroup, type PlanGroupBy } from '$lib/stores/plan-group.svelte';
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import { NEW_GOAL_PICK, pickedGoal, type PieceOf } from '$lib/utils/plan-goals';
  import { planShell } from '$lib/stores/plan-shell';
  import { taskGraphStore } from '$lib/stores/task-graph.svelte';
  import { createWorkMove } from '$lib/stores/work-move.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { allRows, workParts } from '$lib/utils/work-list';
  import TaskView from './graph/TaskView.svelte';
  import WorkDetail from './WorkDetail.svelte';
  import AttentionList from './AttentionList.svelte';
  import GoalPanel from './GoalPanel.svelte';
  import GoalsView from './GoalsView.svelte';
  import GoalUndo from './GoalUndo.svelte';
  import PieceDetail from './PieceDetail.svelte';
  import PieceRow from './PieceRow.svelte';
  import PlanFrame from './PlanFrame.svelte';
  import PlanSwitch from './PlanSwitch.svelte';
  import ProjectTile from './ProjectTile.svelte';
  import RoomList from './RoomList.svelte';
  import TimeAxis from './TimeAxis.svelte';
  import TimeLegend from './TimeLegend.svelte';
  import type { PlanPageProps } from './pages';

  let { now }: PlanPageProps = $props();

  const HOUR = 3_600_000;
  /** The longest waits; the others are one press away, so that they do not push the tasks off the page. */
  const MOST_WAITS = 3;
  const STAGES = 'task, branch, pull request, checks, merge';
  const axis = $derived<PlanAxis>({ now, spanMs: 12 * HOUR });

  $effect(() => projectPlanStore.start('overview', 'machines', 'accounts', 'backlog'));
  $effect(() => taskGraphStore.start());
  $effect(() => projectGoalsStore.start());
  planGroup.load();
  const readAgain = async () => { await Promise.all([projectPlanStore.refresh(), projectGoalsStore.refresh(), backlogStore.refreshAll(), taskGraphStore.refresh()]); };
  // A terminal on no desktop is opened from here too (planShell.openTerminal).
  onMount(planShell.watchTerminals);

  const o = $derived(projectPlanStore.overview);
  const silent = $derived(projectPlanStore.silent('overview'));
  const sources = $derived(projectPlanStore.sources(now));
  const manyHosts = $derived(projectPlanStore.hosts.overview.length > 1);
  const groups = $derived(projectGroups(projectGoalsStore.projects));
  const idleHere = $derived(groups.idle.filter((p) => !isAway(p)));
  const idleAway = $derived(groups.idle.filter(isAway));

  /** Projects with work that nobody merges: nothing new starts in them. */
  const leftOver = $derived(backlogStore.hosts.flatMap((h) => (h.branches ?? []).filter((b) => b.leftovers > 0)
    .map((b) => ({ key: windowKeyOf(b.project, h.hostKey), name: b.name, count: b.leftovers }))));

  const machines = $derived(computerRooms(projectPlanStore.machines, now));
  const accounts = $derived(accountRooms(projectPlanStore.accounts, now));

  /** Projects whose every piece is shown, and resting ones whose pieces are. */
  const whole = new SvelteSet<string>();
  const unfolded = new SvelteSet<string>();
  const toggle = (set: SvelteSet<string>, key: string) => { if (!set.delete(key)) set.add(key); };

  const pickOf = (p: PlanProject, x: PlanPiece) => `${p.key} ${x.id}`;
  const picked = $derived.by(() => {
    for (const p of projectGoalsStore.projects) for (const x of p.pieces) if (pickOf(p, x) === planView.pieceId) return { project: p, piece: x };
    return null;
  });
  const BY: ReadonlyArray<{ id: PlanGroupBy; name: string }> = [{ id: 'task', name: 'Tasks' }, { id: 'project', name: 'Pieces' }, { id: 'goal', name: 'Goals' }];
  const anyTask = $derived(taskGraphStore.picture().tasks.length > 0);
  /** Without a backlog there are no tasks to draw, and the pieces are what is known. */
  const by = $derived<PlanGroupBy>(planGroup.by === 'task' && taskGraphStore.loaded && !anyTask ? 'project' : planGroup.by);
  const choices = $derived(taskGraphStore.loaded && !anyTask ? BY.filter((b) => b.id !== 'task') : BY);
  const move = createWorkMove(() => now);
  const pickedWork = $derived(allRows(workParts(backlogStore.hosts, projectPlanStore.lines, (h) => hostLabelOf(h))).find((r) => r.item.id === planView.pieceId) ?? null);
  const goals = $derived(projectGoalsStore.groupsOf());
  const anyGoal = $derived(goals.open.length + goals.done.length > 0);
  /** Named only where there are goals: before the first one it would stand on every row. */
  const goalOf = (x: PlanPiece) => (anyGoal ? (x.goal?.title ?? 'No goal set') : null);
  const goal = $derived(pickedGoal(planView.pieceId, goals));
  const goalOpen = $derived(goal !== null || (planView.pieceId === NEW_GOAL_PICK && planAccess.mayManage));
  const pick = (id: string) => planView.pick(planView.pieceId === id ? null : id);
</script>

{#snippet head(p: PlanProject)}
  <button type="button" class="plan-row name" data-testid="plan-project-name" title={p.name} onclick={() => planView.open('project', { projectKey: p.key })}>
    <ProjectTile name={p.name} state={tileState(p.counts, isAway(p))} /><b>{p.name}</b>
  </button>
{/snippet}

{#snippet group(p: PlanProject)}
  {@const list = shownOf(p.pieces, whole.has(p.key))}
  {@const unlisted = p.piecesTotal - p.pieces.length}
  <section class="cols project" aria-label={p.name} data-testid="plan-project" data-project={p.key}>
    {@render head(p)}
    <div class="pieces">
      {#each list.shown as x (x.id)}
        <PieceRow piece={x} under={goalOf(x)} {axis} {now} {manyHosts} open={planView.pieceId === pickOf(p, x)} onOpen={() => pick(pickOf(p, x))} />
      {:else}
        <p class="none">Its pieces of work are not read yet.</p>
      {/each}
      {#if list.hidden.length > 0 || whole.has(p.key)}
        <button type="button" class="plan-link more" aria-expanded={whole.has(p.key)} onclick={() => toggle(whole, p.key)}>
          {whole.has(p.key) ? 'Show fewer' : moreWords(list.hidden, p.name)}
        </button>
      {/if}
      {#if unlisted > 0 && list.hidden.length === 0}<p class="none">{notListed(unlisted, morePieces(p))}</p>{/if}
    </div>
  </section>
{/snippet}

{#snippet names(label: string, list: PlanProject[])}
  <p class="rest">{label}: {#each list as p (p.key)}<button type="button" class="plan-link" onclick={() => planView.open('project', { projectKey: p.key })}>{p.name}</button>{' '}{/each}</p>
{/snippet}

{#snippet actions()}
  {#if by === 'goal' && anyGoal && planAccess.mayManage}<button type="button" class="plan-btn" data-testid="goals-set" onclick={() => planView.pick(NEW_GOAL_PICK)}>Set a goal</button>{/if}
  <PlanSwitch label="What is listed" options={choices} value={by} onPick={(by) => planGroup.set(by)} />
{/snippet}

{#snippet detail()}
  {#if goalOpen}
    {#key planView.pieceId}
      <GoalPanel group={goal} {now} onPiece={(p) => pick(pickOf(p.project, p.piece))} onClose={() => planView.pick(null)} />
    {/key}
  {:else if picked}
    {#key planView.pieceId}
      <PieceDetail piece={picked.piece} project={picked.project} overview={o!} accounts={projectPlanStore.accounts} {now} {manyHosts} onClose={() => planView.pick(null)} />
    {/key}
  {:else if pickedWork}
    {#key pickedWork.key}<WorkDetail row={pickedWork} {now} {manyHosts} plans={backlogStore.host(pickedWork.hostKey)?.plans} {move} onClose={() => planView.pick(null)} />{/key}
  {/if}
{/snippet}

<PlanFrame title="All projects" {sources} {actions} onRefresh={readAgain} detail={picked || goalOpen || pickedWork ? detail : undefined}>
  {#if !o}
    {@const failed = projectPlanStore.error('overview')}
    <div class="lone" data-testid="plan-no-answer">
      {#if failed || projectPlanStore.loaded('overview')}
        <h3>Your projects could not be read</h3>
        {#if failed}<p>{failed}</p>{/if}
        {#each silent as h (h.hostKey)}<p><b>{h.hostLabel}</b>: {h.text}.</p>{/each}
        <button type="button" class="plan-btn" onclick={readAgain}>Read again</button>
      {:else}
        <p role="status">Reading your projects</p>
      {/if}
    </div>
  {:else if o.projects.length === 0 && o.needsYou.length === 0 && o.forAgents.length === 0}
    <div class="lone" data-testid="plan-empty">
      {#if o.reading > 0}
        <p role="status">Reading your projects</p>
      {:else}
        <h3>No projects yet</h3>
        <p>No task is in the backlog either. A project appears here when a terminal opens in a repository. Nothing else is needed: this page works with this computer alone.</p>
        <p>Connect more when you want it to know more: GitHub adds pull requests, checks and issues, other machines add room for work, and a task tracker adds tasks.</p>
      {/if}
      {#each silent as h (h.hostKey)}<p><b>{h.hostLabel}</b>: {h.text}.</p>{/each}
    </div>
  {:else}
    <div class="all">
    <p class="say" data-testid="plan-say">{#each leadSentence(o, silent, now) as s, i (i)}{#if s.strong}<b data-tone={s.tone}>{s.text}</b>{:else}{s.text}{/if}{/each}</p>
    {#if projectPlanStore.error('overview')}<p class="caution" role="status">This could not be read again: {projectPlanStore.error('overview')}</p>{/if}
    {#each cautions(o, sources) as c (c)}<p class="caution" data-testid="plan-caution">{c}</p>{/each}

    {#if leftOver.length > 0}
      <p class="caution" data-testid="plan-left-over">Work left on branches that are not merged, so nothing new starts there:
        {#each leftOver as p, i (`${p.key} ${i}`)}<button type="button" class="plan-link" onclick={() => planView.open('project', { projectKey: p.key, section: 'project-branches' })}>{p.name} ({count(p.count)})</button>{' '}{/each}
      </p>
    {/if}

    <div class="head" data-testid="plan-head">
      {#if o.needsYouTotal > 0}
        <section aria-labelledby="plan-needs">
          <div class="sec"><h3 id="plan-needs">Needs you</h3><span>{o.needsYouTotal === 1 ? '1' : `${count(o.needsYouTotal)}, the longest wait first`}</span></div>
          {#if o.needsYou.length > 0}<AttentionList items={o.needsYou} total={o.needsYouTotal} most={MOST_WAITS} {now} {manyHosts} projects={o.projects} forUser />{/if}
        </section>
      {/if}
      {#if o.forAgents.length > 0}
        <section aria-labelledby="plan-agents">
          <div class="sec"><h3 id="plan-agents">An agent should pick this up</h3><span>{capitalized(least(o.forAgentsTotal, o.forAgentsAtLeast))}. Nothing for you to do</span></div>
          <AttentionList items={o.forAgents} total={o.forAgentsTotal} most={MOST_WAITS} atLeast={o.forAgentsAtLeast} {now} {manyHosts} projects={o.projects} />
        </section>
      {/if}
      <div class="room">
      {#if accounts.rows.length + accounts.unread.length > 0}
        <section data-testid="plan-accounts"><div class="sec"><h3>AI accounts</h3></div>
          <RoomList rows={accounts.rows} label="AI accounts" />
          {#if accounts.unread.length > 0}<p class="unread">Limit not known: {accounts.unread.join(', ')}</p>{/if}</section>
      {/if}
      {#if machines.length > 0}
        <section data-testid="plan-machines">
          <div class="sec">
            <h3>{machines.every((m) => m.old) ? 'Machines, when last read' : 'Machines, room free right now'}</h3>
            {#if hasPlanPage('days')}<button type="button" class="plan-link" onclick={() => planView.open('days')}>Plan the next days</button>{/if}
          </div>
          <RoomList rows={machines} label="Machines" />
        </section>
      {/if}
      </div>
    </div>

    <!-- Its own box, so that the sticky column heads end with the list and do not lie over the room below it. -->
    <div class:tasks={by === 'task'} data-testid="plan-list">
      {#if by === 'task'}
        <TaskView project={null} {now} picked={planView.pieceId} onPick={(t) => pick(t.id)} />
      {:else if by === 'goal'}
        <GoalsView {axis} {now} {manyHosts} pickOf={(p: PieceOf) => pickOf(p.project, p.piece)} />
      {:else}
        {#if groups.busy.length > 0 || unfolded.size > 0}
          <div class="legend"><TimeLegend /></div>
          <div class="cols heads" aria-hidden="true">
            <span>Project</span>
            <div class="subcols"><span>Piece of work{anyGoal ? ' and its goal' : ''}</span><span>Stage: {STAGES}</span><TimeAxis {axis} /><span>Done by</span></div>
          </div>
          <p class="squares-key">The five squares are the stages: {STAGES}.</p>
        {/if}
        {#each groups.busy as p (p.key)}{@render group(p)}{/each}
  
        {#if groups.resting.length > 0}
          <p class="rest">Open, and nobody is on it now:
            {#each groups.resting as p (p.key)}
              <button type="button" class="plan-link" aria-expanded={unfolded.has(p.key)} data-testid="plan-resting" onclick={() => toggle(unfolded, p.key)}>{p.name} ({least(p.piecesTotal, morePieces(p))})</button>{' '}
            {/each}
          </p>
          {#each groups.resting.filter((p) => unfolded.has(p.key)) as p (p.key)}{@render group(p)}{/each}
        {/if}
        {#if idleHere.length > 0}{@render names('Nothing open', idleHere)}{/if}
        {#if idleAway.length > 0}{@render names('Out of reach', idleAway)}{/if}
      {/if}
      {#if o.projectsTotal > o.projects.length}<p class="rest">{count(o.projectsTotal - o.projects.length)} more projects are not listed here.</p>{/if}
    </div>
    </div>
  {/if}
  <GoalUndo />
</PlanFrame>

<style>
  h3 { margin: 0; font-size: 1em; font-weight: 650; }
  .say { margin: 0 0 12px; max-width: 120ch; font-size: 1.04em; line-height: 1.5; overflow-wrap: anywhere; }
  .caution { margin: -6px 0 12px; max-width: 78ch; font-size: 0.9em; color: var(--text-muted); }

  /* The picture takes what is left of the page, and never so little that it cannot be read: then the page scrolls. */
  .all { display: flex; flex-direction: column; min-height: 100%; }
  .head { flex: none; display: grid; grid-template-columns: repeat(auto-fit, minmax(min(17.5em, 100%), 1fr)); gap: 14px 24px; margin-bottom: 14px; }
  .head section { min-width: 0; }
  .room { display: grid; gap: 14px; align-content: start; min-width: 0; }
  .room:empty { display: none; }
  /* Room for four columns. */
  @container plan-page (min-width: 76em) { .room { display: contents; } }
  .unread { margin: 4px 0 0; font-size: 0.86em; color: var(--text-muted); overflow-wrap: anywhere; }
  .tasks { flex: 1 0 30em; display: flex; flex-direction: column; margin: 0 -18px -24px; border-top: 1px solid var(--border); }
  .sec { display: flex; flex-wrap: wrap; align-items: baseline; gap: 0 10px; margin-bottom: 6px; }
  .sec span, .sec button { font-size: 0.86em; }
  .sec span { color: var(--text-muted); }

  /* The page's columns. Lengths follow the text, so the grid folds sooner where the text is larger. */
  .cols {
    --col-gap: 14px;
    --name-col: 10.4em;
    --piece-cols: minmax(11em, 1.2fr) 14.6em minmax(11em, 1.1fr) 13.4em;
    display: grid; grid-template-columns: var(--name-col) minmax(0, 1fr); gap: 0 var(--col-gap);
  }
  .heads {
    position: sticky; top: -14px; z-index: 3; padding: 6px 0 4px; border-bottom: 1px solid var(--border-strong); background: var(--surface-base);
    color: var(--text-muted); align-items: end;
  }
  .heads span { font-size: 0.82em; line-height: 1.25; }
  .subcols { display: grid; grid-template-columns: var(--piece-cols); gap: 0 var(--col-gap); align-items: end; }
  .project { padding: 5px 0; border-bottom: 1px solid var(--border); }
  .pieces { min-width: 0; }
  .name { display: flex; align-items: center; gap: 9px; min-width: 0; align-self: start; }
  .name b { min-width: 0; font-weight: 700; display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: 2; line-clamp: 2; overflow: hidden; overflow-wrap: anywhere; line-height: 1.25; }
  .more { font-size: 0.88em; padding: 3px 0; }
  .none { margin: 5px 0; font-size: 0.88em; color: var(--text-muted); }
  .squares-key { display: none; margin: 0 0 6px; font-size: 0.82em; color: var(--text-muted); }

  .rest { margin: 12px 0 0; font-size: 0.9em; color: var(--text-muted); line-height: 1.9; overflow-wrap: anywhere; }
  .rest button { margin-right: 10px; max-width: 100%; }

  .lone { max-width: 60ch; margin: 9vh auto 0; line-height: 1.6; }
  .lone h3 { font-size: 1.2em; margin-bottom: 6px; }
  .lone p { margin: 0 0 10px; overflow-wrap: anywhere; }

  @container plan-page (max-width: 88em) {
    .cols { --col-gap: 10px; --name-col: 9.4em; --piece-cols: minmax(9em, 1.4fr) 13.6em minmax(6em, 0.8fr) 11.4em; }
  }
  @container plan-page (max-width: 53em) {
    .tasks { display: block; flex: none; margin-inline: -12px; }
    .cols { grid-template-columns: minmax(0, 1fr); }
    .heads, .legend { display: none; }
    .squares-key { display: block; }
    .project { padding: 10px 0 4px; }
  }
</style>
