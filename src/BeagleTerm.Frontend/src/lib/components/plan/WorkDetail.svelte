<script lang="ts">
  /** An item of the backlog in full, beside the page it is on: what keeps it, its plan and the questions in it, and every act. */
  import { count, dayTime, dollars } from '$lib/utils/formats.svelte';
  import { BACKLOG_PRIORITIES, canRetry, type BacklogStart, hasTerminal, leaseText, sourceBadge, worktreeText, type BacklogHostState, type BacklogPriority } from '$lib/utils/backlog';
  import { formatBytes } from '$lib/utils/format-bytes';
  import { moveChoices } from '$lib/utils/plan-days';
  import { capitalized, plural } from '$lib/utils/plan-words';
  import { needsWords, partOf, placeBeside, rowNote, rowWhen, runsWith, usageWords, type WorkRow } from '$lib/utils/work-list';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { planShell } from '$lib/stores/plan-shell';
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import { planView } from '$lib/stores/plan-view.svelte';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import { workActs } from '$lib/stores/work-acts.svelte';
  import { createHostFit } from '$lib/stores/host-fit.svelte';
  import WorkEdit from './WorkEdit.svelte';
  import StartsOn from './StartsOn.svelte';
  import { hostInText, hostLabelOf } from '$lib/utils/host-name';
  import type { WorkMove } from '$lib/stores/work-move.svelte';
  import type { BacklogMove } from '$lib/types/project-plan';
  import { proofStore } from '$lib/stores/proof.svelte';
  import ProofView from '$lib/components/proof/ProofView.svelte';
  import PlanDetail from './PlanDetail.svelte';
  import WhenDone from './WhenDone.svelte';
  import WorkMark from './WorkMark.svelte';
  import WorkRefused from './WorkRefused.svelte';
  import WorkResult from './WorkResult.svelte';

  interface Props { row: WorkRow; now: number; manyHosts: boolean; plans?: BacklogHostState['plans']; move: WorkMove; onClose: () => void;
    /** What was asked is being changed here. Without `onEdit` the page has no way to. */
    editing?: boolean; onEdit?: (on: boolean) => void }
  let { row, now, manyHosts, plans, move, onClose, editing = false, onEdit }: Props = $props();

  const NAMES = { running: 'Running now', ready: 'Ready to run', queued: 'In line', entered: 'Entered', finished: 'Finished', failed: 'Failed' };
  const item = $derived(row.item);
  const part = $derived(partOf(item));
  const planning = $derived(item.planning);
  /** Ended, so what was asked and planned stands beside what came of it. */
  const ended = $derived(part === 'finished' || part === 'failed');
  const plan = $derived(planning?.plan ?? null);
  const origin = $derived(sourceBadge(item));
  const note = $derived(rowNote(row, now, manyHosts, plans));
  const when = $derived(rowWhen(row, now));
  const busy = $derived(workActs.isBusy(row.key));
  const opening = $derived(workActs.isOpening(row.key));
  const may = $derived({ start: planAccess.mayMove, manage: planAccess.mayManage });
  const asked = $derived(planning?.asks ? (plan?.questions ?? []) : []);
  const canPlan = $derived(may.start && (part === 'entered' || (part === 'ready' && !planning?.startAsked)) && !item.unassignedHost && !!planning && !planning.now && !planning.asked && plans?.writer !== false && (planning.why?.code !== 'question' || !!planning.problem));
  const places = $derived(row.planned?.place != null && (part === 'ready' || part === 'queued')
    ? moveChoices(projectPlanStore.lines.find((l) => l.hostKey === row.hostKey)?.plan.items ?? [], row.planned) : []);

  /** An item with no place in the line has an order among its project's others. */
  const beside = $derived.by(() => {
    if (!may.manage || row.planned?.place != null) return null;
    const [up, down] = (['up', 'down'] as const).map((d) => placeBeside(backlogStore.itemsOn(row.hostKey), row, d));
    return up || down ? { up, down } : null;
  });
  /** The page shows what the move does, which this would cover on a narrow one. */
  function moveTo(to: BacklogMove) {
    move.look(row.hostKey, to);
    if (move.isMoving(row.key)) onClose();
  }

  /** Closes this one once `act` is done; the user can have opened another by then. */
  async function thenClose(act: Promise<boolean>) {
    const { id } = item;
    if (await act && planView.pieceId === id) onClose();
  }
  async function setPriority(select: HTMLSelectElement) {
    // Refused: the list shows again what is so.
    if (!await workActs.setPriority(row, select.value as BacklogPriority)) select.value = item.priority;
  }
  // An item names a folder of its host, or was imported there: then it can only run there.
  const isWaiting = $derived(part === 'entered' || part === 'ready' || part === 'queued');
  const canLeave = $derived(may.manage && item.unassignedHost && isWaiting || may.manage && manyHosts && !!planning && (part === 'entered' || part === 'ready') && !item.cwd && !item.source?.sourceId);
  const fit = createHostFit();
  let choosing = $state(false);
  function chooseHost() {
    choosing = !choosing;
    if (choosing) void fit.ask({ project: item.project, agent: item.agent ?? undefined, hostKey: item.unassignedHost ? undefined : row.hostKey });
  }
  const isSuggested = (h: { hostKey: string }) => h.hostKey === fit.suggested;
  const others = $derived(fit.hosts.filter((h) => item.unassignedHost || h.hostKey !== row.hostKey));
  /** Here it stays listed under the same id, so there is something left to look at. */
  const giveTo = (hostKey: string) => (hostKey === row.hostKey ? workActs.rehost(row, hostKey) : thenClose(workActs.rehost(row, hostKey)));

  $effect(() => proofStore.start());
  const proof = $derived(proofStore.of(row.hostKey, item.id));
  const proofActs = $derived(proofStore.acts(row.hostKey, item.id));

  const host = $derived(backlogStore.host(row.hostKey));
  let refusals = $state(0);
  async function setStart(to: BacklogStart) {
    // Refused: the lists show again what is so.
    if (!await workActs.setStart(row, to)) refusals++;
  }
