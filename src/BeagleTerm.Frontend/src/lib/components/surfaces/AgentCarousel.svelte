<script lang="ts">
  /**
   * What stands above an agent's terminal: the notes its program pinned, one card at a time at full width, over the terminal, which
   * takes the rest of the pane (Terminal.svelte stretches it). A question, a report or a page is never drawn here: it is in the
   * window's panel, once, and the button that opens it there is in the terminal's title bar (PostMarker). Its panels are its pane's tabs.
   *
   * A card that arrives becomes current, never focused, unless the user is working in the carousel, when the card under them stays.
   * No timer moves it. Prev / next, the dots, the panels' keys while it has focus (panel-keys.ts) and the shared swipe
   * (swipe-gesture.ts) move it. Collapsed, it is one slim strip ("3 pinned notes"), and the choice is the desktop's, kept by its
   * daemon (agent-detail.svelte.ts). With nothing to show it is not drawn at all.
   */
  import { untrack } from 'svelte';
  import { surfaces, surfaceKey } from '$lib/stores/surfaces.svelte';
  import { agentDetail } from '$lib/stores/agent-detail.svelte';
  import { interviewIsLive } from '$lib/stores/interview-popup.svelte';
  import { surfaceRoute } from '$lib/utils/post-open';
  import { carouselItems, carouselStripText, nextCurrent, stepIndex, type CarouselItem } from '$lib/utils/agent-carousel';
  import { matchPanelKey, isTextField } from '$lib/utils/panel-keys';
  import { swipePanel, type SwipeDirection } from '$lib/utils/swipe-gesture';
  import { createQuestionHold, surfaceAskedAs } from '$lib/utils/question-hold.svelte';
  import QuestionChanged from '../QuestionChanged.svelte';
  import SurfaceCard from './SurfaceCard.svelte';
  import PageChip from './PageChip.svelte';
  import InterviewChip from './interview/InterviewChip.svelte';

  interface Props {
    /** The daemon process ids this terminal is: whose notes it shows. */
    owners: readonly (string | null | undefined)[];
    /** The desktop whose collapse choice it reads and writes; none: not persisted. */
    desktopId?: string | null;
    /** Its panels are cards here too: a chat has no pane whose tabs would show them. */
    panels?: boolean;
  }

  let { owners, desktopId = null, panels = false }: Props = $props();

  const ownerIds = $derived(owners.filter((o): o is string => !!o));
  const mine = $derived(ownerIds.length ? surfaces.forProcess(null, undefined, ownerIds, { includeAnswered: true }) : []);
  const pinned = $derived(carouselItems(mine, ownerIds, surfaceRoute, panels));
  const items = $derived(pinned.filter((i) => i.surface.kind !== 'frame'));
  /** A pinned page: a button that opens it in the panel. */
  const pages = $derived(pinned.filter((i) => i.surface.kind === 'frame'));
  // An old host's interviews (it keeps no posts) are chips in the bar, as the strip drew them.
  const legacyInterviews = $derived(mine.filter((s) => interviewIsLive(s) && surfaceRoute(s) !== 'post'));

  // A collapse with no desktop to remember it (a chat outside a desktop) lasts as long as the view.
  let localCollapsed = $state(false);
  const collapsed = $derived(desktopId ? agentDetail.collapsed(desktopId) : localCollapsed);
  function setCollapsed(next: boolean) {
    if (desktopId) agentDetail.setCollapsed(desktopId, next);
    else localCollapsed = next;
  }

  let current = $state<string | null>(null);
  /** Plain: the keys seen so far, read by the effect that writes `current`. */
  let known = new Set<string>();
  let focusWithin = $state(false);
  let hovered = $state(false);
  let direction = $state<1 | -1>(1);

  // The carousel keeps the height of its tallest card while the cards stay the same: every change of its height
  // resizes the terminal under it, and a resize is a redraw of the agent's whole screen (SIGWINCH). So moving
  // between cards never resizes the terminal; a card leaving, or a collapse, lets it shrink back.
  let tallest = $state(0);
  let slideHeight = $state(0);
  /** Plain: the keys shown last time, to notice one leaving. */
  let shownKeys = new Set<string>();
  $effect(() => {
    if (slideHeight > tallest) tallest = slideHeight;
  });
  $effect(() => {
    if (collapsed) tallest = 0;
  });

  $effect(() => {
    const list = items;
    const interacting = focusWithin || hovered;
    const prior = current;
    const next = nextCurrent(list, prior, known, interacting);
    for (const i of list) known.add(i.key);
    const keys = new Set(list.map((i) => i.key));
    if ([...shownKeys].some((k) => !keys.has(k))) tallest = 0;
    // The last height measured is that of the card that left; the next card brings its own.
    if (prior && !keys.has(prior)) slideHeight = 0;
    shownKeys = keys;
    if (next !== prior) {
      direction = 1;
      current = next;
    }
  });

  const index = $derived(Math.max(0, items.findIndex((i) => i.key === current)));
  const shown = $derived<CarouselItem | undefined>(items[index]);

  // The card went by itself, and the user may be pressing one of its buttons still.
  const hold = createQuestionHold();
  $effect(() => {
    const now = shown ? { key: shown.key, as: surfaceAskedAs(shown.surface) } : null;
    const list = items;
    untrack(() => hold.shows(now, (key) => list.some((i) => i.key === key)));
  });

  function go(delta: number) {
    if (items.length < 2) return;
    direction = delta < 0 ? -1 : 1;
    current = items[stepIndex(index, delta, items.length)].key;
  }
  function goTo(i: number) {
    if (i === index || !items[i]) return;
    direction = i < index ? -1 : 1;
    current = items[i].key;
  }

  const labelOf = (item: CarouselItem): string => item.surface.title || item.surface.id;

  // The panels' keys (panel-keys.ts): left / right and J / K between cards, Home / End, and Esc closes the view, which here is the
  // collapse to a strip.
  function onKeydown(e: KeyboardEvent) {
    if (e.defaultPrevented || !shown) return;
    const action = matchPanelKey(e, { kind: 'update', inText: isTextField(document.activeElement), onOption: false, dismissible: false });
    switch (action?.type) {
      case 'next': go(1); break;
      case 'prev': go(-1); break;
      case 'first': goTo(0); break;
      case 'last': goTo(items.length - 1); break;
      case 'close': setCollapsed(true); break;
      default: return;
    }
    e.preventDefault();
  }

  function onSwipe(dir: SwipeDirection) {
    if (dir === 'left') go(1);
    else if (dir === 'right') go(-1);
  }
