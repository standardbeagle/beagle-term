import { tick } from 'svelte';
import { placeToasts, type Box } from '$lib/utils/toast-placement';

/** The places the user types in: a terminal's command bar, a chat's entry. */
const ENTRY_BARS = '.command-input, .input-area';
/** Drawn over the notifications while it is read. */
const LEADER_MENU = '.leader-menu';

/** Questions drawn over a pane, which change the size of nothing else (Claude's, the clipboard's), and the side panel's row of buttons. */
const questions = new Set<HTMLElement>();
const stacks = new Set<() => void>();

/** For a question's card or a panel's buttons: the notifications keep clear of it, as of an entry, while it is there. */
export function keepClear(card: HTMLElement) {
  const placeAll = () => { for (const place of stacks) place(); };
  questions.add(card);
  placeAll();
  return {
    destroy() {
      questions.delete(card);
      placeAll();
    }
  };
}

/**
 * Keeps the notifications in the corner (and the usage statistics card, which sits there too) clear of the entry bars, of the questions marked with `keepClear` and, where
 * there is room, of the leader's menu (`placeToasts` has the rule), by setting `--toast-bottom` and
 * `--toast-max-height` on the stack.
 *
 * Nothing here runs on a timer: a notification that waits for the user can be open for hours. It measures when the
 * stack, a bar, a chat's transcript or the leader's menu changes size (a question under the transcript shortens it,
 * the menu grows on the way back from a group), when a bar or a question moves (a dragged divider, two panes
 * swapped), when a question opens or closes, when the window changes size, when the focus moves (a chat that opens
 * over a pane takes it), and when `_trigger` changes: the leader's menu opens without any of these.
 */
export function clearOfEntry(node: HTMLElement, _trigger?: unknown) {
  const sizes = typeof ResizeObserver === 'function' ? new ResizeObserver(place) : null;
  let sized = new Set<Element>();
  let moves: IntersectionObserver[] = [];

  function watch(bars: HTMLElement[], menu: Element | null) {
    const transcripts = bars.flatMap((bar) => transcriptOf(bar) ?? []);
    const next = new Set<Element>([node, ...bars, ...transcripts, ...questions, ...(menu ? [menu] : [])]);
    for (const el of sized) if (!next.has(el)) sizes?.unobserve(el);
    for (const el of next) if (!sized.has(el)) sizes?.observe(el);
    sized = next;
    for (const observer of moves) observer.disconnect();
    moves = [...bars, ...questions].flatMap((bar) => whenMoved(bar, place) ?? []);
  }

  function place() {
    const bars = [...document.querySelectorAll<HTMLElement>(ENTRY_BARS)];
    const menu = document.querySelector(LEADER_MENU);
    watch(bars, menu);
    const { left, right } = node.getBoundingClientRect();
    const { bottom, maxHeight } = placeToasts({
      viewportHeight: window.innerHeight,
      left,
      right,
      height: wantedHeight(node),
      bars: [...bars.map(boxOf), ...[...questions].map((card) => card.getBoundingClientRect())],
      menu: menu?.getBoundingClientRect()
    });
    node.style.setProperty('--toast-bottom', `${bottom}px`);
    node.style.setProperty('--toast-max-height', `${maxHeight}px`);
  }

  let gone = false;
  /** The leader's menu comes after the notifications in the window, so it is drawn, or removed, only after this. */
  async function placeOnceDrawn() {
    await tick();
    if (!gone) place();
  }

  place();
  stacks.add(place);
  window.addEventListener('resize', place);
  document.addEventListener('focusin', place);
  return {
    update: placeOnceDrawn,
    destroy() {
      gone = true;
      stacks.delete(place);
      sizes?.disconnect();
      for (const observer of moves) observer.disconnect();
      window.removeEventListener('resize', place);
      document.removeEventListener('focusin', place);
    }
  };
}

/** The height without a limit. A card that scrolls only its text (`data-scroll-body`) hides the rest inside that. */
function wantedHeight(node: HTMLElement): number {
  const body = node.querySelector<HTMLElement>('[data-scroll-body]');
  return body ? node.offsetHeight + body.scrollHeight - body.clientHeight : node.scrollHeight;
}

/** The chat's messages, for a chat's entry. */
function transcriptOf(bar: HTMLElement): HTMLElement | null {
  return bar.closest('.ai-chat')?.querySelector<HTMLElement>('.messages') ?? null;
}

/** What to keep clear: the bar; in a chat, all that is under its messages, as the agent's question sits below the entry. */
function boxOf(bar: HTMLElement): Box {
  const own = bar.getBoundingClientRect();
  const chat = bar.closest('.ai-chat')?.getBoundingClientRect();
  const transcript = transcriptOf(bar)?.getBoundingClientRect();
  if (!chat || !transcript || own.bottom <= own.top) return own;
  return { left: chat.left, right: chat.right, top: transcript.bottom, bottom: chat.bottom };
}

/**
 * Calls `moved` once `el` leaves the place it has now, whatever moved it. The observer's root is that place, so the
 * part of `el` inside it changes with the first pixel; the caller measures again and watches the new place.
 */
function whenMoved(el: HTMLElement, moved: () => void): IntersectionObserver | null {
  const { left, top, right, bottom } = el.getBoundingClientRect();
  if (typeof IntersectionObserver !== 'function' || right <= left || bottom <= top) return null;
  const { clientWidth, clientHeight } = document.documentElement;
  const inset = [top, clientWidth - right, clientHeight - bottom, left].map((px) => `${-Math.floor(px)}px`);
  // One step per pixel: a card that creeps along with a scrolled terminal is noticed at each.
  const steps = Math.min(2000, Math.ceil(Math.max(right - left, bottom - top)));
  // Its first call reports what is there now, which can already be another place: a scroll goes on meanwhile.
  const observer = new IntersectionObserver(
    () => {
      const now = el.getBoundingClientRect();
      if (now.left !== left || now.top !== top || now.right !== right || now.bottom !== bottom) moved();
    },
    { rootMargin: inset.join(' '), threshold: Array.from({ length: steps + 1 }, (_, i) => i / steps) }
  );
  observer.observe(el);
  return observer;
}
