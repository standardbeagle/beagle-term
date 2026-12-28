<script lang="ts">
  /** An item of the backlog: its mark, its project and title, the one line that matters now, what can be done, and its time. */
  import type { BacklogHostState } from '$lib/utils/backlog';
  import type { PlanAxis } from '$lib/utils/plan-time';
  import { ACT_LABEL, partOf, rowActs, rowLane, rowNote, rowWhen, type WorkAct, type WorkRow } from '$lib/utils/work-list';
  import TimeLane from './TimeLane.svelte';
  import WhenDone from './WhenDone.svelte';
  import WorkMark from './WorkMark.svelte';

  interface Props {
    row: WorkRow;
    now: number;
    /** Null: the page draws no times, only says them. */
    axis: PlanAxis | null;
    manyHosts: boolean;
    showProject: boolean;
    may: { start: boolean; manage: boolean };
    plans?: BacklogHostState['plans'];
    open: boolean;
    moving: boolean;
    busy: boolean;
    menuOpen: boolean;
    /** Undefined: it has no place in a line. `can`: it is not at that end. */
    step?: { up: boolean; down: boolean; go: (direction: 'up' | 'down') => void };
    onOpen: () => void;
    onAct: (act: WorkAct) => void;
    onMenu: (button: HTMLElement) => void;
    onKey: (e: KeyboardEvent) => void;
  }
  let { row, now, axis, manyHosts, showProject, may, plans, open, moving, busy, menuOpen, step, onOpen, onAct, onMenu, onKey }: Props = $props();

  const part = $derived(partOf(row.item));
  const note = $derived(rowNote(row, now, manyHosts, plans));
  const acts = $derived(rowActs(row, may, plans));
  const when = $derived(rowWhen(row, now));
  const title = $derived(row.item.title);
</script>

<div class="row" class:timed={axis !== null && when !== null} class:moving class:open data-effect={row.planned?.effect} data-item={row.item.id} data-state={row.item.state} data-testid="work-row">
  <span class="mark"><WorkMark {part} /></span>
  <button type="button" class="plan-row what" aria-pressed={open} data-work-key={row.key} aria-keyshortcuts={step ? 'Alt+ArrowUp Alt+ArrowDown Alt+Home' : undefined} onclick={onOpen} onkeydown={onKey}>
    <span class="title" title={title}><span>{#if showProject}<b title={row.item.projectName}>{row.item.projectName}</b>{' '}{/if}{title}</span></span>
    <small data-tone={note.tone}>{note.text}</small>
  </button>
  <span class="acts">
    {#each acts as a (a)}
      <button type="button" class="plan-btn" class:asks={a === 'answer'} data-testid={`work-${a}`} aria-label={`${ACT_LABEL[a]}: ${title}`} disabled={busy} onclick={() => onAct(a)}>{ACT_LABEL[a]}</button>
    {/each}
    {#if step}
      <button type="button" class="plan-btn wide" data-testid="work-up" aria-label={`Up: ${title}`} disabled={!step.up} onclick={() => step.go('up')}>Up</button>
      <button type="button" class="plan-btn wide" data-testid="work-down" aria-label={`Down: ${title}`} disabled={!step.down} onclick={() => step.go('down')}>Down</button>
      <button type="button" class="plan-btn narrow" data-testid="work-more" aria-haspopup="menu" aria-expanded={menuOpen} aria-label={`More for ${title}`} onclick={(e) => onMenu(e.currentTarget)}>More</button>
    {/if}
  </span>
  {#if axis && when}<span class="lane"><TimeLane lane={rowLane(row, axis)} {axis} /></span>{/if}
  {#if when}<span class="when"><WhenDone words={when} /></span>{/if}
</div>

<style>
  .row { display: grid; grid-template-columns: 1.7em minmax(0, 1fr) auto; grid-template-areas: 'mark what acts'; gap: 0 var(--col-gap, 10px); align-items: center; min-height: 40px; padding: 3px 0; border-top: 1px solid var(--border); }
  .row:has(> .when) { grid-template-columns: 1.7em minmax(0, 1fr) auto 11em; grid-template-areas: 'mark what acts when'; }
  .row.timed { grid-template-columns: var(--day-cols); grid-template-areas: 'mark what acts lane when'; }
  .row > * { min-width: 0; }
  .row[data-effect='later'] { background: var(--surface-hover); --lane-ground: var(--surface-hover); --text-muted: color-mix(in srgb, var(--text-primary) 82%, var(--surface-hover)); }
  .row.open, .row.moving { background: var(--surface-selected); --lane-ground: var(--surface-selected); --text-muted: color-mix(in srgb, var(--text-primary) 82%, var(--surface-selected)); }
  /* The row is marked as a whole: its button adds no second ground, pressed or pointed at. */
  .row.open > .what.plan-row { background: none; }
  .row.moving { box-shadow: inset 3px 0 0 var(--accent); }
  .mark { grid-area: mark; display: grid; place-items: center end; }
  .what { grid-area: what; }
  .title { display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: 2; line-clamp: 2; overflow: hidden; line-height: 1.3; overflow-wrap: anywhere; }
  /* A long project name leaves room for what the work is. */
  .title b { display: inline-block; max-width: 55%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; vertical-align: bottom; }
  small { display: block; font-size: 0.86em; line-height: 1.35; overflow-wrap: anywhere; }
  .acts { grid-area: acts; display: flex; justify-content: flex-end; gap: 5px; }
  .acts .plan-btn { padding-inline: 8px; font-size: 0.9em; }
  :global([data-input-mode='touch']) .row.timed .acts .wide, :global([data-input-mode='touch']) .row.timed .acts [data-testid='work-start'] { min-width: 44px; padding-inline: 9px; }
  .acts .asks { border-color: var(--plan-need); }
  .narrow { display: none; }
  .lane { grid-area: lane; }
  .when { grid-area: when; }

  @container plan-page (max-width: 53em) {
    .row, .row:has(> .when) { grid-template-columns: 1.2em minmax(0, 1fr) auto; grid-template-areas: 'mark what acts'; gap: 3px 9px; padding: 8px 0; }
    .row:has(> .when) { grid-template-areas: 'mark what acts' '. when when'; }
    .row.timed { grid-template-areas: 'mark what acts' '. when when' '. lane lane'; grid-template-columns: 1.2em minmax(0, 1fr) auto; }
    .wide { display: none; }
    .narrow { display: block; }
    /* One button a row: starting it is the first thing in More. */
    .acts:has(.narrow) [data-testid='work-start'] { display: none; }
  }
</style>
