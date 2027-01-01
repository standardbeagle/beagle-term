/** Each scroller follows its end until the reader leaves it: blocks that grow, commands that run, and the shelf that takes its height. */
import { tick, untrack } from 'svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { liveShelfVisibility } from '$lib/stores/live-shelf.svelte';
import type { Execution } from '$lib/types';
import { followsAfterResize } from '$lib/utils/live-shelf';
import { endsWithNewBlock, submitTimes } from '$lib/utils/pane-follow';
import { onRevealLatest, revealLatestAfterLayout } from '$lib/utils/reveal-latest';
import { attachStickToBottom, STICK_THRESHOLD_PX, type StickToBottom } from '$lib/utils/stick-to-bottom';
import type { TerminalView } from './terminal-view.svelte';
import type { AgentBlocks } from './agent-blocks.svelte';

/** The scroller of a desktop that shows one process. */
export const MAIN = 'main';

export function createFollowEnd(term: TerminalView, agents: AgentBlocks) {
  // --- Following the end of each scroller (stick-to-bottom.ts, the agent chats' rule) ---------------
  // A pane follows its newest output until the user scrolls up, stays where they put it while output
  // arrives, and follows again when they return to the end or a command is run in it. The rule watches
  // SIZES: an inline terminal grows long after its block was added, with no change to the execution,
  // and a pin made once per command left it running on under the pane's bottom edge.
  const sticks = new Map<HTMLElement, StickToBottom>();
  const scrollerOf = (pane: string): HTMLElement | undefined => (pane === MAIN ? term.outputContainer : term.paneEls[pane]);

  function followEnd(node: HTMLElement, pane: string) {
    const stick = attachStickToBottom(node, ({ following }) => { if (following) settleShelf(pane); }, { watchChildren: false });
    sticks.set(node, stick);
    const measure = () => {
      // How tall a terminal in it can be with its first row in sight (InlinePtyTerminal `.fits-view`). Hidden, a pane
      // has no height: the last one stands, or a program would be resized for going out of sight.
      if (node.clientHeight > 0) node.style.setProperty('--view-height', `${node.clientHeight}px`);
      const now = coveringTerminal(node);
      const was = covering[pane];
      if (was?.id !== now?.id || was?.cut !== now?.cut) covering[pane] = now;
    };
    measure();
    stick.jumpToEnd();
    const sizes = typeof ResizeObserver === 'function' ? new ResizeObserver(measure) : null;
    sizes?.observe(node);
    coverSizes.set(node, sizes);
    node.addEventListener('scroll', measure, { passive: true });
    node.addEventListener('scroll', noteScroll, { passive: true });
    return {
      destroy() {
        stick.dispose();
        sticks.delete(node);
        sizes?.disconnect();
        coverSizes.delete(node);
        node.removeEventListener('scroll', measure);
        node.removeEventListener('scroll', noteScroll);
      }
    };
  }

  // A running terminal of the standard size fills a small pane: at the end of the transcript it is then all
  // the user can see, and a wheel or finger over it is its program's. Its header sticks to the top of the pane
  // (ExecutionBlock) and offers "Earlier output", as a stretched one's does. `cut`: the user made it taller than
  // the pane, so its own top rows are under that header.
  interface Covering { id: string; cut: boolean }
  const covering: Record<string, Covering | null> = $state({});
  const coveringOf = (executionId: string) => Object.values(covering).find((c) => c?.id === executionId);
  /** A terminal as tall as the pane starts at its top, give or take the parts of a pixel. */
  const COVERS_WITHIN_PX = 4;
  const coverSizes = new Map<HTMLElement, ResizeObserver | null>();
  function coveringTerminal(view: HTMLElement): Covering | null {
    if (view.scrollTop <= 0 || view.clientHeight === 0) return null;
    const v = view.getBoundingClientRect();
    for (const block of view.querySelectorAll<HTMLElement>('.exec-slot:not(.parked) > .execution-block:not(.fullscreen)')) {
      const b = block.getBoundingClientRect();
      if (b.top < v.top + COVERS_WITHIN_PX && b.bottom >= v.bottom - STICK_THRESHOLD_PX) {
        const id = block.querySelector('.inline-pty:not(.exited)') ? block.dataset.executionId : undefined;
        return id ? { id, cut: b.top < v.top - COVERS_WITHIN_PX } : null;
      }
    }
    return null;
  }

  /**
   * The block whose content the reader last opened, folded or worked in, and where they pressed: a size it changes
   * to is then theirs. Any other press or key ends it. Not the header's other controls (stop, full screen), nor a
   * running terminal's own keys and clicks: its output is followed as ever. `size`: the block's height when `top` was read.
   */
  let pressed: { slot: Element; element: Element; top: number; size: number } | null = null;
  const blockSize = (slot: Element) => slot.firstElementChild?.getBoundingClientRect().height ?? 0;
  function notePress(e: Event) {
    pressed = null;
    const target = e.target instanceof Element ? e.target : null;
    const slot = target?.closest('.exec-slot');
    if (!target || !slot) return;
    const fold = target.closest('.collapse-toggle');
    if (!fold && (target.closest('.command-header') || slot.querySelector('.inline-pty:not(.exited)'))) return;
    const element = fold ?? target.closest('button, summary, a, [role="button"]') ?? target;
    pressed = { slot, element, top: element.getBoundingClientRect().top, size: blockSize(slot) };
  }
  /**
   * The place to keep moves with every scroll, the reader's or a pin's, except the one the block's own new size
   * caused: the browser's scroll anchoring moves the view before anyone hears of the size.
   */
  function noteScroll() {
    if (pressed?.element.isConnected && blockSize(pressed.slot) === pressed.size) pressed.top = pressed.element.getBoundingClientRect().top;
  }
  $effect(() => {
    window.addEventListener('click', notePress, true);
    window.addEventListener('keydown', notePress, true);
    return () => {
      window.removeEventListener('click', notePress, true);
      window.removeEventListener('keydown', notePress, true);
    };
  });

  /**
   * On an `.exec-slot` (no box of its own): its block's size counts for the pane while the block is shown, running
   * or not. Who changed it decides where the view goes, never how long ago the block ended (it was once followed for
   * a second, so a slow machine left the latest output below the pane):
   * - the reader opened or folded the last block at the end: they stay at the end, with its latest output;
   * - they did so in an older block, or away from the end: what they pressed stays where it is on the screen;
   * - anything else (late rows, a view that loads late): the end is kept for a reader who is there, and nobody else.
   * With the entry at the top the end is the oldest row, so nothing is pinned to it.
   */
  function followBlock(node: HTMLElement, watch: { shown: boolean; pin: boolean }) {
    let release: (() => void) | undefined;
    const start = () => {
      const host = node.closest<HTMLElement>('.pane, .output-container');
      const block = node.firstElementChild;
      if (release || !watch.shown || !host || !block) return;
      const stick = sticks.get(host);
      const held = () => {
        if (pressed?.slot !== node) return null;
        // Whatever is decided below, the size is known from here on: left stale, noteScroll took every later scroll for
        // this one, and the block's next growth put a reader who had gone up back where they had pressed.
        pressed.size = blockSize(node);
        const shown = host.querySelectorAll('.exec-slot:not(.parked)');
        if (watch.pin && stick?.following && shown[shown.length - 1] === node) return null;
        const { element, top } = pressed;
        // Scrolled out of view since: the size is no answer to what they are reading now.
        const view = host.getBoundingClientRect();
        return top >= view.top && top < view.bottom ? { element, top } : null;
      };
      const unwatch = stick?.watch(block, { held, pin: watch.pin });
      const sizes = coverSizes.get(host);
      sizes?.observe(block);
      release = () => { unwatch?.(); sizes?.unobserve(block); };
    };
    const stop = () => { release?.(); release = undefined; };
    // A microtask later: the scroller's own action runs after its children's. Not tick(), which flushes: that
    // mounted a block's next state early, and a starting terminal then took the keyboard at another moment.
    let gone = false;
    queueMicrotask(() => { if (!gone) start(); });
    return {
      update(next: { shown: boolean; pin: boolean }) {
        if (next.shown === watch.shown && next.pin === watch.pin) return;
        watch = next;
        stop();
        start();
      },
      destroy() { gone = true; stop(); }
    };
  }

  // A command run in a pane takes that pane, and no other, back to its end. "New" is a last block the
  // pane did not hold before (pane-follow.ts), never a longer list: at the history's cap a new block
  // evicts the oldest and the count stays the same. Showing another process in the one scroller
  // starts at its end too.
  let seenBlocks = new Map<string, ReadonlySet<number>>();
  let shownInMain: string | null = null;
  $effect(() => {
    const lists: [string, readonly Execution[]][] = term.splitActive
      ? term.paneIds.map((id) => [id, term.paneLists.get(id) ?? []])
      : [[MAIN, term.scopedExecutions]];
    const resumed: string[] = [];
    const next = new Map<string, ReadonlySet<number>>();
    for (const [pane, list] of lists) {
      const times = submitTimes(list);
      if (endsWithNewBlock(seenBlocks.get(pane), list)) resumed.push(pane);
      next.set(pane, times);
    }
    if (!term.splitActive && shownInMain !== term.foregroundId && !resumed.includes(MAIN)) resumed.push(MAIN);
    shownInMain = term.foregroundId;
    seenBlocks = next;
    if (resumed.length === 0) return;
    tick().then(() => { for (const pane of resumed) stickOf(pane)?.jumpToEnd(); });
  });
  function stickOf(pane: string): StickToBottom | undefined {
    const el = scrollerOf(pane);
    return el && sticks.get(el);
  }

  // A rail click on one of this desktop's CLIs shows its latest output: its scroller (its pane's,
  // in a pane layout) to the bottom, and the inline xterms in it to theirs — once layout has
  // settled, and only for that click (reveal-latest.ts). It resumes following there.
  $effect(() => {
    let cancel: (() => void) | null = null;
    const off = onRevealLatest(({ desktopId: target, processId, executionId }) => {
      if (target !== (term.desktopId ?? desktopStore.activeDesktopId)) return;
      cancel?.();
      cancel = revealLatestAfterLayout(
        () => (term.splitActive ? term.paneEls[processId] : null) ?? term.outputContainer,
        (el) => sticks.get(el)?.jumpToEnd(), undefined, undefined, executionId);
    });
    return () => { off(); cancel?.(); };
  });

  // --- Live shelf: what is still running but out of view (LiveShelf.svelte) ---
  // A shelf takes its height from the scroller under it. One that follows the end is re-pinned by its
  // own size change; a scroller the user had left that the resize put back at the end follows again: a
  // shrinking shelf grows the scroller without a scroll event (followsAfterResize).
  //
  // The stretched agent terminal is as tall as its scroller, and scrolling changes the shelf: the
  // terminal itself gets a stub once it is out of view. That must not resize the program, so while the
  // pane shows something else (the user scrolled up, or a later command's output is followed) the block
  // is drawn taller by what the shelf took since the terminal was the view (`--shelf-took`).
  const shelfHeight: Record<string, number> = {};
  const shelfTook: Record<string, number> = $state({});
  const shelfAtEnd: Record<string, number> = {};
  /** The pane's end is its agent terminal, or it has none: the shelf as it is now is the one to size by. */
  function settleShelf(pane: string) {
    if (agents.agentBlocks.get(pane)?.hasLater) return;
    shelfAtEnd[pane] = shelfHeight[pane] ?? 0;
    if (shelfTook[pane]) shelfTook[pane] = 0;
  }
  function shelfChanged(pane: string, height: number) {
    shelfHeight[pane] = height;
    if (stickOf(pane)?.following === false || agents.agentBlocks.get(pane)?.hasLater) shelfTook[pane] = height - (shelfAtEnd[pane] ?? 0);
    else settleShelf(pane);
    tick().then(() => {
      const el = scrollerOf(pane);
      const stick = el && sticks.get(el);
      if (stick && followsAfterResize(el, stick.following, STICK_THRESHOLD_PX)) stick.jumpToEnd();
    });
  }
  // With the console in front its header, live list and the pane's corner replace the main pane's shelf (docs/features/cli.md). The
  // shelf is unmounted then without telling its last height, and what it took would stay in `--shelf-took`: the
  // full-pane agent card was drawn that much taller than its pane, so no scroll could bring its bottom into view.
  // Its height is forgotten when the console takes over (the corner floats, so it takes nothing).
  $effect(() => {
    if (!term.cliInFront || term.splitActive) return;
    untrack(() => {
      shelfHeight[MAIN] = 0;
      shelfAtEnd[MAIN] = 0;
      if (shelfTook[MAIN]) shelfTook[MAIN] = 0;
    });
  });

  // What the observer recorded while this terminal was hidden is stale, and a block still out of
  // view would not be reported again (an observer reports changes): ask afresh on reveal.
  $effect(() => {
    if (term.shelfActive) untrack(() => liveShelfVisibility.rescan());
  });

  return {
    shelfTook, followEnd, followBlock, coveringOf, shelfChanged
  };
}
