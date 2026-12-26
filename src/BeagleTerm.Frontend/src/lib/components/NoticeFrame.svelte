<script lang="ts">
  /**
   * The desktops and the window's one panel for questions, cards and pages (NoticeColumn), in the one area they share: the panel on
   * the right, or a full sheet over them when the area is too narrow for two (`utils/notice-placement.ts` decides, from the size of
   * this element), or popped out over the window. It is never above a terminal.
   *
   * Where the panel sits is its own position, nothing else. The panel and the desktops
   * are the same elements in the same order in every place, so a switch remounts neither: a half-typed answer, the chosen options,
   * a page's scroll, focus and the terminals stay. Nothing here is animated, so a switch is one change of the terminals' box, which
   * they answer with one resize once it has settled. While the user drags the panel's edge the terminals keep the box they had: the
   * panel alone follows the pointer, and letting go is their one resize.
   *
   * A question that arrives opens the panel by itself, and that is all it does: the keyboard stays where the user has it, and an
   * item that is open stays on screen (the new one is in the list). As a sheet it would lie over the terminal being typed in, so
   * there it does not open by itself. While the panel is closed and something waits, a tab on the edge says how many. Model: `one-panel`.
   */
  import { onMount, untrack, type Snippet } from 'svelte';
  import IsolatedRegion from './IsolatedRegion.svelte';
  import NoticeColumn from './NoticeColumn.svelte';
  import { noticeColumn } from '$lib/stores/notice-column.svelte';
  import { notices } from '$lib/stores/posts.svelte';
  import { questionsStore } from '$lib/stores/questions.svelte';
  import { createArrivals } from '$lib/utils/panel-items';
  import { isTakenOut, showTakenOut } from '$lib/stores/pane-tab-peel';
  import { needsYouCountText } from '$lib/utils/needs-you';
  import { INITIAL_PLACEMENT, areaMeasured, draggingChanged, panelOpened, type PlacementState } from '$lib/utils/notice-placement';

  interface Props {
    /** The desktops. */
    children: Snippet;
    /** Brings the work forward after going to a terminal that asks (the shell's focusWork). */
    onFocusWork?: (opts?: { executionId?: string }) => void;
    /** The width of the drawers beside the tiles inside this area, which the tiles do not have. */
    taken?: number;
  }

  let { children, onFocusWork, taken = 0 }: Props = $props();

  const questions = questionsStore();
  let frameEl: HTMLElement;
  let at = $state.raw<PlacementState>(INITIAL_PLACEMENT);
  /** In the area, beside or above the desktops; popped out it takes none of it. */
  const open = $derived(noticeColumn.isOpen && !noticeColumn.popped);

  // Before the panel is drawn, so it never shows in the last one's place.
  $effect.pre(() => {
    if (open) untrack(() => (at = panelOpened(at)));
  });

  const arrived = createArrivals();
  $effect(() => {
    const fresh = arrived(notices.questions, notices.listedHosts).filter((p) => untrack(() => !isTakenOut(p)));
    if (fresh.length) untrack(() => { if (!noticeColumn.isOpen && (at.placement === 'side' || noticeColumn.popped)) noticeColumn.open(fresh[0]); });
  });

  // What was open the last time is not laid over the terminal either: the tab on the edge has it.
  $effect(() => {
    if (!noticeColumn.isOpen || !noticeColumn.restored || !at.area) return;
    const covers = open && at.placement === 'sheet';
    untrack(() => (covers ? noticeColumn.close() : noticeColumn.placed()));
  });

  // Taken out as a pane in another window (or stored here before that): it is in one place, or each would keep a draft of the answer.
  $effect(() => {
    const shown = noticeColumn.ref ? { hostKey: noticeColumn.ref.hostKey, id: noticeColumn.ref.noticeId } : noticeColumn.otherKey;
    if (shown && isTakenOut(shown)) untrack(() => noticeColumn.close());
  });

  let box = $state.raw({ width: 0, height: 0 });
  /** The width the desktops keep while the panel's edge is dragged. */
  let held = $state<number | null>(null);
  function resizing(dragging: boolean) {
    held = dragging ? frameEl.querySelector('.desktop-content:not(.hidden)')?.getBoundingClientRect().width ?? null : null;
    at = draggingChanged(at, dragging, open);
  }
  $effect(() => {
    const area = { width: box.width && Math.max(1, box.width - taken), height: box.height };
    untrack(() => (at = areaMeasured(at, area, open)));
  });

  onMount(() => {
    noticeColumn.load();
    noticeColumn.wireTakenOut(showTakenOut);
    // This box's size is given by the window around it: its children shrink or are clipped, so the
    // panel's own size never comes back here.
    const measure = () => {
      const { width, height } = frameEl.getBoundingClientRect();
      box = { width, height };
    };
    measure();
    if (typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(measure);
    observer.observe(frameEl);
    return () => observer.disconnect();
  });
</script>

<div class="notice-frame" data-testid="notice-frame" data-placement={at.placement} data-open={open || undefined}
  data-held={held !== null || undefined} style:--held={held !== null ? `${held}px` : null} bind:this={frameEl}>
  {@render children()}
  {#if noticeColumn.isOpen}
    <IsolatedRegion name="question panel">
      <NoticeColumn placement={at.placement} area={at.area} {onFocusWork} onResizing={resizing} />
    </IsolatedRegion>
  {:else if questions.count > 0}
    <button type="button" class="edge-tab" data-testid="notice-edge-tab" data-focus-key="notice-edge-tab"
      title="Open the questions" onclick={(e) => questions.show(undefined, e.currentTarget)}>{needsYouCountText(questions.total)}</button>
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
    position: relative;
  }
  /* On the right edge at mid height: clear of the command bar below and the window's own buttons above. */
  .edge-tab {
    position: absolute;
    right: 0;
    top: 38%;
    z-index: 30;
    writing-mode: vertical-rl;
    padding: 10px 5px;
    border: 1px solid var(--accent-yellow);
    border-right: none;
    border-radius: 6px 0 0 6px;
    background: var(--surface-base);
    color: var(--accent-yellow);
    font: inherit;
    font-size: var(--fs-meta);
    font-weight: 600;
    cursor: pointer;
  }
  @media (pointer: coarse) {
    .edge-tab {
      padding: 14px 10px;
    }
  }
  .notice-frame[data-held] > :global(.desktop-content) {
    flex: none;
    width: var(--held);
  }
</style>
