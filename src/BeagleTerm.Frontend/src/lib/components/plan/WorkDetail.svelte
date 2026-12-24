<script lang="ts">
  /** An item of the backlog in full, beside the page it is on: what keeps it, its plan and the questions in it, and every act. */
  import { count, dollars, time } from '$lib/utils/formats.svelte';
  import { BACKLOG_PRIORITIES, canRetry, hasTerminal, leaseText, sourceBadge, worktreeText, type BacklogHostState, type BacklogPriority } from '$lib/utils/backlog';
  import { moveChoices } from '$lib/utils/plan-days';
  import { capitalized } from '$lib/utils/plan-words';
  import { agentName, needsWords, partOf, rowNote, rowWhen, usageWords, type WorkRow } from '$lib/utils/work-list';
  import { planShell } from '$lib/stores/plan-shell';
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import { workActs } from '$lib/stores/work-acts.svelte';
  import { createHostFit } from '$lib/stores/host-fit.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import type { WorkMove } from '$lib/stores/work-move.svelte';
  import PlanDetail from './PlanDetail.svelte';
  import WhenDone from './WhenDone.svelte';
  import WorkMark from './WorkMark.svelte';

  interface Props { row: WorkRow; now: number; manyHosts: boolean; plans?: BacklogHostState['plans']; move: WorkMove; onClose: () => void }
  let { row, now, manyHosts, plans, move, onClose }: Props = $props();

  const NAMES = { running: 'Running now', ready: 'Ready to run', queued: 'In line', entered: 'Entered', finished: 'Finished', failed: 'Failed' };
  const item = $derived(row.item);
  const part = $derived(partOf(item));
  const planning = $derived(item.planning);
  const plan = $derived(planning?.plan ?? null);
  const origin = $derived(sourceBadge(item));
  const note = $derived(rowNote(row, now, manyHosts, plans));
  const when = $derived(rowWhen(row, now));
  const busy = $derived(workActs.isBusy(row.key));
  const may = $derived({ start: planAccess.mayMove, manage: planAccess.mayManage });
  const asked = $derived(planning?.why?.code === 'question' ? (plan?.questions ?? []) : []);
  const canPlan = $derived(may.start && part === 'entered' && !!planning && !planning.now && !planning.asked && plans?.writer !== false && planning.why?.code !== 'question');
  const places = $derived(row.planned?.place != null && (part === 'ready' || part === 'queued')
    ? moveChoices(projectPlanStore.lines.find((l) => l.hostKey === row.hostKey)?.plan.items ?? [], row.planned) : []);

  let answers = $state<Record<string, string>>({});
  const answered = $derived(asked.length > 0 && asked.every((q) => answers[q]?.trim()));
  async function answer(e: SubmitEvent) {
    e.preventDefault();
    if (answered && await workActs.answer(row, asked.map((question) => ({ question, answer: answers[question].trim() })))) answers = {};
  }
  // An item names a folder of its host, or was imported there: then it can only run there.
  const canLeave = $derived(may.manage && manyHosts && !!planning && (part === 'entered' || part === 'ready') && !item.cwd && !item.source?.sourceId);
  const fit = createHostFit();
  let choosing = $state(false);
  function chooseHost() {
    choosing = !choosing;
    if (choosing) void fit.ask({ project: item.project, agent: item.agent, hostKey: row.hostKey });
  }
  const others = $derived(fit.hosts.filter((h) => h.hostKey !== row.hostKey));
  async function goTo(hostKey: string) { if (await workActs.rehost(row, hostKey)) onClose(); }
  async function remove() { if (await workActs.remove(row)) onClose(); }
</script>

