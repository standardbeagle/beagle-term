/**
 * The listing's two popovers, one controller for every render mode so they open the same way
 * everywhere:
 *
 *   peek — a details card. Mouse: rest on a name (PEEK_DELAY_MS). Keyboard: rest on an entry
 *          reached by keyboard (focus-visible, FOCUS_PEEK_DELAY_MS). Read-only, hover-able, never
 *          takes focus; Escape dismisses it. "Details" in the menu opens it PINNED: a dialog with
 *          focus inside and a close button.
 *   menu — an action menu. Mouse: right-click. Keyboard: the Menu key or Shift+F10. Touch:
 *          long-press, or the ⋯ button. A touch opens it as a bottom sheet with large targets.
 *
 * Positions are viewport coordinates; the popovers render in a portal on `document.body` so no
 * scrolling ancestor clips them.
 */
import type { FileEntry } from './file-entry';
import { keybindingsStore } from '$lib/stores/keybindings.svelte';

export const PEEK_DELAY_MS = 550;
export const FOCUS_PEEK_DELAY_MS = 750;
export const PEEK_HIDE_MS = 160;

export interface Anchor { x: number; y: number; /** Bottom of the anchor, to place below it. */ bottom: number; left: number }

export interface MenuState { entry: FileEntry; anchor: Anchor; sheet: boolean }
export interface PeekState { entry: FileEntry; anchor: Anchor; pinned: boolean; sheet: boolean }

function anchorOf(target: Element | { x: number; y: number }): Anchor {
  if ('getBoundingClientRect' in target) {
    const r = target.getBoundingClientRect();
    return { x: r.left, y: r.top, bottom: r.bottom, left: r.left };
  }
  return { x: target.x, y: target.y, bottom: target.y, left: target.x };
}

function prefersSheet(): boolean {
  try {
    return typeof matchMedia === 'function' && matchMedia('(pointer: coarse)').matches && !matchMedia('(any-pointer: fine)').matches;
  } catch {
    return false;
  }
}

export class FilePopovers {
  // Raw: always replaced whole, and an entry handed to a row action must be the listing's own
  // object, not a proxy of it (see overlay-manager's `_activeOverlay` for what a proxy did there).
  menu = $state.raw<MenuState | null>(null);
  peek = $state.raw<PeekState | null>(null);

  /** The pointer that last pressed inside the listing: decides sheet vs. menu. */
  lastPointer: string = 'mouse';
  #returnFocus: HTMLElement | null = null;
  #peekTimer: ReturnType<typeof setTimeout> | null = null;
  #hideTimer: ReturnType<typeof setTimeout> | null = null;
  #destroyed = false;

  /** Track it from the listing root's `pointerdown`. */
  notePointer(ev: PointerEvent): void {
    this.lastPointer = ev.pointerType || 'mouse';
  }

