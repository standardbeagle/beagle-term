<script lang="ts">
  /**
   * "Next days": BeagleTerm's own backlog in the order it starts, across projects, with what runs and is reserved on the
   * machines and what the AI accounts have left. An item is moved in two steps: the daemon says what the move does, on screen
   * and with nothing changed, and then the user uses that order. The undo stays until it is used or put away.
   */
  import { onMount } from 'svelte';
  import { count } from '$lib/utils/formats.svelte';
  import { hostInText, hostLabelOf } from '$lib/utils/host-name';
  import { accountNote, accountWhen, assumptions, machineWords, pausedWords, SPANS, type SpanHours } from '$lib/utils/plan-days';
  import { namesRepeat } from '$lib/utils/plan-overview';
  import { ageText, OLD_AFTER_MS } from '$lib/utils/project-plan';
  import { joined } from '$lib/utils/plan-words';
  import { accountLane, type BarKind, type PlanAxis } from '$lib/utils/plan-time';
  import { allRows, workParts } from '$lib/utils/work-list';
  import { addWork } from '$lib/stores/add-work.svelte';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { MAY_NOT_WORK, planAccess } from '$lib/stores/plan-access.svelte';
  import { planView } from '$lib/stores/plan-view.svelte';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import { proofStore } from '$lib/stores/proof.svelte';
  import { projectGoalsStore } from '$lib/stores/project-goals.svelte';
  import { planShell } from '$lib/stores/plan-shell';
  import { projectRegistry } from '$lib/stores/project-registry.svelte';
  import { createWorkMove } from '$lib/stores/work-move.svelte';
  import AttentionList from './AttentionList.svelte';
  import MachineDays from './MachineDays.svelte';
  import MoveTop from './MoveTop.svelte';
  import MoveUndo from './MoveUndo.svelte';
  import PlanFrame from './PlanFrame.svelte';
  import PlanSwitch from './PlanSwitch.svelte';
  import TimeAxis from './TimeAxis.svelte';
  import TimeLane from './TimeLane.svelte';
  import TimeLegend from './TimeLegend.svelte';
  import WhenDone from './WhenDone.svelte';
  import WorkDetail from './WorkDetail.svelte';
  import WorkHosts from './WorkHosts.svelte';
  import WorkLists from './WorkLists.svelte';
  import WorkSources from './WorkSources.svelte';
  import type { PlanPageProps } from './pages';

  let { now }: PlanPageProps = $props();

  let hours = $state<SpanHours>(24);
  const axis = $derived<PlanAxis>({ now, spanMs: hours * 3_600_000 });

  $effect(() => projectPlanStore.start('overview', 'machines', 'accounts', 'backlog'));
  // A move says what it does to the days of the goals.
  $effect(() => projectGoalsStore.start());
  $effect(() => proofStore.start());
  onMount(planShell.watchTerminals);

  /** Projects something is still imported for, that their host no longer lists: they have no page of their own to stop it on. */
  const unlisted = $derived(backlogStore.hosts.filter((h) => projectRegistry.hosts.includes(h.hostKey)).flatMap((h) =>
    [...new Set(h.sources.map((s) => s.project))]
      .filter((p) => !projectRegistry.all.some((x) => x.hostKey === h.hostKey && x.daemonKey === p)).map((project) => ({ hostKey: h.hostKey, project }))));

  const lines = $derived(projectPlanStore.lines);
  const silent = $derived(projectPlanStore.silent('backlog'));
  const manyLines = $derived(projectPlanStore.hosts.backlog.length > 1);
  const isShown = (h: { hostKey: string }) => lines.some((l) => l.hostKey === h.hostKey);
  const old = $derived(lines.filter((l) => l.plan.items.length > 0 && now - l.plan.at > OLD_AFTER_MS && !silent.some((h) => h.hostKey === l.hostKey)));
  const overview = $derived(projectPlanStore.overview);
  const waits = $derived(overview?.needsYou ?? []);
  const manyHosts = $derived(projectPlanStore.hosts.overview.length > 1 || backlogStore.hosts.length > 1);

  const machines = $derived(projectPlanStore.machines);
  const idle = $derived(machines.filter((m) => machineWords(m, now).idle));
  let showIdle = $state(false);
  const listed = $derived(showIdle ? machines : machines.filter((m) => !idle.includes(m)));
  const accounts = $derived(projectPlanStore.accounts);

  const move = createWorkMove(() => now);
  const parts = $derived(workParts(backlogStore.hosts, lines, (h) => hostLabelOf(h)));
  const rows = $derived(allRows(parts));
  const picked = $derived(rows.find((r) => r.item.id === planView.pieceId) ?? null);
  const kinds = $derived<BarKind[]>(['running', 'planned', 'could', 'reserved', 'away', ...(move.looking ? ['before' as const] : [])]);
