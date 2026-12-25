<script lang="ts">
  /**
   * The agent detail view's top carousel: what this agent posted for the user — its questions, its updates and
   * finished reports, its pinned notes (its panels are its pane's tabs, PaneTabs) — one card at a time at full width, above its terminal,
   * which takes the rest of the pane (Terminal.svelte stretches it).
   *
   * What it holds and in what order is agent-carousel.ts's decision (questions and "needs you" first, then the
   * newest), from the owner linkage the pane already uses. A card is the same card everywhere: a post is the
   * one PostCard (a question is answered here, in place, and the daemon clears it on every client), a display
   * is its SurfaceCard. An interview is answered in its popup: its card is the chip that opens it.
   *
   * A card that arrives becomes current, never focused — unless the user is working in the carousel, when the
   * card under them stays. No timer moves it. Prev / next, the dots, the panels' keys while it has focus
   * (panel-keys.ts) and the shared swipe (swipe-gesture.ts) move it. Collapsed, it is one slim strip ("3 notices"), and the choice is the desktop's,
   * kept by its daemon (agent-detail.svelte.ts). With nothing to show it is not drawn at all.
   */
  import { untrack } from 'svelte';
  import { posts } from '$lib/stores/posts.svelte';
  import { surfaces, surfaceKey } from '$lib/stores/surfaces.svelte';
  import { agentDetail } from '$lib/stores/agent-detail.svelte';
  import { isPanelSurface } from '$lib/stores/panel-views.svelte';
  import { interviewIsLive, isInterview } from '$lib/stores/interview-popup.svelte';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { surfaceRoute } from '$lib/utils/post-open';
  import { noticeHeadline } from '$lib/utils/notice-acts';
  import { carouselItems, carouselStripText, nextCurrent, postIsInterview, stepIndex, type CarouselItem } from '$lib/utils/agent-carousel';
  import { matchPanelKey, isTextField, isOption, optionsIn, moveOption, pickOptionN, confirmQuestion } from '$lib/utils/panel-keys';
  import { swipePanel, type SwipeDirection } from '$lib/utils/swipe-gesture';
  import { actsOnQuestion, askedAs, createQuestionHold, surfaceAskedAs } from '$lib/utils/question-hold.svelte';
  import QuestionChanged from '../QuestionChanged.svelte';
  import PostCard from '../posts/PostCard.svelte';
  import SurfaceCard from './SurfaceCard.svelte';
  import InterviewChip from './interview/InterviewChip.svelte';

  interface Props {
    /** The daemon process ids this terminal is: whose posts and surfaces it shows. */
    owners: readonly (string | null | undefined)[];
    /** The desktop whose collapse choice it reads and writes; none: not persisted. */
    desktopId?: string | null;
  }

  let { owners, desktopId = null }: Props = $props();

  const overlays: ReturnType<typeof getOverlayManager> | undefined = (() => {
    try {
      return getOverlayManager();
    } catch {
      return undefined;
    }
  })();

  const ownerIds = $derived(owners.filter((o): o is string => !!o));
  const mine = $derived(ownerIds.length ? surfaces.forProcess(null, undefined, ownerIds, { includeAnswered: true }) : []);
  // Its panels are the pane's tabs (PaneTabs, model `pane-tabs`): they take the pane, never a card up here.
  const items = $derived(carouselItems(posts.all, mine.filter((s) => !isPanelSurface(s)), ownerIds, surfaceRoute));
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
    shownKeys = keys;
    if (next !== prior) {
      direction = 1;
      current = next;
    }
  });

  const index = $derived(Math.max(0, items.findIndex((i) => i.key === current)));
  const shown = $derived<CarouselItem | undefined>(items[index]);

  // The card went by itself, and the user may be pressing on it still.
  const hold = createQuestionHold();
  $effect(() => {
    const now = shown ? { key: shown.key, as: shown.kind === 'post' ? askedAs(shown.post) : surfaceAskedAs(shown.surface) } : null;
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

  function labelOf(item: CarouselItem): string {
    return item.kind === 'post' ? noticeHeadline(item.post) : item.surface.title || item.surface.id;
  }

  /** The live interview surface a post is, when its asker still shows it. */
  function interviewOf(item: CarouselItem) {
    if (item.kind !== 'post' || !postIsInterview(item.post) || !item.post.surface) return null;
    const p = item.post;
    return mine.find((s) => s.ownerProcessId === p.from.processId && s.id === p.surface!.id && isInterview(s)) ?? null;
  }

  /** The card shown is a question the user can answer here (else a notice, a note or a panel). */
  const asking = $derived(shown?.kind === 'post' && shown.post.answerable === true);
  /** A notice D (or an upward swipe) dismisses: a post that is not asking. Esc only collapses. */
  const dismissible = $derived(shown?.kind === 'post' && !asking ? shown.post : null);

  let sectionEl = $state<HTMLElement | null>(null);

  // The keys are the panels' (panel-keys.ts, shared with the question queue, the notice column and the phone):
  // ←/→ and J/K between cards, Home/End, 1–9 and Enter on a question, R to mark read, D to dismiss a notice,
  // and Esc closes the view, which here is the collapse to a strip. Nothing is answered or dismissed by Esc.
  function onKeydown(e: KeyboardEvent) {
    if (e.defaultPrevented || !sectionEl || !shown) return;
    const active = document.activeElement;
    const action = matchPanelKey(e, {
      kind: asking ? 'question' : 'update',
      inText: isTextField(active),
      onOption: isOption(sectionEl, active),
      dismissible: !!dismissible
    });
    if (!action) return;
    if (actsOnQuestion(action.type) && hold.blocks(e)) {
      e.preventDefault();
      return;
    }
    let handled = true;
    switch (action.type) {
      case 'next': go(1); break;
      case 'prev': go(-1); break;
      case 'first': goTo(0); break;
      case 'last': goTo(items.length - 1); break;
      case 'close': setCollapsed(true); break;
      case 'dismiss': void dismissShown(); break;
      case 'mark-read':
        if (shown.kind === 'post' && !shown.post.readAt) void posts.markRead([shown.post]);
        else handled = false;
        break;
      case 'pick':
        handled = pickOptionN(sectionEl, action.n, !!(shown.kind === 'post' && shown.post.question?.multiple));
        break;
      case 'option-next': moveOption(sectionEl, active, 1); break;
      case 'option-prev': moveOption(sectionEl, active, -1); break;
      case 'submit-text':
      case 'confirm': {
        if (!asking || (action.type === 'confirm' && active instanceof HTMLButtonElement && !isOption(sectionEl, active))) {
          handled = false;
          break;
        }
        const send = sectionEl.querySelector<HTMLElement>('[data-testid="post-send"], [data-testid="post-round-send"]');
        if (action.type === 'submit-text') {
          handled = !!send && !(send as HTMLButtonElement).disabled;
          if (handled) send!.click();
          break;
        }
        const recommended = optionsIn(sectionEl).find((o) => o.querySelector('.rec')) ?? null;
        handled = confirmQuestion(sectionEl, active, send, { multiple: !!(shown.kind === 'post' && shown.post.question?.multiple), recommended })
          || isOption(sectionEl, active);
        break;
      }
      default:
        // Skip and help belong to the queue and the column; the carousel has neither.
        handled = false;
    }
    if (handled) e.preventDefault();
  }

  /** Dismisses the notice shown; the card after it (else before it) takes its place, as in the notice column. */
  async function dismissShown() {
    const p = dismissible;
    if (!p) return;
    const at = index;
    const refused = await posts.dismiss([p]);
    if (refused) return;
    const rest = items.filter((i) => !(i.kind === 'post' && i.post.hostKey === p.hostKey && i.post.id === p.id));
    if (rest.length) current = rest[Math.min(at, rest.length - 1)].key;
  }

  // Swipes are the shared gesture (swipe-gesture.ts): left / right between cards, up dismisses a notice.
  function onSwipe(dir: SwipeDirection) {
    if (dir === 'left') go(1);
    else if (dir === 'right') go(-1);
    else if (dismissible && !hold.blocks(new Event('swipe'))) void dismissShown();
  }
</script>

{#if items.length > 0 || legacyInterviews.length > 0}
  {#if collapsed}
    <div class="carousel-strip" data-testid="agent-carousel" data-collapsed="">
      <button type="button" class="strip-toggle" data-testid="agent-carousel-expand" aria-expanded="false"
        title="Show the notices above the terminal" onclick={() => setCollapsed(false)}>
        <span class="chev" aria-hidden="true">▸</span>
        <span data-testid="agent-carousel-strip-text">{items.length ? carouselStripText(items) : 'Interview'}</span>
        {#if items.some((i) => i.needsYou)}<span class="needs-dot" aria-hidden="true"></span>{/if}
      </button>
    </div>
  {:else}
    <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
    <section class="carousel" bind:this={sectionEl} data-testid="agent-carousel" aria-roledescription="carousel" aria-label="Notices from this agent"
      onkeydown={onKeydown}
      onfocusin={() => (focusWithin = true)}
      onfocusout={(e) => { if (!(e.relatedTarget instanceof Node && (e.currentTarget as HTMLElement).contains(e.relatedTarget))) focusWithin = false; }}
      onpointerenter={() => (hovered = true)}
      onpointerleave={() => (hovered = false)}>
      <div class="bar">
        <button type="button" class="icon" data-testid="agent-carousel-collapse" aria-expanded="true"
          title="Collapse to a strip, giving the terminal the full height" aria-label="Collapse notices"
          onclick={() => setCollapsed(true)}>▾</button>
        {#each legacyInterviews as s (surfaceKey(s.sessionManagerId, s.ownerProcessId, s.id))}
          <InterviewChip surface={s} compact />
        {/each}
        {#if items.length > 0}
          <span class="title" title={shown ? labelOf(shown) : ''}>{shown ? labelOf(shown) : ''}</span>
          <span class="nav">
            {#if items.length > 1}
              <button type="button" class="icon" data-testid="agent-carousel-prev" aria-label="Previous notice"
                onclick={() => go(-1)}>‹</button>
            {/if}
            <span class="count" data-testid="agent-carousel-count" aria-live="polite">{index + 1} / {items.length}</span>
            {#if items.length > 1}
              <button type="button" class="icon" data-testid="agent-carousel-next" aria-label="Next notice"
                onclick={() => go(1)}>›</button>
            {/if}
          </span>
          {#if items.length > 1 && items.length <= 12}
            <span class="dots" role="group" aria-label="Choose a notice">
              {#each items as item, i (item.key)}
                <button type="button" class="dot" class:current={i === index} class:needs={item.needsYou}
                  data-testid="agent-carousel-dot" aria-label={`Notice ${i + 1}: ${labelOf(item)}`}
                  aria-current={i === index ? 'true' : undefined} onclick={() => goTo(i)}></button>
              {/each}
            </span>
          {/if}
        {/if}
      </div>
      {#if shown}
        {@const interview = interviewOf(shown)}
        {@const page = !interview && shown.kind === 'surface' && shown.surface.kind === 'frame'}
        <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
        <div class="viewport" class:page onclickcapture={hold.stopClick} use:swipePanel={{ enabled: items.length > 1 || !!dismissible, onSwipe }}
          style:min-height={tallest > 0 ? `min(${tallest + 4}px, calc(33 * var(--room-vh, 1vh) - 28px))` : null}>
          {#key shown.key}
            <div class="slide" bind:clientHeight={slideHeight} class:back={direction < 0} class:page role="group" aria-roledescription="slide"
              aria-label={`${index + 1} of ${items.length}: ${labelOf(shown)}`}
              data-testid="agent-carousel-slide" data-kind={shown.kind} data-key={shown.key} data-needs={shown.needsYou ? '' : undefined}>
              {#if interview}
                <div class="interview-slide">
                  <span>{labelOf(shown)}</span>
                  <InterviewChip surface={interview} />
                </div>
              {:else if shown.kind === 'post'}
                <PostCard post={shown.post} {overlays} />
              {:else}
                <SurfaceCard surface={shown.surface} fit={page} />
              {/if}
            </div>
          {/key}
        </div>
      {/if}
      <QuestionChanged {hold} />
    </section>
  {/if}
{/if}

<style>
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
    max-height: calc(33 * var(--room-vh, 1vh));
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
  .dot.needs {
    border-color: var(--accent-yellow);
  }
  .dot.current {
    background: var(--fg-muted);
  }
  .dot.current.needs {
    background: var(--accent-yellow);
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
  /* A page (a frame surface) is the card's one scroller: the viewport, the slide and the card shrink to the
     carousel's height and the frame takes what is left, scrolling inside itself (SurfaceCard fit). Without
     this the frame, the card's body and this viewport each scrolled, three bars deep in one panel. */
  .viewport.page {
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }
  .slide.page {
    display: flex;
    flex-direction: column;
    flex: 0 1 auto;
    min-height: 0;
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
  .interview-slide {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 4px 0;
  }
  .strip-toggle {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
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
  .needs-dot {
    width: 6px;
    height: 6px;
    border-radius: 50%;
    background: var(--accent-yellow);
  }
</style>
