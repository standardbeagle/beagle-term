<script lang="ts">
  /** The name of a goal, its day, or both. Whoever shows it saves, and says why that failed. */
  import { onMount, tick } from 'svelte';
  import { minuteClock } from '$lib/stores/activity-clock.svelte';
  import { dayText } from '$lib/utils/plan-goals';

  interface Props {
    /** `title` and `day` are what is asked for. */
    asks: 'both' | 'title' | 'day';
    title?: string;
    dueOn?: string | null;
    save: string;
    busy: boolean;
    onSave: (title: string, dueOn: string | null) => void;
    onCancel: () => void;
  }
  let { asks, title = '', dueOn = null, save, busy, onSave, onCancel }: Props = $props();

  const MAX_TITLE_CHARS = 400;
  const uid = $props.id();
  // The form starts from what it was opened with; what is typed stays when a save fails.
  // svelte-ignore state_referenced_locally
  let name = $state(title);
  // svelte-ignore state_referenced_locally
  let day = $state(dueOn ?? '');
  let fault = $state<string | null>(null);
  let nameField = $state<HTMLInputElement>();
  let dayField = $state<HTMLInputElement>();
  const said = $derived(dayText(day || null, minuteClock.now));

  // After a detail around it has put the keyboard on its title (PlanDetail).
  onMount(() => { void tick().then(() => (nameField ?? dayField)?.focus()); });

  function submit(e: SubmitEvent) {
    e.preventDefault();
    if (busy) return;
    fault = null;
    if (asks !== 'day' && !name.trim()) { fault = 'Give the goal a name.'; nameField?.focus(); return; }
    if (asks !== 'title' && dayField && !dayField.validity.valid) { fault = 'That is not a full date. Leave it empty for a goal without a day.'; dayField.focus(); return; }
    onSave(name.trim(), day || null);
  }
  function onkeydown(e: KeyboardEvent) {
    if (e.key !== 'Escape' || e.isComposing || e.defaultPrevented) return;
    e.preventDefault();
    e.stopPropagation();
    onCancel();
  }
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions (Escape for the whole form) -->
<form onsubmit={submit} {onkeydown} novalidate data-testid="goal-form">
  {#if asks !== 'day'}
    <label><span>Name</span><input type="text" maxlength={MAX_TITLE_CHARS} autocomplete="off" bind:this={nameField} bind:value={name} data-testid="goal-name" aria-describedby={fault ? `${uid}-fault` : undefined} /></label>
  {/if}
  {#if asks !== 'title'}
    <label><span>Its day, if it has one</span><input type="date" min="1970-01-02" max="9999-12-31" bind:this={dayField} bind:value={day} data-testid="goal-day" aria-describedby={fault ? `${uid}-fault` : undefined} /></label>
    {#if said}<p class="said">{said} <button type="button" class="plan-link" onclick={() => { day = ''; dayField?.focus(); }}>No day</button></p>{/if}
  {/if}
  {#if fault}<p class="fault" role="alert" id={`${uid}-fault`}>{fault}</p>{/if}
  <div class="acts">
    <button type="submit" class="plan-btn primary" aria-disabled={busy} data-testid="goal-save">{busy ? 'Saving' : save}</button>
    <button type="button" class="plan-btn" onclick={onCancel}>Cancel</button>
  </div>
</form>

<style>
  form { display: grid; gap: 9px; margin: 6px 0; }
  label { display: grid; gap: 3px; min-width: 0; }
  label > span { font-size: 0.86em; color: var(--text-muted); }
  input { width: 100%; min-width: 0; min-height: 34px; padding: 6px 9px; border: 1px solid var(--border-strong); border-radius: 6px; background: var(--surface-base); color: inherit; font: inherit; }
  p { margin: 0; }
  .said { font-size: 0.88em; color: var(--text-muted); }
  .fault { color: var(--tx-trouble); overflow-wrap: anywhere; }
  .acts { display: flex; flex-wrap: wrap; gap: 8px; }
  :global([data-input-mode='touch']) input { min-height: 44px; }
</style>
