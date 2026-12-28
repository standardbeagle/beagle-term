<script lang="ts">
  /**
   * "All projects": what needs the user first, then what an agent should pick up and what room there is, then every project with
   * its open pieces, those with something going on first. What waits for whom, the stages and the times are the daemon's.
   */
  import { onMount } from 'svelte';
  import { SvelteSet } from 'svelte/reactivity';
  import { count } from '$lib/utils/formats.svelte';
  import { accountRoom, namesRepeat, cautions, isAway, leadSentence, machineRoom, morePieces, moreWords, projectGroups, shownOf } from '$lib/utils/plan-overview';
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
  const STAGES = 'task, branch, pull request, checks, merge';
  const axis = $derived<PlanAxis>({ now, spanMs: 12 * HOUR });

  $effect(() => projectPlanStore.start('overview', 'machines', 'accounts'));
  $effect(() => projectGoalsStore.start());
  planGroup.load();
  const readAgain = async () => { await Promise.all([projectPlanStore.refresh(), projectGoalsStore.refresh()]); };
  // A terminal on no desktop is opened from here too (planShell.openTerminal).
  onMount(planShell.watchTerminals);

  const o = $derived(projectPlanStore.overview);
  const silent = $derived(projectPlanStore.silent('overview'));
  const sources = $derived(projectPlanStore.sources(now));
  const manyHosts = $derived(projectPlanStore.hosts.overview.length > 1);
  const groups = $derived(projectGroups(projectGoalsStore.projects));
  const idleHere = $derived(groups.idle.filter((p) => !isAway(p)));
  const idleAway = $derived(groups.idle.filter(isAway));

  /** Projects with work that nobody brings to main: nothing new starts in them. */
  const leftOver = $derived(backlogStore.hosts.flatMap((h) => (h.branches ?? []).filter((b) => b.leftovers > 0)
    .map((b) => ({ key: windowKeyOf(b.project, h.hostKey), name: b.name, count: b.leftovers }))));

  const machines = $derived(projectPlanStore.machines.map((m) => machineRoom(m, now)));
  const accounts = $derived(projectPlanStore.accounts.map((a, _, all) => accountRoom(a, now, namesRepeat(all))));

  /** Projects whose every piece is shown, and resting ones whose pieces are. */
  const whole = new SvelteSet<string>();
  const unfolded = new SvelteSet<string>();
  const toggle = (set: SvelteSet<string>, key: string) => { if (!set.delete(key)) set.add(key); };

  const pickOf = (p: PlanProject, x: PlanPiece) => `${p.key} ${x.id}`;
  const picked = $derived.by(() => {
    for (const p of projectGoalsStore.projects) for (const x of p.pieces) if (pickOf(p, x) === planView.pieceId) return { project: p, piece: x };
    return null;
  });
  const BY: ReadonlyArray<{ id: PlanGroupBy; name: string }> = [{ id: 'project', name: 'By project' }, { id: 'goal', name: 'By goal' }];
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
  {#if planGroup.by === 'goal' && anyGoal && planAccess.mayManage}<button type="button" class="plan-btn" data-testid="goals-set" onclick={() => planView.pick(NEW_GOAL_PICK)}>Set a goal</button>{/if}
  <PlanSwitch label="How the pieces are listed" options={BY} value={planGroup.by} onPick={(by) => planGroup.set(by)} />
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
  {/if}
{/snippet}

<PlanFrame title="All projects" {sources} {actions} onRefresh={readAgain} detail={picked || goalOpen ? detail : undefined}>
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
        <p>A project appears here when a terminal opens in a repository. Nothing else is needed: this page works with this computer alone.</p>
        <p>Connect more when you want it to know more: GitHub adds pull requests, checks and issues, other machines add room for work, and a task tracker adds tasks.</p>
      {/if}
      {#each silent as h (h.hostKey)}<p><b>{h.hostLabel}</b>: {h.text}.</p>{/each}
    </div>
  {:else}
    <p class="say" data-testid="plan-say">{#each leadSentence(o, silent, now) as s, i (i)}{#if s.strong}<b data-tone={s.tone}>{s.text}</b>{:else}{s.text}{/if}{/each}</p>
    {#if projectPlanStore.error('overview')}<p class="caution" role="status">This could not be read again: {projectPlanStore.error('overview')}</p>{/if}
    {#each cautions(o, sources) as c (c)}<p class="caution" data-testid="plan-caution">{c}</p>{/each}

    {#if leftOver.length > 0}
      <p class="caution" data-testid="plan-left-over">Work left on branches that are not on main, so nothing new starts there:
        {#each leftOver as p, i (`${p.key} ${i}`)}<button type="button" class="plan-link" onclick={() => planView.open('project', { projectKey: p.key, section: 'project-branches' })}>{p.name} ({count(p.count)})</button>{' '}{/each}
      </p>
    {/if}

    <div class="two" class:alone={machines.length + accounts.length === 0}>
      <div class="waiting">
        <section aria-labelledby="plan-needs">
          <div class="sec">
            <h3 id="plan-needs">Needs you</h3>
            <span>{o.needsYouTotal === 0 ? '0. No question, permission or sign-in waits for you' : o.needsYouTotal === 1 ? '1' : `${count(o.needsYouTotal)}, the longest wait first`}</span>
          </div>
          {#if o.needsYou.length > 0}<AttentionList items={o.needsYou} total={o.needsYouTotal} {now} {manyHosts} projects={o.projects} forUser />{/if}
        </section>
        {#if o.forAgents.length > 0}
          <section aria-labelledby="plan-agents">
            <div class="sec"><h3 id="plan-agents">An agent should pick this up</h3><span>{capitalized(least(o.forAgentsTotal, o.forAgentsAtLeast))}. Nothing for you to do</span></div>
            <AttentionList items={o.forAgents} total={o.forAgentsTotal} atLeast={o.forAgentsAtLeast} {now} {manyHosts} projects={o.projects} />
          </section>
        {/if}
      </div>
      {#if machines.length + accounts.length > 0}
        <div class="room">
          {#if machines.length > 0}
            <section>
              <div class="sec">
                <h3>{machines.every((m) => m.old) ? 'Room when last read' : 'Room free right now'}</h3>
                {#if hasPlanPage('days')}<button type="button" class="plan-link" onclick={() => planView.open('days')}>Plan the next days</button>{/if}
              </div>
              <RoomList rows={machines} label="Machines" />
            </section>
          {/if}
          {#if accounts.length > 0}
            <section><div class="sec"><h3>AI accounts</h3></div><RoomList rows={accounts} label="AI accounts" /></section>
          {/if}
        </div>
      {/if}
    </div>

    {#if planGroup.by === 'goal'}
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
  {/if}
  <GoalUndo />
</PlanFrame>

<style>
  h3 { margin: 0; font-size: 1em; font-weight: 650; }
  .say { margin: 0 0 12px; max-width: 78ch; font-size: 1.04em; line-height: 1.5; overflow-wrap: anywhere; }
  .caution { margin: -6px 0 12px; max-width: 78ch; font-size: 0.9em; color: var(--text-muted); }

  .two { display: grid; grid-template-columns: minmax(0, 1fr) 24em; gap: 18px 22px; margin-bottom: 20px; }
  .two.alone { grid-template-columns: minmax(0, 1fr); }
  .two > div { min-width: 0; }
  .two section + section { margin-top: 14px; }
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
    .two { grid-template-columns: minmax(0, 1fr); }
    .room { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(22em, 100%), 1fr)); gap: 14px 30px; }
    .two .room section + section { margin-top: 0; }
    .cols { --col-gap: 10px; --name-col: 9.4em; --piece-cols: minmax(9em, 1.4fr) 13.6em minmax(6em, 0.8fr) 11.4em; }
  }
  @container plan-page (max-width: 53em) {
    .cols { grid-template-columns: minmax(0, 1fr); }
    .heads, .legend { display: none; }
    .squares-key { display: block; }
    .project { padding: 10px 0 4px; }
  }
</style>