</script>

{#snippet actions()}
  {#if planAccess.mayMove}<button type="button" class="plan-btn" data-testid="days-add" onclick={() => addWork.open()}>Add work</button>{/if}
  <PlanSwitch label="How far ahead" options={SPANS} value={hours} onPick={(h) => { hours = h; }} />
{/snippet}

{#snippet detail()}
  {#if picked}{#key picked.key}<WorkDetail row={picked} {now} {manyHosts} plans={backlogStore.host(picked.hostKey)?.plans} {move} onClose={() => planView.pick(null)} />{/key}{/if}
{/snippet}

<PlanFrame title="Next days" sources={projectPlanStore.sources(now)} {actions} back={planView.canGoBack ? { label: 'Back', go: () => planView.back() } : undefined}
  onRefresh={async () => { await Promise.all([projectPlanStore.refresh(), backlogStore.refreshAll()]); }} detail={picked ? detail : undefined}>
  <div class="days">
    <MoveTop {move} />
    {#if planAccess.isRefused}<p class="caution" data-testid="work-may-not">{MAY_NOT_WORK}</p>{/if}
    <WorkHosts />

    <div class="legend"><TimeLegend {kinds} /></div>
    <div class="heads" class:loose={move.looking} aria-hidden="true"><span class="first">Work</span><TimeAxis {axis} /><span>Expected</span></div>

    <WorkLists {parts} {now} {axis} {move} {manyHosts} picked={planView.pieceId} onPick={(id) => planView.pick(id)} />
    {#if unlisted.length > 0}<WorkSources queues={unlisted} {now} unlisted />{/if}
    {#if rows.length > 0}{:else if projectPlanStore.error('backlog')}<p class="caution">The backlog could not be read: {projectPlanStore.error('backlog')}</p>
    {:else if !projectPlanStore.loaded('backlog') && backlogStore.hosts.length === 0}<p class="hint" role="status">Reading the backlog</p>
    {:else if silent.length === 0}
      <section aria-label="Backlog" data-testid="work-empty">
        <p class="hint">The backlog is empty. What you or an agent adds is planned, and listed here with when it is likely to start.</p>
        {#if planAccess.mayMove}<button type="button" class="plan-btn" onclick={() => addWork.open()}>Add work</button>{/if}
      </section>
    {/if}
    {#each old as l (l.hostKey)}<p class="caution" data-testid="line-old">The order and times on {hostInText(l.hostLabel)} are as read {ageText(l.plan.at, now)}.</p>{/each}
    {#each lines as l (l.hostKey)}{@const paused = pausedWords(l.plan, Object.values(backlogStore.host(l.hostKey)?.items ?? {}))}{#if paused}<p class="caution" data-testid="line-paused">{paused}</p>{/if}{/each}
    {#each silent as h (h.hostKey)}
      <p class="caution" data-testid="line-silent">The backlog on {hostInText(h.hostLabel)} {isShown(h) ? 'is shown as last read' : 'is not known'}. {h.why}</p>
    {/each}

    {#if waits.length > 0}
      <section aria-label="Waiting for your answer" data-testid="days-waits">
        <div class="sec"><h3>Waiting for your answer</h3><span>{count(overview!.needsYouTotal)}. Each goes on only after you answer</span></div>
        <AttentionList items={waits} total={overview!.needsYouTotal} {now} {manyHosts} projects={overview!.projects} forUser />
      </section>
    {/if}

    {#if machines.length > 0}
      <section aria-label="Machines" data-testid="days-machines">
        <div class="sec"><h3>Machines</h3><span>Only a reserved start is kept. The others are expected, not promised</span></div>
        {#each listed as m (m.name)}<MachineDays machine={m} {now} {axis} />{/each}
        {#if idle.length > 0 && !showIdle}
          <p class="hint">Nothing planned on {joined(idle.map((m) => m.name))}. <button type="button" class="plan-link" onclick={() => { showIdle = true; }}>Show {idle.length === 1 ? 'it' : 'them'}</button></p>
        {/if}
      </section>
    {/if}

    {#if accounts.length > 0}
      <section aria-label="AI accounts" data-testid="days-accounts">
        <div class="sec"><h3>AI accounts</h3><span>What is left, and when it ends at today's pace</span></div>
        <ul>
          {#each accounts as a (`${a.hostKey} ${a.id}`)}
            <li class="account" data-testid="plan-account">
              <span class="what">{a.name}<small>{accountNote(a, now, namesRepeat(accounts))}</small></span>
              <span class="lane"><TimeLane lane={accountLane(a, axis)} {axis} /></span>
              <span><WhenDone words={accountWhen(a, now)} keepBasis /></span>
            </li>
          {/each}
        </ul>
      </section>
    {/if}

    <details data-testid="days-assumes">
      <summary>What this plan assumes</summary>
      <ul>{#each assumptions(lines, manyLines) as a, i (i)}<li>{a}</li>{/each}</ul>
    </details>

    <MoveUndo {move} />
  </div>
</PlanFrame>

<style>
  /* The page's columns: mark, work, what can be done, time, when. */
  .days { --col-gap: 12px; --acts: 13.5em; --day-cols: 1.7em minmax(12em, 1.2fr) var(--acts) minmax(12em, 1.5fr) 14em; }
  /* Three buttons with room for a finger: their padding and gaps do not grow with the text (WorkRow). */
  :global([data-input-mode='touch']) .days { --acts: calc(8.5em + 76px); }
  h3 { margin: 0; font-size: 1em; font-weight: 650; }
  section { margin: 0 0 18px; }
  .sec { display: flex; flex-wrap: wrap; align-items: baseline; gap: 0 10px; margin: 8px 0 4px; }
  .sec span { font-size: 0.86em; color: var(--text-muted); }
  .hint { margin: 0 0 5px; font-size: 0.86em; color: var(--text-muted); }
  .caution { margin: 0 0 6px; max-width: 78ch; font-size: 0.9em; color: var(--text-muted); overflow-wrap: anywhere; }
  ul { margin: 0; padding: 0; list-style: none; }

  .heads {
    display: grid; grid-template-columns: var(--day-cols); gap: 0 var(--col-gap); align-items: end; position: sticky; top: -14px; z-index: 3;
    padding: 6px 0 4px; border-bottom: 1px solid var(--border-strong); background: var(--surface-base); color: var(--text-muted);
  }
  /* What a move changes has the place at the top. */
  .heads.loose { position: static; }
  .heads span { font-size: 0.82em; line-height: 1.25; }
  .first { grid-column: 1 / 4; }

  .account { display: grid; grid-template-columns: var(--day-cols); gap: 0 var(--col-gap); align-items: center; padding: 4px 0; border-top: 1px solid var(--border); }
  .account > * { min-width: 0; }
  .account .what { grid-column: 1 / 4; overflow-wrap: anywhere; }
  .account small { display: block; font-size: 0.82em; color: var(--text-muted); }

  details { max-width: 78ch; font-size: 0.9em; }
  summary { min-height: 28px; padding: 4px 0; font-weight: 650; cursor: pointer; }
  :global([data-input-mode='touch']) summary { min-height: 44px; padding: 12px 0; }
  details ul { padding-left: 1.2em; list-style: disc; color: var(--text-muted); line-height: 1.5; }

  @container plan-page (max-width: 88em) { .days { --col-gap: 9px; --day-cols: 1.7em minmax(11em, 1.2fr) var(--acts) minmax(7em, 1fr) 12em; } }
  @container plan-page (max-width: 53em) {
    .heads, .legend { display: none; }
    .account { grid-template-columns: minmax(0, 1fr); gap: 3px; padding: 8px 0; }
    .account .what { grid-column: auto; }
  }
</style>