{#snippet files(list: string[], total: number)}
  <dd><ul class="files">{#each list as f (f)}<li><code>{f}</code></li>{/each}</ul>{#if total > list.length}<small>and {count(total - list.length)} more</small>{/if}</dd>
{/snippet}

<PlanDetail title={item.title} {onClose}>
  <div data-testid="work-detail" data-item={item.id}>
    <p class="project">{item.projectName}</p>
    <p class="state"><WorkMark {part} /> <b>{NAMES[part]}</b></p>
    <p data-tone={note.tone}>{part === 'ready' && !planning?.startAsked ? 'Can start now, beside everything else that is ready or running.' : note.text}</p>
    {#if when}<WhenDone words={when} />{/if}

    {#if asked.length > 0}
      <form class="ask" onsubmit={answer} data-testid="work-answer-form">
        {#each asked as q (q)}
          <label><span>{q}</span><textarea rows="2" maxlength="2000" readonly={!may.start} value={answers[q] ?? ''} oninput={(e) => { answers = { ...answers, [q]: e.currentTarget.value }; }}></textarea></label>
        {/each}
        {#if may.start}<button type="submit" class="plan-btn primary" disabled={!answered || busy}>{busy ? 'Sending' : 'Send'}</button>
        {:else}<p class="quiet">This device may not start agents, so it cannot answer for one.</p>{/if}
      </form>
    {/if}

    <div class="acts">
      {#if may.start && part === 'ready' && planning && !planning.startAsked}<button type="button" class="plan-btn primary" disabled={busy} onclick={() => workActs.start(row)}>Start now</button>{/if}
      {#if hasTerminal(item)}<button type="button" class="plan-btn" onclick={() => workActs.terminal(row)}>Terminal</button>{/if}
      {#if canPlan}<button type="button" class="plan-btn" disabled={busy} onclick={() => workActs.plan(row)}>{plan ? 'Plan again' : 'Plan now'}</button>{/if}
      {#if may.start && planning && part === 'ready'}<button type="button" class="plan-btn" disabled={busy} onclick={() => workActs.hold(row, true)}>Back to entered</button>{/if}
      {#if may.start && planning?.why?.code === 'held'}<button type="button" class="plan-btn" disabled={busy} onclick={() => workActs.hold(row, false)}>Let it go on</button>{/if}
      {#if may.manage && canRetry(item)}<button type="button" class="plan-btn" disabled={busy} onclick={() => workActs.retry(row)}>Try again</button>{/if}
      {#if canLeave}<button type="button" class="plan-btn" aria-expanded={choosing} data-testid="work-other-host" disabled={busy} onclick={chooseHost}>Run on another host</button>{/if}
      {#if may.manage && item.state !== 'starting' && !(item.state === 'running' && planning)}<button type="button" class="plan-btn" data-testid="work-remove" disabled={busy} onclick={remove}>Remove</button>{/if}
    </div>
    {#if canLeave && choosing}
      <div class="hosts" id="work-other-hosts" aria-live="polite" data-testid="work-other-hosts">
        {#if fit.loading}<p class="quiet">Asking the hosts how busy they are.</p>
        {:else if fit.error}<p>{fit.error}</p>
        {:else if others.length === 0}<p>No other connected host can say whether it could run this.</p>
        {:else}
          {#if fit.suggested === row.hostKey}<p class="quiet">{hostLabelOf(row.hostKey)}, where it is now, has the most room.</p>{/if}
          <ul>
            {#each others as h (h.hostKey)}
              <li>
                {#if h.refusal === null}<button type="button" class="plan-btn" class:primary={h.hostKey === fit.suggested} disabled={busy} data-testid="work-go-to-host" onclick={() => goTo(h.hostKey)}>{hostLabelOf(h.hostKey)}</button>
                {:else}<b>{hostLabelOf(h.hostKey)}</b>{/if}
                <span>{h.text}{h.hostKey === fit.suggested ? '. Suggested' : ''}</span>
              </li>
            {/each}
          </ul>
          <p class="quiet">It is planned again there.</p>
        {/if}
      </div>
    {/if}
    {#if places.length > 0}
      <div class="acts" role="group" aria-label="Its place in line">
        {#each places as c (c.id)}<button type="button" class="plan-btn" onclick={() => move.look(row.hostKey, c.move)}>{c.label}</button>{/each}
      </div>
    {/if}
    {#if may.manage && planning?.landing === 'waiting'}
      <p>Its work is not on main yet, so nothing that changes the same files can start.</p>
      <div class="acts"><button type="button" class="plan-btn" disabled={busy} onclick={() => workActs.settle(row, true)}>It is on main</button><button type="button" class="plan-btn" disabled={busy} onclick={() => workActs.settle(row, false)}>Given up</button></div>
    {/if}

    {#if item.prompt}<h4>What was asked</h4><p class="asked">{item.prompt}</p>{/if}
    {#if plan}<h4>Plan</h4><p class="asked">{plan.summary}</p>{/if}
    <dl>
      {#if plan}
        {#if plan.touches.length > 0}<dt>Changes</dt>{@render files(plan.touches, plan.touchesTotal)}{/if}
        {#if plan.reliesOn.length > 0}<dt>Relies on</dt>{@render files(plan.reliesOn, plan.reliesOnTotal)}{/if}
        {#if plan.changedSince.length > 0}<dt>Changed on main since</dt>{@render files(plan.changedSince, plan.changedSinceTotal)}{/if}
        {#if plan.checkedAt !== null}<dt>Checked</dt><dd>{plan.commit ? 'against main ' : ''}at {time(plan.checkedAt)}</dd>{/if}
        {#if plan.testedBy}<dt>Tested by</dt><dd>{plan.testedBy}</dd>{/if}
        {#if needsWords(plan.needs)}<dt>Needs</dt><dd>{needsWords(plan.needs)}</dd>{/if}
      {/if}
      {#each planning?.answers ?? [] as a (a.question)}<dt>You answered</dt><dd>{a.question}<br /><b>{a.answer}</b></dd>{/each}
      <dt>Runs with</dt>
      <dd>{agentName(item.agent)}{manyHosts ? ` on ${row.hostLabel === 'This computer' ? 'this computer' : row.hostLabel}` : ''}</dd>
      <dt>Priority</dt>
      <dd>
        {#if may.manage && (part === 'entered' || part === 'ready' || part === 'queued')}
          <select class="plan-btn" aria-label="Priority" data-testid="work-priority" value={item.priority} disabled={busy} onchange={(e) => workActs.setPriority(row, e.currentTarget.value as BacklogPriority)}>
            {#each BACKLOG_PRIORITIES as p (p)}<option value={p}>{capitalized(p)}</option>{/each}
          </select>
        {:else}{capitalized(item.priority)}{/if}
      </dd>
      {#if origin}<dt>Came from</dt><dd>{#if origin.url}<button type="button" class="plan-link" onclick={() => planShell.openWebPage(origin.url!)}>{origin.text}</button>{:else}{origin.text}{/if}</dd>{/if}
      {#if leaseText(item)}<dt>Its lease</dt><dd>{leaseText(item)}</dd>{/if}
      {#if worktreeText(item)}<dt>Folder</dt><dd>{worktreeText(item)}</dd>{/if}
      {#if item.attempts > 1}<dt>Started</dt><dd>{count(item.attempts)} times</dd>{/if}
      {#if planning?.used}<dt>Planning used</dt><dd>{usageWords(planning.used, count, dollars)}</dd>{/if}
    </dl>
  </div>
</PlanDetail>

<style>
  p { margin: 0 0 8px; line-height: 1.45; overflow-wrap: anywhere; }
  h4 { margin: 16px 0 4px; font-size: 1em; font-weight: 650; }
  .project { color: var(--text-muted); }
  .state { display: flex; align-items: center; gap: 8px; margin: 0; }
  .asked { white-space: pre-wrap; }
  .acts { display: flex; flex-wrap: wrap; gap: 6px; margin: 10px 0; }
  .hosts { margin: 10px 0; }
  .hosts ul { display: grid; gap: 8px; margin: 0 0 8px; padding: 0; list-style: none; }
  .hosts li { display: grid; gap: 3px; justify-items: start; }
  .hosts span { color: var(--text-muted); font-size: 0.86em; }
  .ask { display: grid; gap: 10px; margin: 10px 0; padding: 10px 12px; border: 1px solid var(--plan-need); border-radius: 8px; }
  .ask label { display: grid; gap: 4px; }
  .ask .plan-btn { justify-self: start; }
  textarea { width: 100%; padding: 6px 9px; border: 1px solid var(--border-strong); border-radius: 6px; background: var(--surface-base); color: inherit; font: inherit; resize: vertical; }
  .quiet, small { color: var(--text-muted); font-size: 0.86em; }
  dl { display: grid; grid-template-columns: 8.5em minmax(0, 1fr); gap: 6px 12px; margin: 16px 0 0; }
  dt { color: var(--text-muted); }
  dd { min-width: 0; margin: 0; overflow-wrap: anywhere; }
  .files { margin: 0; padding: 0; list-style: none; }
  code { font-family: var(--font-mono); font-size: 0.9em; }
</style>