</script>

{#snippet files(list: string[], total: number)}
  <dd><details open={!ended && total <= 8}><summary>{plural(total, 'file', 'files')}</summary>
    <ul class="files">{#each list as f (f)}<li><code>{f}</code></li>{/each}</ul>{#if total > list.length}<small>and {count(total - list.length)} more</small>{/if}</details></dd>
{/snippet}

{#snippet shown()}{#if proof}<ProofView {proof} acts={proofActs} draft={proofStore.draftOf(row.hostKey, item.id)} mayAnswer={may.manage} mayWrite={may.manage} />{/if}{/snippet}

<PlanDetail title={item.title} {onClose} wide={ended}>
  <div data-testid="work-detail" data-item={item.id}>
    <WorkRefused />
    <p class="project">{item.projectName}</p>
    <p class="state"><WorkMark {part} /> <b>{NAMES[part]}</b></p>
    <p data-tone={note.tone}>{part === 'ready' && !planning?.startAsked ? 'Can start now, beside everything else that is ready or running.' : note.text}</p>
    {#if when}<WhenDone words={when} keepBasis />{/if}

    {#if asked.length > 0}
      <div class="ask" data-testid="work-question">
        <h4>{plural(asked.length, 'question', 'questions')} for you</h4>
        <ul>{#each asked as q (q)}<li>{q}</li>{/each}</ul>
        <button type="button" class="plan-btn primary" onclick={() => workActs.answer(row)}>Answer</button>
      </div>
    {/if}

    {#if !ended}{@render shown()}{/if}

    <div class="acts">
      {#if may.start && part === 'ready' && planning && !planning.startAsked}<button type="button" class="plan-btn primary" disabled={busy} onclick={() => workActs.start(row)}>Start now</button>{/if}
      {#if hasTerminal(item)}<button type="button" class="plan-btn" data-testid="work-detail-terminal" disabled={opening} onclick={() => workActs.terminal(row)}>{opening ? 'Opening…' : 'Terminal'}</button>{/if}
      {#if canPlan}<button type="button" class="plan-btn" disabled={busy} onclick={() => workActs.plan(row)}>{plan ? 'Plan again' : 'Plan now'}</button>{/if}
      {#if may.start && planning && part === 'ready'}<button type="button" class="plan-btn" disabled={busy} onclick={() => workActs.hold(row, true)}>Back to entered</button>{/if}
      {#if may.start && (planning ? planning.why?.code === 'held' : part === 'entered' && item.waitingFor === 'held')}<button type="button" class="plan-btn" disabled={busy} onclick={() => workActs.hold(row, false)}>Let it go on</button>{/if}
      {#if may.start && item.canReopen}<button type="button" class="plan-btn primary" data-testid="work-reopen-detail" title="Its agent goes on in the same conversation and folder" disabled={busy} onclick={() => workActs.reopen(row)}>Reopen</button>{/if}
      {#if may.manage && canRetry(item)}<button type="button" class="plan-btn" disabled={busy} onclick={() => workActs.retry(row)}>Try again</button>{/if}
      {#if onEdit && may.manage && isWaiting && !editing}<button type="button" class="plan-btn" data-testid="work-edit" disabled={busy} onclick={() => onEdit(true)}>Edit</button>{/if}
      {#if canLeave}<button type="button" class="plan-btn" aria-expanded={choosing} data-testid="work-other-host" disabled={busy} onclick={chooseHost}>{item.unassignedHost ? 'Choose a host' : 'Run on another host'}</button>{/if}
      {#if may.manage && item.state !== 'starting' && !(item.state === 'running' && planning)}<button type="button" class="plan-btn" data-testid="work-remove" disabled={busy} onclick={() => thenClose(workActs.remove(row))}>Remove</button>{/if}
    </div>
    {#if canLeave && choosing}
      <div class="hosts" id="work-other-hosts" aria-live="polite" data-testid="work-other-hosts">
        {#if fit.loading}<p class="quiet">Asking the hosts how busy they are.</p>
        {:else if fit.error}<p>{fit.error}</p>
        {:else if others.length === 0}<p>No {item.unassignedHost ? '' : 'other '}connected host can say whether it could run this.</p>
        {:else}
          {#if !item.unassignedHost && fit.suggested === row.hostKey}<p class="quiet">{hostLabelOf(row.hostKey)}, where it is now, has the most room.</p>{/if}
          <ul>
            {#each others as h (h.hostKey)}
              <li>
                {#if h.refusal === null}<button type="button" class="plan-btn" class:primary={isSuggested(h)} disabled={busy} data-testid="work-go-to-host" onclick={() => giveTo(h.hostKey)}>{hostLabelOf(h.hostKey)}</button>
                {:else}<b>{hostLabelOf(h.hostKey)}</b>{/if}
                <span>{h.text}{isSuggested(h) ? '. Suggested' : ''}</span>
              </li>
            {/each}
          </ul>
          {#if !item.unassignedHost}<p class="quiet">It is planned again there.</p>{/if}
        {/if}
      </div>
    {/if}
    {#if places.length > 0}
      <div class="acts" role="group" aria-label="Its place in line">
        {#each places as c (c.id)}<button type="button" class="plan-btn" data-testid={`detail-move-${c.id}`} onclick={() => moveTo(c.move)}>{c.label}</button>{/each}
      </div>
    {/if}
    {#if beside}
      <div class="acts" role="group" aria-label={part === 'entered' ? 'Its place among the entered items of its priority' : 'Its place in line among those of its priority'}>
        <button type="button" class="plan-btn" data-testid="work-earlier" disabled={busy || !beside.up} onclick={() => beside.up && workActs.reorder(row, beside.up)}>Move up</button>
        <button type="button" class="plan-btn" data-testid="work-later" disabled={busy || !beside.down} onclick={() => beside.down && workActs.reorder(row, beside.down)}>Move down</button>
      </div>
    {/if}
    {#if item.unclosed}
      <p data-testid="work-unclosed">{capitalized(item.unclosed)}.</p>
      {#if may.manage}<div class="acts"><button type="button" class="plan-btn" data-testid="work-solved" disabled={busy} onclick={() => workActs.settle(row, true)}>Solved</button><button type="button" class="plan-btn" data-testid="work-not-solved" disabled={busy} onclick={() => workActs.settle(row, false)}>Not solved</button></div>{/if}
    {:else if may.manage && planning?.maySettle}
      {#if planning.changesNoFile}<p>{item.state === 'running' ? 'Its agent has stopped. ' : ''}Its plan changes nothing in the repository, so it holds nobody's files.</p>
      {:else}<p>{item.state === 'running' ? 'Its agent has stopped, and its work is not seen on main' : 'Its work is not on main yet'}, so nothing that changes many of the same files can start.</p>{/if}
      <div class="acts">{#if !planning.changesNoFile}<button type="button" class="plan-btn" disabled={busy} onclick={() => workActs.settle(row, true)}>It is on main</button>{/if}<button type="button" class="plan-btn" disabled={busy} onclick={() => workActs.settle(row, false)}>Not solved</button></div>
    {:else if may.manage && item.state === 'running'}
      {#if item.unsolved}<p data-testid="work-unsolved">It ends without solving its task, as was said.{planning?.changesNoFile ? '' : ' Its files are held until its agent has stopped.'}</p>
      {:else}<div class="acts"><button type="button" class="plan-btn" data-testid="work-end-unsolved" disabled={busy} title={`Its task is not marked done. The terminal goes on${planning?.changesNoFile ? '' : ', and its files are held until the agent has stopped'}`} onclick={() => workActs.settle(row, false)}>Ends, not solved</button></div>{/if}
    {/if}

    <div class:sides={ended}>
    <section aria-label={ended ? 'Design' : undefined} data-testid="work-design">
    {#if ended}<h3>Design</h3>{:else if item.lastMessage}<h4>What its agent said last</h4><p class="asked" data-testid="work-last-message">{item.lastMessage}</p>{/if}
    {#if onEdit && editing && may.manage && isWaiting}<WorkEdit {row} {busy} onDone={() => onEdit(false)} />
    {:else if item.prompt}<h4>What was asked</h4><p class="asked">{item.prompt}</p>{/if}
    {#if item.files}
      <h4>Attached files</h4>
      <ul class="files" data-testid="work-files">{#each item.files as f (f.name)}<li>{f.name} <small>{formatBytes(f.bytes)}</small></li>{/each}</ul>
    {/if}
    {#if plan}<h4>Plan</h4><p class="asked">{plan.summary}</p>{/if}
    <dl>
      {#if plan}
        {#if plan.touches.length > 0}<dt>Changes</dt>{@render files(plan.touches, plan.touchesTotal)}{:else if plan.changesNothing}<dt>Changes</dt><dd>Nothing in the repository</dd>{/if}
        {#if plan.reliesOn.length > 0}<dt>Relies on</dt>{@render files(plan.reliesOn, plan.reliesOnTotal)}{/if}
        {#if plan.changedSince.length > 0}<dt>Changed on main since</dt>{@render files(plan.changedSince, plan.changedSinceTotal)}{/if}
        {#if plan.checkedAt !== null}<dt>Checked</dt><dd>{plan.commit ? 'against main, ' : ''}{dayTime(plan.checkedAt, now)}</dd>{/if}
        {#if plan.refactorFirst}<dt>Refactored first</dt><dd>{plan.refactorFirst.serves.length > 0 ? plan.refactorFirst.what : `Nothing. ${plan.refactorFirst.what}`}</dd>{/if}
        {#if plan.testedBy}<dt>Tested by</dt><dd>{plan.testedBy}</dd>{/if}
        {#if needsWords(plan.needs)}<dt>Needs</dt><dd>{needsWords(plan.needs)}</dd>{/if}
      {/if}
      {#each planning?.answers ?? [] as a (a.question)}<dt>You answered</dt><dd>{a.question}<br /><b>{a.answer}</b></dd>{/each}
      <dt>Runs with</dt>
      <dd>
        {#if may.manage && isWaiting && host?.takesUnassigned}
          {#key refusals}<div class="starts"><StartsOn value={{ agent: item.agent, model: item.model, effort: item.effort }} takes={host.agents ?? []} canBeOpen disabled={busy} onchange={setStart} testId="work" /></div>{/key}
        {:else}{runsWith(item)}{/if}
        {#if !item.unassignedHost}{manyHosts ? ` on ${hostInText(row.hostLabel)}` : ''}{/if}
      </dd>
      {#if item.unassignedHost}<dt>Host</dt><dd data-testid="work-host">Unassigned</dd>{/if}
      {#if item.permissionsText}<dt>Permissions</dt><dd data-testid="work-permissions">{capitalized(item.permissionsText)}</dd>{/if}
      <dt>Priority</dt>
      <dd>
        {#if may.manage && isWaiting}
          <select class="plan-btn" aria-label="Priority" data-testid="work-priority" value={item.priority} disabled={busy} onchange={(e) => setPriority(e.currentTarget)}>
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
    </section>
    {#if ended}<section aria-label="Result"><h3>Result</h3><WorkResult {row} {now} proof={proof ? shown : undefined} /></section>{/if}
    </div>
  </div>
</PlanDetail>

<style>
  p { margin: 0 0 8px; line-height: 1.45; overflow-wrap: anywhere; }
  h4 { margin: 16px 0 4px; font-size: 1em; font-weight: 650; }
  h3 { margin: 0; padding-bottom: 4px; border-bottom: 1px solid var(--border-strong); font-size: 1.05em; font-weight: 650; }
  .sides { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(26em, 100%), 1fr)); gap: 20px 28px; margin-top: 16px; }
  .sides > section { min-width: 0; }
  summary { cursor: pointer; }
  .project { color: var(--text-muted); }
  .state { display: flex; align-items: center; gap: 8px; margin: 0; }
  .asked { white-space: pre-wrap; }
  .acts { display: flex; flex-wrap: wrap; gap: 6px; margin: 10px 0; }
  .hosts { margin: 10px 0; }
  .hosts ul { display: grid; gap: 8px; margin: 0 0 8px; padding: 0; list-style: none; }
  .hosts li { display: grid; gap: 3px; justify-items: start; }
  .hosts span { color: var(--text-muted); font-size: 0.86em; }
  .ask { display: grid; gap: 10px; margin: 10px 0; padding: 10px 12px; border: 1px solid var(--plan-need); border-radius: 8px; }
  .ask h4 { margin: 0; }
  .ask ul { display: grid; gap: 6px; margin: 0; padding-left: 1.2em; overflow-wrap: anywhere; }
  .quiet, small { color: var(--text-muted); font-size: 0.86em; }
  dl { display: grid; grid-template-columns: 8.5em minmax(0, 1fr); gap: 6px 12px; margin: 16px 0 0; }
  dt { color: var(--text-muted); }
  dd { min-width: 0; margin: 0; overflow-wrap: anywhere; }
  .starts { display: grid; gap: 6px; }
  .files { margin: 0; padding: 0; list-style: none; }
  code { font-family: var(--font-mono); font-size: 0.9em; }
</style>
