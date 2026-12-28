<script lang="ts">
  /** A project's tile, as the sidebar draws one: its letters, and its state as the border, with a "!" where it needs the user. */
  import { monogram } from '$lib/utils/monogram';
  import { TILE_WORDS, type TileState } from '$lib/utils/project-plan';

  interface Props { name: string; /** `tileState(project.counts, away)`. */ state: TileState }
  let { name, state }: Props = $props();
</script>

<!-- The letters are drawn by CSS: as text they would be words that the row's name does not have (rail/Monogram.svelte). -->
<span class="tile" data-state={state} data-initials={monogram(name)} title={TILE_WORDS[state]} role="img" aria-label={TILE_WORDS[state]}>
  {#if state === 'needs'}<span class="badge" aria-hidden="true"></span>{/if}
</span>

<style>
  .tile {
    position: relative; flex: none; display: inline-grid; place-items: center; width: calc(26 * var(--px)); height: calc(26 * var(--px));
    border: 2px solid var(--border-strong); border-radius: 7px; background: var(--surface-overlay); color: var(--text-primary);
  }
  .tile::before { content: attr(data-initials); font-family: var(--font-ui); font-size: calc(10 * var(--px)); font-weight: 700; line-height: 1; }
  [data-state='working'] { border-color: var(--plan-work); }
  [data-state='needs'] { border-color: var(--plan-need); }
  [data-state='away'] { border-style: dashed; border-color: var(--plan-off); }
  .badge { position: absolute; right: -6px; bottom: -6px; display: grid; place-items: center; width: 13px; height: 13px; border-radius: 50%; background: var(--plan-need); color: var(--on-attention); }
  /* Drawn, not a letter: it keeps its size in its 13px dot at every text size. */
  .badge::before { content: ''; width: 2px; height: 8px; background: linear-gradient(currentColor 0 5px, transparent 5px 6px, currentColor 6px); }
</style>
