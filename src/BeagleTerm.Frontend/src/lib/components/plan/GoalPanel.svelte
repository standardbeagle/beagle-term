<script lang="ts">
  /**
   * A goal beside the page it was opened on: its day, how far it is, its open pieces, and what can be changed of it. Without a
   * goal it is the form for a new one.
   */
  import { onMount, tick } from 'svelte';
  import { full } from '$lib/utils/formats.svelte';
  import { dayText, goalPick, goalRisk, goalWhen, isOpen, progressWords, goalProgress, type GoalGroup, type PieceOf, type PlanGoal } from '$lib/utils/plan-goals';
  import { uncapitalized } from '$lib/utils/plan-words';
  import { ageText, finishWords } from '$lib/utils/project-plan';
  import { MAY_NOT_GOALS, planAccess } from '$lib/stores/plan-access.svelte';
  import { planView } from '$lib/stores/plan-view.svelte';
  import { NEW_GOAL, projectGoalsStore } from '$lib/stores/project-goals.svelte';
  import type { Goal } from '$lib/types/project-goals';
  import GoalForm from './GoalForm.svelte';
  import PlanDetail from './PlanDetail.svelte';
  import WhenDone from './WhenDone.svelte';

  interface Props { group: GoalGroup | null; now: number; onPiece: (p: PieceOf) => void; onClose: () => void }
  let { group, now, onPiece, onClose }: Props = $props();

  /** Before this a time is not known (`changedAt`). */
  const KNOWN_FROM = 86_400_000;
  const goal = $derived(group?.goal ?? null);
  const progress = $derived(group ? goalProgress(group, projectGoalsStore.whole) : null);
  const risk = $derived(group ? goalRisk(group, now) : null);
  const fault = $derived(projectGoalsStore.faultAt(goal?.goal.id ?? NEW_GOAL));
  const busy = $derived(projectGoalsStore.busy !== null);

  let editing = $state<'title' | 'day' | null>(null);
  /** The goal as it was when the form opened. A change made elsewhere since is refused and said, not written over. */
  let read = $state.raw<PlanGoal | null>(null);
  function open(form: 'title' | 'day') { read = goal; editing = form; }
  let replaced = $state.raw<Goal[]>([]);
  const buttons: Partial<Record<'title' | 'day', HTMLButtonElement>> = $state({});

  // Null: a new one, or no host could say; nothing is claimed then.
  onMount(() => {
    let gone = false;
    if (goal) void projectGoalsStore.replaced(goal.goal).then((r) => { if (!gone && r) replaced = r; });
    return () => { gone = true; };
  });

  async function make(title: string, dueOn: string | null) {
    const id = await projectGoalsStore.create(title, dueOn);
    if (id) planView.pick(goalPick(id));
  }
  async function stop() {
    const was = editing;
    editing = null;
    await tick();
    if (was) buttons[was]?.focus();
  }
  async function save(title: string, dueOn: string | null) {
    if (!read) return;
    if (await (editing === 'title' ? projectGoalsStore.rename(read, title) : projectGoalsStore.setDay(read, dueOn))) { await stop(); return; }
    const told = projectGoalsStore.toldAt(read.goal.id);
    // Now from the host that has it, which may be another one.
    if (told) read = { ...(goal ?? read), goal: told };
  }
  async function remove() {
    if (goal && (await projectGoalsStore.remove(goal))) onClose();
  }
  const versionWords = (g: Goal) => [`“${g.title}”`, dayText(g.dueOn, now) ?? 'no day', g.deleted ? 'deleted' : g.state === 'done' ? 'done' : null].filter(Boolean).join(', ');
</script>

{#if !group || !goal || !progress}
  <PlanDetail title="Set a goal" {onClose}>
    <p>Name what you are working towards, for example a release or a deadline.</p>
    {#if fault}<p class="fault" role="alert" data-testid="goal-fault">{fault}</p>{/if}
    <GoalForm asks="both" save="Set the goal" {busy} {now} onSave={make} onCancel={onClose} />
  </PlanDetail>
{:else}
  {@const day = dayText(goal.goal.dueOn, now)}
  <PlanDetail title={goal.goal.title} {onClose}>
    <p data-testid="goal-day-text">{day ?? 'No day set'}{isOpen(goal) ? '' : ', done'}{#if risk},{' '}<b data-tone="trouble">{uncapitalized(risk)}</b>{/if}</p>
    {#if fault}<p class="fault" role="alert" data-testid="goal-fault">{fault}</p>{/if}
    {#if !planAccess.mayManage}<p class="quiet">{MAY_NOT_GOALS}</p>
    {:else if editing}
      {#key editing}<GoalForm asks={editing} title={goal.goal.title} dueOn={goal.goal.dueOn ?? null} save="Save" {busy} {now} onSave={save} onCancel={stop} />{/key}
    {:else}
      <div class="acts">
        <button type="button" class="plan-btn" bind:this={buttons.title} data-testid="goal-rename" onclick={() => open('title')}>Rename</button>
        <button type="button" class="plan-btn" bind:this={buttons.day} data-testid="goal-set-day" onclick={() => open('day')}>{day ? 'Change the day' : 'Set a day'}</button>
        <button type="button" class="plan-btn" aria-disabled={busy} data-testid="goal-done" onclick={() => projectGoalsStore.setDone(goal, isOpen(goal))}>{isOpen(goal) ? 'Done' : 'Open again'}</button>
        <button type="button" class="plan-btn" aria-disabled={busy} data-testid="goal-delete" onclick={remove}>Delete</button>
      </div>
      <p class="quiet">Deleting a goal stops no work. Its pieces are then under no goal.</p>
    {/if}

    <h4>How far it is</h4>
    <p>{progressWords(progress)}.</p>
    {#if group.open.length > 0}<WhenDone words={goalWhen(group, progress, now)} keepBasis />{/if}

    {#if group.open.length > 0}
      <h4>Open pieces of work</h4>
      <ul data-testid="goal-pieces">
        {#each group.open as p (`${p.project.key} ${p.piece.id}`)}
          <li><button type="button" class="plan-row" onclick={() => onPiece(p)}>{p.piece.title}<small>{p.project.name}. {finishWords(p.piece, now).main}</small></button></li>
        {/each}
      </ul>
    {/if}

    {#if replaced.length > 0}
      <h4>Replaced by a change on another computer</h4>
      <ul data-testid="goal-replaced">
        {#each replaced as g, i (i)}
          <li>{versionWords(g)}{#if g.changedAt >= KNOWN_FROM}<small>Changed <time datetime={new Date(g.changedAt).toISOString()} title={full(g.changedAt)}>{ageText(g.changedAt, now)}</time></small>{/if}</li>
        {/each}
      </ul>
    {/if}
  </PlanDetail>
{/if}

<style>
  h4 { margin: 16px 0 5px; padding-top: 10px; border-top: 1px solid var(--border); font-size: 1em; font-weight: 650; }
  p { margin: 0 0 6px; overflow-wrap: anywhere; }
  .quiet { margin-top: 6px; font-size: 0.88em; color: var(--text-muted); }
  .fault { color: var(--tx-trouble); }
  .acts { display: flex; flex-wrap: wrap; gap: 8px; }
  ul { display: grid; gap: 5px; margin: 0; padding: 0; list-style: none; }
  li { min-width: 0; overflow-wrap: anywhere; }
  small { display: block; font-size: 0.86em; color: var(--text-muted); }
</style>
