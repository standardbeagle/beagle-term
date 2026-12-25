<script lang="ts">
  /** An item of a host's backlog on the page's grid: its place, its project and title, its time, and the one way to move it. */
  import { count } from '$lib/utils/formats.svelte';
  import { itemWhen, itemWords } from '$lib/utils/plan-days';
  import { plannedLane, type PlanAxis } from '$lib/utils/plan-time';
  import type { PlannedItem } from '$lib/types/project-plan';
  import TimeLane from './TimeLane.svelte';
  import WhenDone from './WhenDone.svelte';

  interface Props {
    item: PlannedItem;
    now: number;
    axis: PlanAxis;
    /** `<host> <id>`, by which the page finds its button again. */
    key: string;
    /** Being moved: marked, whatever it does to its time. */
    moving?: boolean;
    menuOpen?: boolean;
    /** Undefined: it cannot be moved (it runs, or its line is paused). */
    onMenu?: (button: HTMLElement) => void;
    onKey?: (e: KeyboardEvent) => void;
  }
  let { item, now, axis, key, moving = false, menuOpen = false, onMenu, onKey }: Props = $props();
</script>

<div class="row" class:moving data-effect={item.effect} data-item={item.id} data-testid="line-item">
  <span class="place">{#if item.place !== null}<span class="plan-sr">Place{' '}</span>{count(item.place)}{/if}</span>
  <span class="what"><span class="title" title={item.title}><b>{item.projectName}</b> {item.title}</span><small>{itemWords(item)}</small></span>
  {#if onMenu}
    <button type="button" class="plan-btn move" aria-haspopup="menu" aria-expanded={menuOpen} aria-label={`Move ${item.title}`} data-move={key} data-testid="line-move"
      aria-keyshortcuts="Alt+ArrowUp Alt+ArrowDown Alt+Home" onclick={(e) => onMenu(e.currentTarget)} onkeydown={onKey}>Move</button>
  {/if}
  <span class="lane"><TimeLane lane={item.unknown === 'paused' ? { bars: [], note: null } : plannedLane(item, axis)} {axis} /></span>
  <span class="when"><WhenDone words={itemWhen(item, now)} /></span>
</div>

<style>
  .row { display: grid; grid-template-columns: var(--day-cols); grid-template-areas: 'place what move lane when'; gap: 0 var(--col-gap); align-items: center; min-height: 34px; padding: 3px 0; border-radius: 4px; }
  .row > * { min-width: 0; }
  .row[data-effect='later'] { background: var(--surface-hover); }
  .row.moving { background: var(--surface-selected); box-shadow: inset 3px 0 0 var(--accent); }
  .place { grid-area: place; text-align: right; font-weight: 650; }
  .what { grid-area: what; }
  .title { display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: 2; line-clamp: 2; overflow: hidden; line-height: 1.3; overflow-wrap: anywhere; }
  small { display: block; font-size: 0.8em; color: var(--text-muted); overflow-wrap: anywhere; }
  .move { grid-area: move; justify-self: end; }
  .lane { grid-area: lane; }
  .when { grid-area: when; }

  @container plan-page (max-width: 53em) {
    .row { grid-template-columns: 1.6em minmax(0, 1fr) auto; grid-template-areas: 'place what move' '. lane lane' '. when when'; gap: 3px 9px; padding: 8px 4px; border-top: 1px solid var(--border); border-radius: 0; }
  }
</style>