  #touchLike(): boolean {
    return this.lastPointer === 'touch' || this.lastPointer === 'pen' || prefersSheet();
  }

  #clearTimers(): void {
    if (this.#peekTimer !== null) clearTimeout(this.#peekTimer);
    if (this.#hideTimer !== null) clearTimeout(this.#hideTimer);
    this.#peekTimer = this.#hideTimer = null;
  }

  // ---- menu ---------------------------------------------------------------------------------

  openMenu(entry: FileEntry, at: Element | { x: number; y: number }, opener?: HTMLElement | null): void {
    if (this.#destroyed) return;
    this.#clearTimers();
    this.peek = null;
    this.#returnFocus = opener ?? (document.activeElement as HTMLElement | null);
    this.menu = { entry, anchor: anchorOf(at), sheet: this.#touchLike() };
  }

  /** What the open menu returns focus to: the entry it was opened from. */
  get opener(): HTMLElement | null {
    return this.menu ? this.#returnFocus : null;
  }

  closeMenu(restoreFocus = true): void {
    if (!this.menu) return;
    this.menu = null;
    if (restoreFocus) this.#restore();
  }

  #restore(): void {
    const el = this.#returnFocus;
    this.#returnFocus = null;
    if (el && el.isConnected) requestAnimationFrame(() => el.focus({ preventScroll: true }));
  }

  /** Right-click / long-press on an entry. */
  onContextMenu(ev: MouseEvent, entry: FileEntry, opener?: HTMLElement | null): void {
    ev.preventDefault();
    ev.stopPropagation();
    const pointerType = (ev as PointerEvent).pointerType;
    if (pointerType) this.lastPointer = pointerType;
    // A keyboard-generated contextmenu reports (0,0): anchor it to the element instead.
    const fromKeyboard = ev.clientX === 0 && ev.clientY === 0;
    const target = opener ?? (ev.currentTarget as HTMLElement);
    this.openMenu(entry, fromKeyboard ? target : { x: ev.clientX, y: ev.clientY }, target);
  }

  /**
   * The action-menu keys (`tree:menu`: `.`, Ctrl+., the Menu key, Shift+F10), from an entry's
   * keydown. True when handled. Every render mode calls this before its own navigation keys.
   */
  onMenuKey(ev: KeyboardEvent, entry: FileEntry, el: HTMLElement): boolean {
    if (keybindingsStore.matchTreeAction(ev) !== 'tree:menu') return false;
    ev.preventDefault();
    ev.stopPropagation();
    this.lastPointer = 'keyboard';
    this.openMenu(entry, el, el);
    return true;
  }

  // ---- peek ---------------------------------------------------------------------------------

  /** A pointer rested on an entry. Only a mouse peeks: a touch has no hover to rest with. */
  hoverStart(ev: PointerEvent, entry: FileEntry, el: HTMLElement): void {
    if (ev.pointerType !== 'mouse' || this.menu || this.peek?.pinned) return;
    if (this.#hideTimer !== null) { clearTimeout(this.#hideTimer); this.#hideTimer = null; }
    if (this.peek && this.peek.entry.id === entry.id) return;
    if (this.#peekTimer !== null) clearTimeout(this.#peekTimer);
    // Moving from one name to the next while a card is up swaps at once, like a tooltip row.
    const delay = this.peek ? 60 : PEEK_DELAY_MS;
    this.#peekTimer = setTimeout(() => {
      this.#peekTimer = null;
      if (this.#destroyed || this.menu || !el.isConnected) return;
      this.peek = { entry, anchor: anchorOf(el), pinned: false, sheet: false };
    }, delay);
  }

  hoverEnd(): void {
    if (this.#peekTimer !== null) { clearTimeout(this.#peekTimer); this.#peekTimer = null; }
    if (!this.peek || this.peek.pinned) return;
    if (this.#hideTimer !== null) clearTimeout(this.#hideTimer);
    this.#hideTimer = setTimeout(() => {
      this.#hideTimer = null;
      if (this.peek && !this.peek.pinned) this.peek = null;
    }, PEEK_HIDE_MS);
  }

  /** The pointer reached the card itself: keep it. */
  holdPeek(): void {
    if (this.#hideTimer !== null) { clearTimeout(this.#hideTimer); this.#hideTimer = null; }
  }

  /** An entry got keyboard focus: peek after a rest, never for a click-focus. */
  focusStart(entry: FileEntry, el: HTMLElement, anchorEl?: HTMLElement | null): void {
    if (this.menu || this.peek?.pinned) return;
    let keyboard = false;
    try { keyboard = el.matches(':focus-visible'); } catch { keyboard = false; }
    if (!keyboard) return;
    if (this.#peekTimer !== null) clearTimeout(this.#peekTimer);
    if (this.peek && this.peek.entry.id !== entry.id) this.peek = null;
    this.#peekTimer = setTimeout(() => {
      this.#peekTimer = null;
      if (this.#destroyed || this.menu || document.activeElement !== el) return;
      this.peek = { entry, anchor: anchorOf(anchorEl ?? el), pinned: false, sheet: false };
    }, FOCUS_PEEK_DELAY_MS);
  }

  focusEnd(): void {
    if (this.#peekTimer !== null) { clearTimeout(this.#peekTimer); this.#peekTimer = null; }
    if (this.peek && !this.peek.pinned) this.peek = null;
  }

  /** "Details" from the menu: the card as a dialog that stays until dismissed. */
  pinPeek(entry: FileEntry, anchor?: Anchor): void {
    this.#clearTimers();
    const from = anchor ?? this.menu?.anchor ?? { x: 40, y: 40, bottom: 40, left: 40 };
    const sheet = this.menu?.sheet ?? this.#touchLike();
    this.menu = null;
    this.peek = { entry, anchor: from, pinned: true, sheet };
  }

  closePeek(restoreFocus = false): void {
    if (!this.peek) return;
    const wasPinned = this.peek.pinned;
    this.peek = null;
    if (restoreFocus && wasPinned) this.#restore();
  }

  /** Escape anywhere in the listing: the topmost popover goes. True when one did. */
  dismiss(): boolean {
    if (this.menu) { this.closeMenu(true); return true; }
    if (this.peek) { this.closePeek(true); return true; }
    return false;
  }

  /** Scrolling moves the anchor out from under a popover: an unpinned one goes. */
  onScroll(): void {
    if (this.peek && !this.peek.pinned) this.peek = null;
    if (this.#peekTimer !== null) { clearTimeout(this.#peekTimer); this.#peekTimer = null; }
  }

  destroy(): void {
    this.#destroyed = true;
    this.#clearTimers();
    this.menu = null;
    this.peek = null;
  }
}
