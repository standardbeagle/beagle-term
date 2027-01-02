<script lang="ts">
  /** What a project has besides its pieces: pull requests, runs, checks, issues, tasks, who is here, and what is finished. */
  import { count } from '$lib/utils/formats.svelte';
  import {
    agentCounts, agentTimes, checksHere, issueWords, mergedWords, missingSource, pullRequestWords, readNote, runsOf, runWords, standsStill, taskWords, terminalsHere, usualWords, type ProjectWork, type Say
  } from '$lib/utils/plan-project';
  import type { PlanPiece, PlanProject } from '$lib/utils/project-plan';
  import type { ProjectView } from '$lib/types/project-summary';
  import { planShell } from '$lib/stores/plan-shell';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import { projectSummaryStore } from '$lib/stores/project-summary.svelte';
  import PlanList from './PlanList.svelte';

  interface Props {
    name: string;
    /** Null: no host lists it as a project, only its terminals are known. */
    project: PlanProject | null;
    work: ProjectWork | null;
    view: ProjectView | null;
    pieces: PlanPiece[];
    now: number;
    manyHosts: boolean;
    /** Which of them, by their section. */
    show: readonly string[];
    /** The processes that the page shows already as tasks. */
    shownAsTasks?: ReadonlySet<string>;
  }
  let { name, project, work, view, pieces, now, manyHosts, show, shownAsTasks }: Props = $props();

  const github = $derived(work?.github ?? null);
  const tasks = $derived(work?.tasks ?? null);
  // The overview knows sooner whether a source is there at all.
  const noGitHub = $derived(missingSource(github ?? project?.github ?? null, 'GitHub', now));
  const noTasks = $derived(missingSource(tasks ?? project?.tasks ?? null, 'The task tracker', now));
  const reading = 'This is being read.';
  const here = $derived(terminalsHere(view, pieces, now, manyHosts));
  const others = $derived(here.filter((t) => !shownAsTasks?.has(t.processId)));
  const summarized = $derived((view?.terminals.length ?? 0) > 0);
  /** The pieces know their terminals but not what each has done. */
  const agentsNote = $derived(summarized ? agentCounts(view!.counts) : here.length === 0 ? null
    : projectSummaryStore.loaded || projectSummaryStore.error ? 'How many work, and for how long, is not known now.' : 'How many work, and for how long, is being read.');
  const timesOf = (processId: string) => { const t = view?.terminals.find((x) => x.processId === processId); return t?.agent ? agentTimes(t, now) : null; };
  const runs = $derived(runsOf(projectPlanStore.machines, name, new Set(here.map((t) => t.processId))));
  const trends = $derived(checksHere(view?.checks.trends ?? [], manyHosts));
  /** By name: a test that fails now and then on two hosts is one test. */
  const flaky = $derived([...new Set((view?.checks.flaky ?? []).map((f) => f.name))]);

  let refused = $state<{ at: string; why: string } | null>(null);
  async function go(at: string, what: Promise<string | null>) {
    const why = await what;
    refused = why ? { at, why } : null;
  }
</script>

