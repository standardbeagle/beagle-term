<script lang="ts">
  /**
   * One piece of work on the page's grid: its title and who is on it, how far it is, its time, and when it is likely done. The
   * row is one button, which opens its detail. The columns are the page's `--piece-cols` (AllProjects), so every row agrees.
   */
  import { pieceWho } from '$lib/utils/plan-overview';
  import { finishWords, lateWords, type PlanPiece } from '$lib/utils/project-plan';
  import { pieceLane, type PlanAxis } from '$lib/utils/plan-time';
  import StageSquares from './StageSquares.svelte';
  import TimeLane from './TimeLane.svelte';
  import WhenDone from './WhenDone.svelte';

  interface Props {
    piece: PlanPiece;
    /** What it is part of, where the page does not say so already: its project, or its goal. */
    under?: string | null;
    axis: PlanAxis; now: number; open: boolean; manyHosts?: boolean; onOpen: () => void;
  }
  let { piece, under = null, axis, now, open, manyHosts = false, onOpen }: Props = $props();

  const who = $derived(pieceWho(piece, manyHosts));
  const late = $derived(lateWords(piece, now));
</script>

<button type="button" class="plan-row piece" aria-pressed={open} data-piece={piece.id} data-testid="plan-piece" onclick={onOpen}>
  <span class="what"><span class="title" title={piece.title}>{piece.title}</span>{#if under}<span class="who" data-testid="piece-under">{under}</span>{/if}{#if who}<span class="who">{who}</span>{/if}{#if late}<span class="late" data-tone="trouble" data-testid="plan-late">{[late.since, late.by, late.holds].filter(Boolean).join(', ')}</span>{/if}</span>
  <span class="stage"><StageSquares stage={piece.stage} {now} /></span>
  <span class="lane"><TimeLane lane={pieceLane(piece, axis)} {axis} /></span>
  <span class="done"><WhenDone words={finishWords(piece, now)} /></span>
</button>

<style>
  .piece { display: grid; grid-template-columns: var(--piece-cols); gap: 0 var(--col-gap); align-items: center; }
  .piece > span { min-width: 0; }
  .title { display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: 2; line-clamp: 2; overflow: hidden; line-height: 1.3; overflow-wrap: anywhere; }
  .who { display: block; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-size: 0.8em; color: var(--text-muted); }

  .late { display: block; font-size: 0.8em; line-height: 1.3; overflow-wrap: anywhere; }

  @container plan-page (max-width: 53em) {
    .piece { grid-template-columns: minmax(0, 1fr) auto; gap: 4px 10px; padding: 8px 0 8px 6px; border-top: 1px solid var(--border); border-radius: 0; }
    .what, .lane { grid-column: 1 / 3; }
    .done { text-align: right; }
  }
</style>