</script>

{#if items.length === 0 && legacyInterviews.length === 0 && pages.length === 0}
  <!-- Nothing pinned: no row. -->
{:else if collapsed}
  <div class="carousel-strip" data-testid="agent-carousel" data-collapsed="">
    <button type="button" class="strip-toggle" data-testid="agent-carousel-expand" aria-expanded="false"
      title="Show the notes above the terminal" onclick={() => setCollapsed(false)}>
      <span class="chev" aria-hidden="true">▸</span>
      <span data-testid="agent-carousel-strip-text">{items.length ? carouselStripText(items) : pages.length ? 'Pages' : 'Interview'}</span>
    </button>
  </div>
{:else}
  <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
  <section class="carousel" data-testid="agent-carousel" aria-roledescription="carousel" aria-label={panels ? 'What this agent shows' : 'Notes this agent pinned'}
    onkeydown={onKeydown}
    onfocusin={() => (focusWithin = true)}
    onfocusout={(e) => { if (!(e.relatedTarget instanceof Node && (e.currentTarget as HTMLElement).contains(e.relatedTarget))) focusWithin = false; }}
    onpointerenter={() => (hovered = true)}
    onpointerleave={() => (hovered = false)}>
    <div class="bar">
      <button type="button" class="icon" data-testid="agent-carousel-collapse" aria-expanded="true"
        title="Collapse to a strip, giving the terminal the full height" aria-label="Collapse the notes"
        onclick={() => setCollapsed(true)}>▾</button>
      {#each legacyInterviews as s (surfaceKey(s.sessionManagerId, s.ownerProcessId, s.id))}
        <InterviewChip surface={s} compact />
      {/each}
      {#each pages as p (p.key)}
        <PageChip surface={p.surface} />
      {/each}
      {#if items.length > 0}
        <span class="title" title={shown ? labelOf(shown) : ''}>{shown ? labelOf(shown) : ''}</span>
        <span class="nav">
          {#if items.length > 1}
            <button type="button" class="icon" data-testid="agent-carousel-prev" aria-label="Previous note"
              onclick={() => go(-1)}>‹</button>
          {/if}
          <span class="count" data-testid="agent-carousel-count" aria-live="polite">{index + 1} / {items.length}</span>
          {#if items.length > 1}
            <button type="button" class="icon" data-testid="agent-carousel-next" aria-label="Next note"
              onclick={() => go(1)}>›</button>
          {/if}
        </span>
        {#if items.length > 1 && items.length <= 12}
          <span class="dots" role="group" aria-label="Choose a note">
            {#each items as item, i (item.key)}
              <button type="button" class="dot" class:current={i === index}
                data-testid="agent-carousel-dot" aria-label={`Note ${i + 1}: ${labelOf(item)}`}
                aria-current={i === index ? 'true' : undefined} onclick={() => goTo(i)}></button>
            {/each}
          </span>
        {/if}
      {/if}
    </div>
    {#if shown}
      <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
      <div class="viewport" onclickcapture={hold.stopClick} use:swipePanel={{ enabled: items.length > 1, onSwipe }}
        style:min-height={tallest > 0 ? `min(${tallest + 4}px, calc(33vh - 28px))` : null}>
        {#key shown.key}
          <div class="slide" bind:clientHeight={slideHeight} class:back={direction < 0} role="group" aria-roledescription="slide"
            aria-label={`${index + 1} of ${items.length}: ${labelOf(shown)}`}
            data-testid="agent-carousel-slide" data-key={shown.key}>
            <SurfaceCard surface={shown.surface} />
          </div>
        {/key}
      </div>
    {/if}
    <QuestionChanged {hold} />
  </section>
{/if}

<style>
  .carousel-strip {
    display: flex;
    align-items: center;
    padding-right: var(--spacing-sm);
  }
  .carousel, .carousel-strip {
    flex: 0 0 auto;
    min-width: 0;
    background-color: var(--bg-secondary);
    border-bottom: 1px solid var(--border-color);
  }
  .carousel {
    display: flex;
    flex-direction: column;
    /* Its natural height up to a third of the window; the card scrolls inside, the terminal keeps the rest. */
    max-height: 33vh;
    min-height: 0;
  }
  .carousel:focus-within {
    box-shadow: inset 0 0 0 1px color-mix(in srgb, var(--accent-blue) 45%, transparent);
  }
  .bar {
    flex: 0 0 auto;
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 2px var(--spacing-sm);
    min-width: 0;
    font-size: var(--fs-meta, 11px);
    color: var(--fg-muted);
  }
  .title {
    flex: 1 1 auto;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--fg-secondary, var(--fg-muted));
  }
  .nav {
    display: inline-flex;
    align-items: center;
    gap: 2px;
    flex: none;
  }
  .count {
    min-width: 4ch;
    text-align: center;
    font-variant-numeric: tabular-nums;
  }
  .icon {
    flex: none;
    min-width: max(22px, var(--tap));
    height: 20px;
    padding: 0 4px;
    border: 1px solid transparent;
    border-radius: 4px;
    background: transparent;
    color: inherit;
    font: inherit;
    font-size: calc(14 * var(--px));
    line-height: 1;
    cursor: pointer;
  }
  .icon:hover, .icon:focus-visible {
    border-color: var(--border-color);
    color: var(--fg-primary, inherit);
  }
  .dots {
    display: inline-flex;
    gap: 4px;
    flex: none;
  }
  /* Twelve of them with room for a finger are wider than a pane. By touch: a swipe, the arrows and the count. */
  :global(:root[data-input-mode='touch']) .dots { display: none; }
  .dot {
    width: 8px;
    height: 8px;
    padding: 0;
    border: 1px solid var(--fg-muted);
    border-radius: 50%;
    background: transparent;
    cursor: pointer;
  }
  .dot.current {
    background: var(--fg-muted);
  }
  .viewport {
    flex: 1 1 auto;
    min-height: 0;
    overflow: auto;
    overflow-x: hidden;
    padding: 0 var(--spacing-sm) 4px;
    touch-action: pan-y;
    overscroll-behavior: contain;
  }
  .slide {
    animation: slide-in 0.18s ease-out;
  }
  .slide.back {
    animation-name: slide-in-back;
  }
  @keyframes slide-in {
    from { transform: translateX(24px); opacity: 0; }
    to { transform: none; opacity: 1; }
  }
  @keyframes slide-in-back {
    from { transform: translateX(-24px); opacity: 0; }
    to { transform: none; opacity: 1; }
  }
  @media (prefers-reduced-motion: reduce) {
    .slide, .slide.back { animation: none; }
  }
  .strip-toggle {
    display: flex;
    align-items: center;
    gap: 6px;
    flex: 1 1 auto;
    padding: 1px var(--spacing-sm);
    border: none;
    background: transparent;
    color: var(--fg-muted);
    font: inherit;
    font-size: var(--fs-meta, 11px);
    text-align: left;
    cursor: pointer;
  }
  .strip-toggle:hover, .strip-toggle:focus-visible {
    color: var(--fg-primary, inherit);
  }
</style>
