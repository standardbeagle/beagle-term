<script lang="ts">
  /**
   * Putting a message off, in its row of buttons: the usual times, or one the reader picks, on their own clock. While it is put off,
   * until when, and the way back. The same on the desktop and the phone; the daemon keeps it.
   */
  import { tick } from 'svelte';
  import { themeStore } from '$lib/theme/theme.svelte';
  import { moment } from '$lib/utils/formats.svelte';
  import { fieldMoment, fieldTime, pickRefused, snoozeChoices } from '$lib/utils/snooze-choices';

  interface Props {
    /** Until when it is put off (ISO), or null. */
    until: string | null;
    /** The user's choice as a moment; null brings it back now. */
    snooze: (until: number | null) => void;
    disabled?: boolean;
    /** On the phone's page: everything as large as a finger needs, whatever points at it. */
    touch?: boolean;
  }

  let { until, snooze, disabled = false, touch = false }: Props = $props();

  const id = $props.id();
  let open = $state(false);
  /** The moment the choices were worked out for. */
  let now = $state(0);
  let picked = $state('');
  let toggleEl = $state<HTMLButtonElement | null>(null);
  let choicesEl = $state<HTMLElement | null>(null);

  const choices = $derived(open ? snoozeChoices(now) : []);
  const pickedAt = $derived(fieldMoment(picked));
  const refused = $derived(pickRefused(pickedAt, now));

  async function show() {
    now = Date.now();
    picked = '';
    open = true;
    await tick();
    choicesEl?.querySelector('button')?.focus();
  }

  function hide() {
    open = false;
    toggleEl?.focus();
  }

  function choose(at: number) {
    now = Date.now();
    if (pickRefused(at, now)) return;
    open = false;
    snooze(at);
  }

  function onkeydown(e: KeyboardEvent) {
    if (e.key !== 'Escape') return;
    // Only this goes, not the panel around it.
    e.preventDefault();
    e.stopPropagation();
    hide();
  }
</script>

{#if until}
  <span class="until" class:touch data-testid="snoozed-until">Snoozed until {moment(Date.parse(until), Date.now())}</span>
  <button type="button" class="link" class:touch {disabled} data-testid="snooze-wake" title="Bring it back now" onclick={() => snooze(null)}>Wake now</button>
{/if}
<button type="button" class="link" class:touch bind:this={toggleEl} {disabled} data-testid="snooze" aria-expanded={open} aria-controls={open ? id : undefined}
  title="Take it off your lists until later. Nothing is answered." onclick={() => (open ? hide() : void show())}>{until ? 'Change time' : 'Snooze'}</button>
{#if open}
  <!-- svelte-ignore a11y_no_noninteractive_element_interactions (Escape, for the controls in it) -->
  <div {id} class="choices" role="group" aria-label="Snooze until" bind:this={choicesEl} {onkeydown} data-testid="snooze-choices">
    {#each choices as c (c.id)}
      <button type="button" class="link choice" class:touch {disabled} data-testid="snooze-choice" data-choice={c.id} onclick={() => choose(c.at)}>
        <span>{c.label}</span>
        <span class="when">{c.when}</span>
      </button>
    {/each}
    <div class="pick">
      <label for="{id}-at">Pick a time</label>
      <input class:touch style:color-scheme={themeStore.current.appearance} id="{id}-at" type="datetime-local" min={fieldTime(now)} bind:value={picked} {disabled} data-testid="snooze-pick" />
      <button type="button" class="link" class:touch data-testid="snooze-pick-set" disabled={disabled || Number.isNaN(pickedAt) || refused !== null}
        onclick={() => choose(pickedAt)}>{Number.isNaN(pickedAt) || refused ? 'Snooze' : `Snooze until ${moment(pickedAt, now)}`}</button>
      {#if refused}<span class="refused" role="status">{refused}</span>{/if}
    </div>
  </div>
{/if}

<style>
  .until {
    color: var(--text-muted);
    font-size: var(--fs-meta, 13px);
  }
  /* On a phone the words have a row of their own, and the two buttons share the next. */
  .until.touch {
    flex: 1 0 100%;
    min-height: 0;
  }
  .choices {
    flex: 1 0 100%;
    display: flex;
    flex-wrap: wrap;
    align-items: stretch;
    gap: 8px;
    min-width: 0;
  }
  .choice {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 2px;
    text-align: left;
  }
  .when {
    color: var(--text-muted);
    font-size: var(--fs-meta, 13px);
  }
  .pick {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 8px;
    min-width: 0;
  }
  button,
  input {
    min-height: 28px;
    max-width: 100%;
    padding: 4px 12px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: transparent;
    color: var(--text-primary);
    font: inherit;
  }
  input {
    padding: 4px 8px;
  }
  button:disabled,
  input:disabled {
    opacity: 0.55;
  }
  .touch {
    min-height: 44px;
    border-radius: 10px;
    touch-action: manipulation;
  }
  input.touch {
    /* Below this a phone zooms the page into the field. */
    font-size: calc(16 * var(--px));
  }
  .refused {
    color: var(--text-muted);
    font-size: var(--fs-meta, 13px);
  }
  @media (pointer: coarse) {
    button,
    input {
      min-height: 44px;
    }
  }
</style>
