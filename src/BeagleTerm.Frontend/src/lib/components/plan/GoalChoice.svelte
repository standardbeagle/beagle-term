<script lang="ts">
  /** The open goals as a list to type into, the last one a new goal. Arrow keys go through it, Escape puts it away. */
  import { onMount } from 'svelte';
  import { minuteClock } from '$lib/stores/activity-clock.svelte';
  import { dayText, goalsMatching, type PlanGoal } from '$lib/utils/plan-goals';
  import GoalForm from './GoalForm.svelte';

  interface Props {
    goals: PlanGoal[];
    /** The goal it is under now. */
    current: string | null;
    busy: boolean;
    onPut: (goalId: string) => void;
    onNew: (title: string, dueOn: string | null) => void;
    onCancel: () => void;
  }
  let { goals, current, busy, onPut, onNew, onCancel }: Props = $props();

  let typed = $state('');
  let making = $state(false);
  let field = $state<HTMLInputElement>();
  let root: HTMLDivElement;
  const found = $derived(goalsMatching(goals, typed));

  onMount(() => field?.focus());

  function onkeydown(e: KeyboardEvent) {
    if (e.isComposing || e.defaultPrevented) return;
    if (e.key === 'Escape') {
      e.preventDefault();
      e.stopPropagation();
      onCancel();
    } else if ((e.key === 'ArrowDown' || e.key === 'ArrowUp') && !making) {
      const stops = [field!, ...root.querySelectorAll<HTMLElement>('li button')];
      const at = stops.indexOf(document.activeElement as HTMLInputElement);
      if (at < 0) return;
      e.preventDefault();
      stops[Math.min(stops.length - 1, Math.max(0, at + (e.key === 'ArrowDown' ? 1 : -1)))].focus();
    } else if (e.key === 'Enter' && e.target === field) {
      // One that was looked for by name; an empty field chooses nothing.
      e.preventDefault();
      if (!typed.trim() || busy) return;
      if (found.length > 0) put(found[0].goal.id);
      else making = true;
    }
  }
  function put(id: string) {
    if (busy) return;
    if (id === current) onCancel();
    else onPut(id);
  }
</script>

<!-- svelte-ignore a11y_no_static_element_interactions (keys for the whole list) -->
<div class="choice" data-testid="goal-choice" bind:this={root} {onkeydown}>
  {#if making}
    <GoalForm asks="both" title={typed.trim()} save="Set the goal" {busy} onSave={onNew} onCancel={() => { making = false; }} />
  {:else}
    <label><span>Find a goal</span><input type="text" autocomplete="off" bind:this={field} bind:value={typed} data-testid="goal-find" /></label>
    <ul aria-label="Goals">
      {#each found as g (g.goal.id)}
        {@const day = dayText(g.goal.dueOn, minuteClock.now)}
        <li><button type="button" class="plan-row" aria-current={g.goal.id === current} aria-disabled={busy} data-testid="goal-option" onclick={() => put(g.goal.id)}>{g.goal.title}{#if day}<small>{day}</small>{/if}</button></li>
      {:else}
        <li class="none">{typed.trim() ? 'No open goal has that name.' : 'No goal is open.'}</li>
      {/each}
      <li><button type="button" class="plan-row new" data-testid="goal-new" onclick={() => { making = true; }}>New goal</button></li>
    </ul>
  {/if}
</div>

<style>
  .choice { margin: 8px 0; padding: 9px 10px; border: 1px solid var(--border-strong); border-radius: 8px; background: var(--surface-raised); }
  label { display: grid; gap: 3px; }
  label > span { font-size: 0.86em; color: var(--text-muted); }
  input { width: 100%; min-width: 0; min-height: 34px; padding: 6px 9px; border: 1px solid var(--border-strong); border-radius: 6px; background: var(--surface-base); color: inherit; font: inherit; }
  ul { display: grid; max-height: 40vh; overflow: auto; margin: 7px 0 0; padding: 0; list-style: none; }
  li button { padding-inline: 7px; overflow-wrap: anywhere; }
  li small { display: block; font-size: 0.86em; color: var(--text-muted); }
  .new { font-weight: 650; border-top: 1px solid var(--border); border-radius: 0; }
  .none { padding: 5px 7px; font-size: 0.9em; color: var(--text-muted); }
  :global([data-input-mode='touch']) input { min-height: 44px; }
</style>
