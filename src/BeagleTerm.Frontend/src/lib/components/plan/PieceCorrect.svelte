<script lang="ts">
  /**
   * What the user corrects about a piece's parts, in its detail: one that does not belong is taken out, or put with other work,
   * and a task is added. What they said stands here for as long as it holds, with the way to take it back.
   */
  import { tick } from 'svelte';
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import { pieceCorrections as store } from '$lib/stores/piece-corrections.svelte';
  import { branchPiece, canTakeOut, correctionWords, hostsTo, isPlaceable, isTask, partName, partsOf, placesFor, stepBack, stepsOut, stepsTo, stepsWithTask, untold, type CorrectStep, type PiecePart } from '$lib/utils/piece-parts';
  import type { PlanPiece, PlanProject } from '$lib/utils/project-plan';

  /** `tasks`: the project's open tasks, where they are read. */
  interface Props { piece: PlanPiece; project: PlanProject; tasks?: Array<{ id: string; title: string }> }
  let { piece, project, tasks = [] }: Props = $props();

  const NEW_BRANCH = 'new';
  const uid = $props.id();
  const at = $derived(`${project.key} ${piece.id}`);
  const parts = $derived(partsOf(piece));
  const addable = $derived(tasks.filter((t) => !piece.tasks.some((x) => x.id === t.id)));
  const fault = $derived(store.faultAt(at));

  let open = $state(false);
  let moving = $state<string | null>(null);
  let to = $state('');
  let branch = $state('');
  let task = $state('');
  let wrong = $state<{ at: 'to' | 'branch'; text: string } | null>(null);
  let root: HTMLElement;
  let first = $state<HTMLButtonElement>();

  async function say(steps: CorrectStep[], words: string) {
    if (store.busy) return;
    if (await store.correct(at, steps, [piece, ...project.pieces].flatMap((x) => x.corrections), words)) { moving = null; task = ''; }
    await tick();
    // What was pressed may be gone after it; the keyboard then stays here.
    if (root?.isConnected && document.activeElement === document.body) first?.focus();
  }
  /** Said on the field it is about. */
  const faulty = (field: 'to' | 'branch') => (wrong?.at === field ? { 'aria-invalid': true, 'aria-describedby': `${uid}-wrong` } : {});
  function startMove(part: PiecePart) {
    moving = moving === part.id ? null : part.id;
    [to, branch, wrong] = ['', '', null];
  }
  function move(e: SubmitEvent, part: PiecePart) {
    e.preventDefault();
    wrong = to === '' ? { at: 'to', text: 'Choose where it belongs.' }
      : to === NEW_BRANCH && !isPlaceable(branch.trim()) ? { at: 'branch', text: 'Give the name of a branch, without spaces.' } : null;
    if (wrong) return;
    const target = to === NEW_BRANCH ? branchPiece(branch.trim()) : to;
    const known = project.pieces.find((x) => x.id === target);
    void say(stepsTo(project, piece, part, target), `${partName(project, part.id)} was put ${known ? `with “${known.title}”` : `on the branch ${branch.trim()}`}.${untold(hostsTo(project, part, known))}`);
  }
  function addTask(e: SubmitEvent) {
    e.preventDefault();
    const chosen = addable.find((t) => t.id === task);
    if (chosen) void say(stepsWithTask(project, piece, chosen), `“${chosen.title}” was added.${untold(piece.onHosts)}`);
  }
  function onkeydown(e: KeyboardEvent) {
    if (e.key !== 'Escape' || e.isComposing || e.defaultPrevented) return;
    e.preventDefault();
    e.stopPropagation();
    if (moving) moving = null;
    else open = false;
    void tick().then(() => { if (document.activeElement === document.body) first?.focus(); });
  }
</script>