{#snippet said(at: string)}{#if refused?.at === at}<span class="refused" role="alert">{refused.why}</span>{/if}{/snippet}
{#snippet words(list: Say[])}<small>{#each list as s, i (i)}{i > 0 ? ', ' : ''}<span data-tone={s.tone}>{s.text}</span>{/each}</small>{/snippet}
{#snippet page(at: string, text: string, url: string | null)}
  {#if url}<button type="button" class="plan-link" onclick={() => go(at, planShell.openWebPage(url))}>{text}</button>{:else}{text}{/if}{@render said(at)}
{/snippet}

<div class="lists">
  {#if show.includes('project-pull-requests')}
    <PlanList title="Pull requests" testId="project-pull-requests" items={github?.pullRequests ?? []} total={github?.pullRequestsTotal} atLeast={github?.partial} keyOf={(p) => p.number}
      note={github && readNote(github, now)} none={noGitHub ?? (github ? 'No pull request is open.' : reading)}>
      {#snippet row(p)}{@render page(`pr ${p.number}`, `#${p.number} ${p.title}`, p.url)}{@render words(pullRequestWords(p, now, standsStill(p.number, pieces)))}{/snippet}
    </PlanList>
  {/if}
  {#if show.includes('project-runs')}
    <PlanList title="Running now, and in line" testId="project-runs" items={runs} keyOf={(r) => `${r.machine} ${r.run.id}`}
      none={projectPlanStore.loaded('machines') ? 'No build or test run of this project that a machine tells of.' : (projectPlanStore.error('machines') ?? reading)}>
      {#snippet row(r)}{r.run.label}<small>{runWords(r, now)}</small>{/snippet}
    </PlanList>
  {/if}
  {#if show.includes('project-checks')}
    <PlanList title="Builds and tests" testId="project-checks" items={trends} keyOf={(t) => t.id} most={4} none="No runs seen yet."
      note={trends.length > 0 ? 'Each bar is one run. Taller is longer, the newest is at the right, orange found problems.' : null}>
      {#snippet row(t)}
        <div class="trend">
          <span class="tn">{t.name}</span>
          <span class="bars" role="img" aria-label={t.label}>{#each t.bars as b, i (i)}<i data-state={b.state} style:height="{b.height}%"></i>{/each}</span>
        </div>
        <small>{t.text}{#if t.last}. <span data-tone={t.last.tone}>{t.last.text}</span>{/if}{t.direction ? `, ${t.direction}` : ''}</small>
      {/snippet}
    </PlanList>
  {/if}
  {#if show.includes('project-terminals') && others.length > 0 || show.includes('project-terminals') && !shownAsTasks?.size}
    <PlanList title="Agents and terminals here" testId="project-terminals" items={others} keyOf={(t) => t.processId} none="No agent is working here." note={agentsNote}>
      {#snippet row(t)}
        {@const times = timesOf(t.processId)}
        <button type="button" class="plan-link" aria-label={`Show the terminal ${t.name}`} data-process-id={t.processId} onclick={() => go(t.processId, planShell.openTerminal(t.processId))}>{t.name}</button>
        <span class="state" data-tone={t.state.tone}>{t.state.text}</span>{@render said(t.processId)}
        {#if t.what}<small>{t.what}</small>{/if}
        {#if times}<small data-testid="agent-times">{times}</small>{/if}
      {/snippet}
    </PlanList>
  {/if}
  {#if show.includes('project-issues')}
    <PlanList title="Issues" testId="project-issues" items={github?.issues ?? []} total={github?.issuesTotal} atLeast={github?.partial} keyOf={(i) => i.number}
      note={github && readNote(github, now)} none={noGitHub ?? (github ? 'No issue is open.' : reading)}>
      {#snippet row(i)}{@render page(`issue ${i.number}`, `#${i.number} ${i.title}`, i.url)}{@render words([issueWords(i, pieces, now)])}{/snippet}
    </PlanList>
  {/if}
  {#if show.includes('project-tasks')}
    <PlanList title="Tasks in the tracker" testId="project-tasks" items={tasks?.tasks ?? []} total={tasks?.total ?? 0} atLeast={tasks?.more} keyOf={(t) => t.id}
      note={tasks && readNote(tasks, now)} none={noTasks ?? (tasks ? 'No task is open.' : reading)}>
      {#snippet row(t)}{t.title}{@render words([taskWords(t, pieces)])}{/snippet}
    </PlanList>
  {/if}
  {#if show.includes('project-merged')}
    <PlanList title="Finished lately" testId="project-merged" items={github?.merged ?? []} keyOf={(m) => m.number} most={4}
      note={work?.usual ? usualWords(work.usual) : null} none={noGitHub ?? (github ? 'No merged pull request is known.' : reading)}>
      {#snippet row(m)}{m.title}<small>{mergedWords(m, now)}</small>{/snippet}
    </PlanList>
  {/if}
</div>
{#if flaky.length > 0 && show.includes('project-checks')}
  <p class="flaky">{count(flaky.length)} {flaky.length === 1 ? 'test fails' : 'tests fail'} now and then: {flaky.slice(0, 3).join(', ')}{flaky.length > 3 ? ' and more' : ''}.</p>
{/if}

<style>
  .lists { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(24em, 100%), 1fr)); gap: 22px 32px; }
  .state { margin-left: 8px; font-size: 0.88em; }
  .refused { display: block; font-size: 0.88em; color: var(--tx-trouble); }
  .trend { display: grid; grid-template-columns: minmax(0, 1fr) auto; gap: 12px; align-items: end; }
  .bars { display: inline-flex; align-items: flex-end; gap: 2px; height: 1.7em; }
  .bars i { width: 5px; background: var(--plan-work); border-radius: 1px 1px 0 0; }
  .bars i[data-state='failed'] { background: var(--plan-trouble); }
  .bars i[data-state='cancelled'], .bars i[data-state='cut-off'] { background: var(--text-subtle); }
  .bars i[data-state='running'] { background: none; border: 1px solid var(--plan-work); border-bottom: 0; }
  .flaky { margin: 14px 0 0; font-size: 0.88em; color: var(--text-muted); overflow-wrap: anywhere; }
</style>
