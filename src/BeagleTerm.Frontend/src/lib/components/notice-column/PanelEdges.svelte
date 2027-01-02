<script lang="ts">
  /** The edges and corners the popped-out panel (NoticeColumn) is resized by; the lower right one is its button. */
  import { EDGES, type Edge } from '$lib/utils/floating-rect';

  interface Props {
    onstart: (e: PointerEvent, edge: Edge) => void;
  }

  let { onstart }: Props = $props();
</script>

{#each EDGES.filter((e) => e !== 'se') as edge (edge)}
  <div class="edge {edge}" aria-hidden="true" onpointerdown={(e) => onstart(e, edge)}></div>
{/each}

<style>
  .edge {
    position: absolute;
    z-index: 2;
    touch-action: none;
  }
  .edge.n, .edge.s { left: 8px; right: 8px; height: 6px; cursor: ns-resize; }
  .edge.e, .edge.w { top: 8px; bottom: 16px; width: 6px; cursor: ew-resize; }
  .edge.ne, .edge.nw, .edge.sw { width: 12px; height: 12px; }
  .edge.n, .edge.ne, .edge.nw { top: -3px; }
  .edge.s, .edge.sw { bottom: -3px; }
  .edge.s { right: 24px; }
  .edge.e, .edge.ne { right: -3px; }
  .edge.w, .edge.nw, .edge.sw { left: -3px; }
  .edge.ne, .edge.sw { cursor: nesw-resize; }
  .edge.nw { cursor: nwse-resize; }
</style>