{#if piece.corrections.length > 0 || (planAccess.mayManage && parts.length + addable.length > 0)}
  <div class="correct" data-testid="piece-correct" bind:this={root}>
    {#if piece.corrections.length > 0}
      <ul data-testid="piece-said">
        {#each piece.corrections as c (`${c.hostKey} ${c.version}`)}
          {@const words = correctionWords(project, piece, c)}
          <li><span>{words}</span>{#if planAccess.mayManage}<button type="button" class="plan-btn" aria-disabled={store.busy} aria-label={`Take back: ${words}`}
            onclick={() => say([stepBack(project, c)], `${partName(project, c.part)}: what you said was taken back.`)}>Take back</button>{/if}</li>
        {/each}
      </ul>
    {/if}
    {#if planAccess.mayManage && parts.length + addable.length > 0}
      <button type="button" class="plan-btn" aria-expanded={open} data-testid="piece-correct-open" bind:this={first} onclick={() => { open = !open; moving = null; }}>{open ? 'Done correcting' : 'Correct what belongs to it'}</button>
      {#if open}
        <!-- svelte-ignore a11y_no_static_element_interactions (Escape for all of it) -->
        <div class="box" {onkeydown}>
          <ul>
            {#each parts as part (`${part.id} ${part.hosts[0]?.hostKey}`)}
              {@const name = partName(project, part.id)}
              <li data-testid="piece-part">
                <span>{part.kind} {part.name}</span>
                <div class="acts">
                  {#if canTakeOut(piece, part)}<button type="button" class="plan-btn" aria-disabled={store.busy} aria-label={`${name} does not belong here`} onclick={() => say(stepsOut(project, piece, part), `${name} was taken out of “${piece.title}”.${untold(part.hosts)}`)}>Does not belong</button>{/if}
                  <button type="button" class="plan-btn" aria-expanded={moving === part.id} aria-label={`Put elsewhere: ${name}`} onclick={() => startMove(part)}>Put elsewhere</button>
                </div>
                {#if moving === part.id}
                  <form novalidate data-testid="piece-move" onsubmit={(e) => move(e, part)}>
                    <label><span>It belongs to</span>
                      <select bind:value={to} data-testid="piece-move-to" {...faulty('to')}>
                        <option value="">Choose the work</option>
                        {#each placesFor(project, piece, part) as x (x.id)}<option value={x.id}>{x.title}</option>{/each}
                        {#if !isTask(part.id)}<option value={NEW_BRANCH}>A branch that is not listed</option>{/if}
                      </select>
                    </label>
                    {#if to === NEW_BRANCH}<label><span>Name of the branch</span><input type="text" maxlength="250" autocomplete="off" autocapitalize="off" spellcheck="false" bind:value={branch} data-testid="piece-move-branch" {...faulty('branch')} /></label>{/if}
                    {#if wrong}<p class="fault" role="alert" id={`${uid}-wrong`}>{wrong.text}</p>{/if}
                    <div class="acts">
                      <button type="submit" class="plan-btn primary" aria-disabled={store.busy} data-testid="piece-move-save">{store.busy ? 'Moving' : 'Put it there'}</button>
                      <button type="button" class="plan-btn" onclick={() => { moving = null; }}>Cancel</button>
                    </div>
                  </form>
                {/if}
              </li>
            {/each}
          </ul>
          {#if addable.length > 0}
            <form novalidate data-testid="piece-add-task" onsubmit={addTask}>
              <label><span>Add a task</span>
                <select bind:value={task}>
                  <option value="">Choose a task</option>
                  {#each addable as t (t.id)}<option value={t.id}>{t.title}</option>{/each}
                </select>
              </label>
              <div class="acts"><button type="submit" class="plan-btn" aria-disabled={store.busy || task === ''}>Add</button></div>
            </form>
          {/if}
        </div>
      {/if}
    {/if}
    {#if fault}<p class="fault" role="alert" data-testid="piece-correct-fault">{fault}</p>{/if}
  </div>
{/if}

<style>
  .correct { margin-top: 12px; }
  .box { margin-top: 8px; padding: 9px 10px; border: 1px solid var(--border-strong); border-radius: 8px; background: var(--surface-raised); }
  ul { display: grid; gap: 9px; margin: 0 0 9px; padding: 0; list-style: none; }
  .box > ul:last-child { margin-bottom: 0; }
  li { display: flex; flex-wrap: wrap; align-items: center; gap: 6px 10px; min-width: 0; }
  li > span { flex: 1 1 11em; min-width: 0; overflow-wrap: anywhere; }
  .acts { display: flex; flex-wrap: wrap; gap: 8px; }
  form { display: grid; flex: 1 1 100%; gap: 9px; min-width: 0; }
  .box > form { padding-top: 9px; border-top: 1px solid var(--border); }
  label { display: grid; gap: 3px; min-width: 0; }
  label > span { font-size: 0.86em; color: var(--text-muted); }
  input, select { width: 100%; min-width: 0; min-height: 34px; padding: 6px 9px; border: 1px solid var(--border-strong); border-radius: 6px; background: var(--surface-base); color: inherit; font: inherit; }
  p { margin: 0; }
  .fault { margin-top: 5px; color: var(--tx-trouble); overflow-wrap: anywhere; }
  :global([data-input-mode='touch']) :is(input, select) { min-height: 44px; }
</style>
