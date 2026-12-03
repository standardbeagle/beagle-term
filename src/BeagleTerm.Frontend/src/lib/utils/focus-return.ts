/**
 * Where keyboard focus goes back to when an overlay (editor, viewer, database browser) closes.
 *
 * An overlay opened from a widget — a listing row's View action, its keyboard menu — used to
 * close onto the command input, so a keyboard user who pressed Enter on the fifth file was sent
 * to the bottom of the terminal and had to find their place again. The overlay manager now
 * captures the opener when it opens a layer and restores it when that layer closes; the terminal
 * input is only the fallback.
 *
 * A captured element can be gone by the time the overlay closes (a desktop switch destroys and
 * rebuilds every component), so the capture also records a description of it that a rebuilt DOM
 * can answer: the execution block it lived in plus its own row key. The element ref is plain data
 * held by the overlay manager, never reactive state.
 */

export interface FocusReturn {
  element: HTMLElement;
  /** `data-execution-id` of the block the element was in, if any. */
  executionId: string | null;
  /**
   * The element's own stable key: `data-focus-key`, else a listing row's `data-tree-row`, else a
   * grid / tile entry's `data-file-id`.
   */
  key: string | null;
  keyAttr: (typeof KEY_ATTRS)[number] | null;
}

/** Attributes that name an element stably across a re-render, most specific first. */
const KEY_ATTRS = ['data-focus-key', 'data-tree-row', 'data-file-id'] as const;

let origin: HTMLElement | null = null;

/**
 * Run `fn` (a menu item's action) with `opener` standing in for the focused element. A menu's
 * item has focus while its action runs, and the menu puts focus back on its opener only after —
 * so an overlay the action opens would otherwise record the menu item, which is about to vanish.
 */
export function withFocusOrigin<T>(opener: HTMLElement | null | undefined, fn: () => T): T {
  const previous = origin;
  origin = opener ?? null;
  try {
    return fn();
  } finally {
    origin = previous;
  }
}

/**
 * A layer of the overlay stack that sits over the terminal (viewer, editor, chat…). The terminal
 * itself is a layer of the same stack (`.overlay-layer.terminal-layer`) — and it is where every
 * opener lives, so excluding it rejected every row, block and command bar, and focus never came
 * back anywhere but the command input.
 */
export const OVER_TERMINAL_LAYER = '.overlay-layer:not(.terminal-layer)';

/** Elements focus must never return to: nothing, the page itself, or an overlay above the terminal. */
function isReturnable(el: Element | null): el is HTMLElement {
  if (!(el instanceof HTMLElement)) return false;
  if (el === document.body || el === document.documentElement) return false;
  return !el.closest(OVER_TERMINAL_LAYER);
}

/**
 * Describe what focus should return to: `explicit`, else a menu's opener (`withFocusOrigin`),
 * else whatever has focus now. Null when that is nothing worth returning to — the caller then
 * falls back to the terminal input.
 */
export function captureFocusReturn(explicit?: Element | null): FocusReturn | null {
  if (typeof document === 'undefined') return null;
  const el = [explicit ?? null, origin, document.activeElement].find(isReturnable) ?? null;
  return el ? describeFocusTarget(el) : null;
}

/**
 * Describe `el` so a rebuilt DOM can answer for it: the element itself, plus the execution block it
 * lived in and its own stable key. Also what the per-desktop focus memory keeps
 * (center-focus.svelte.ts).
 */
export function describeFocusTarget(el: HTMLElement): FocusReturn {
  let key: string | null = null;
  let keyAttr: FocusReturn['keyAttr'] = null;
  for (const attr of KEY_ATTRS) {
    const holder = el.closest<HTMLElement>(`[${attr}]`);
    if (holder) { key = holder.getAttribute(attr); keyAttr = attr; break; }
  }
  return {
    element: el,
    executionId: el.closest<HTMLElement>('[data-execution-id]')?.dataset.executionId ?? null,
    key,
    keyAttr,
  };
}

function cssString(value: string): string {
  return `"${value.replace(/["\\]/g, '\\$&')}"`;
}

/** The element `target` describes in the DOM as it is now: itself, or its rebuilt twin. */
export function resolveFocusReturn(target: FocusReturn | null, root?: ParentNode): HTMLElement | null {
  if (!target) return null;
  if (target.element.isConnected) return target.element;
  if (!target.key || !target.keyAttr) return null;
  root ??= document;
  const scope = target.executionId
    ? root.querySelector(`[data-execution-id=${cssString(target.executionId)}]`)
    : root;
  return scope?.querySelector<HTMLElement>(`[${target.keyAttr}=${cssString(target.key)}]`) ?? null;
}

/**
 * Put focus back on `target`, or its rebuilt twin. False when neither exists or it is hidden
 * (another desktop's) — the caller then focuses its fallback.
 */
export function restoreFocusReturn(target: FocusReturn | null): boolean {
  if (!target || typeof document === 'undefined') return false;
  const el = resolveFocusReturn(target);
  if (!el || !el.isConnected) return false;
  // A hidden desktop's DOM stays mounted: focusing into it would move the keyboard off screen.
  if (el.closest('.desktop-content.hidden')) return false;
  el.focus({ preventScroll: true });
  el.scrollIntoView?.({ block: 'nearest' });
  return document.activeElement === el;
}
