<script lang="ts">
  /**
   * A desktop's tiles and its question panel (NoticeColumn), in the one area they share: the panel on the
   * right of the tiles, or above them at full width when the area is narrow or taller than wide
   * (`utils/notice-placement.ts` decides, from the size of this element).
   *
   * Where the panel sits is the direction of this flex box and nothing else. The panel and the tiles are
   * the same elements in the same order in both places, so a switch remounts neither: a half-typed
   * answer, the chosen options, focus and the terminals stay. Nothing here is animated, so a switch is
   * one change of the terminals' box, which they answer with one resize once it has settled.
   */
  import { onMount, untrack, type Snippet } from 'svelte';
  import IsolatedRegion from './IsolatedRegion.svelte';
  import NoticeColumn from './NoticeColumn.svelte';
  import { noticeColumn } from '$lib/stores/notice-column.svelte';
  import { INITIAL_PLACEMENT, areaMeasured, draggingChanged, panelOpened, type PlacementState } from '$lib/utils/notice-placement';

  interface Props {
    desktopId: string;
    /** The desktop's tiles. */
    children: Snippet;
  }

  let { desktopId, children }: Props = $props();

  let frameEl: HTMLElement;
  let at = $state.raw<PlacementState>(INITIAL_PLACEMENT);
  const open = $derived(!!noticeColumn.refOf(desktopId));

  // Before the panel is drawn, so it never shows in the last one's place.
  $effect.pre(() => {
    if (open) untrack(() => (at = panelOpened(at)));
  });

  onMount(() => {
    // This box's size is given by the window around it: its children shrink or are clipped, so the
    // panel's own size never comes back here.
    const measure = () => {
      const box = frameEl.getBoundingClientRect();
      at = areaMeasured(at, { width: box.width, height: box.height }, open);
    };
    measure();
    if (typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(measure);
    observer.observe(frameEl);
    return () => observer.disconnect();
  });
</script>

<div class="notice-frame" data-testid="notice-frame" data-placement={at.placement} data-open={open || undefined} bind:this={frameEl}>
  {@render children()}
  {#if open}
    <IsolatedRegion name="notice column">
      <NoticeColumn {desktopId} placement={at.placement} areaHeight={at.area?.height ?? null}
        onResizing={(dragging) => (at = draggingChanged(at, dragging, open))} />
    </IsolatedRegion>
  {/if}
</div>

<style>
  /* Shrinks and clips as the shell's other boxes do (App.svelte, "The window never scrolls sideways"). */
  .notice-frame {
    flex: 1;
    min-width: 0;
    min-height: 0;
    overflow: clip;
    display: flex;
    flex-direction: row;
  }
  .notice-frame[data-placement='top'] {
    flex-direction: column;
  }
  /* What a terminal shows above its output (SurfaceStrip, AgentCarousel) is capped by the window's height,
     and under an open panel the tiles have about 55% of it: the same caps, of the room that is left. */
  .notice-frame[data-placement='top'][data-open] {
    --room-vh: 0.55vh;
  }
</style>
