/**
 * The window's one panel for what asks and what is to be read: questions, cards and pages, from every terminal and host. One list on
 * top, the chosen item below it (NoticeColumn). It sits beside the desktops, or over them where there is no room (utils/notice-placement.ts), or popped out over
 * the window (utils/floating-rect.ts); there is one, whichever desktop is in front.
 *
 * What is held is which item is chosen, never the item: the panel reads it from its store every time, so a re-post with the same key
 * updates it live, and one that is withdrawn or dismissed is shown as such (`notices.gone`). A post's choice is kept as a preference
 * of the window, so a reload brings the panel back; other items are asked again by their hosts. Closing answers and dismisses nothing.
 *
 * Its width (at the side) and its place (popped out) are the user's, each remembered on its own. No width chosen: it fits what it
 * shows. The width is remembered per window, over a reload; a new window starts with the last one chosen anywhere.
 */
import { flushSync } from 'svelte';
import { send } from './messages';
import { loadUiPrefs } from './ui-prefs';
import { parseRect, type Rect } from '$lib/utils/floating-rect';
import { PANEL_MIN_WIDTH } from '$lib/utils/notice-placement';
import { captureFocusReturn, type FocusReturn } from '$lib/utils/focus-return';

/** What a desktop's own column was recorded as, before there was one panel: read once, then forgotten. */
export const NOTICE_COLUMN_KIND = 'notice';
export const NOTICE_COLUMN_PREF_SHOWN = 'noticeColumn.shown';
export const NOTICE_COLUMN_PREF_POPPED = 'noticeColumn.popped';
export const NOTICE_COLUMN_PREF_RECT = 'noticeColumn.rect';
export const NOTICE_COLUMN_PREF_WIDTH = 'noticeColumn.width';
export const NOTICE_COLUMN_MIN_WIDTH = PANEL_MIN_WIDTH;
/** More than any window: what a window allows is its own to say (`panelMaxWidth`). */
export const NOTICE_COLUMN_MAX_WIDTH = 6000;
/** What is stored for "as wide as its content wants" (a preference cannot be empty or unset once written). */
const FIT = 'fit';
/** What is stored for a closed panel, for the same reason. */
const CLOSED = 'closed';

export interface NoticeColumnRef {
  hostKey: string;
  noticeId: string;
  /** The project's window key, so the panel can lead back to the project's queue. */
  windowKey: string;
}

export const noticeColumnAttachmentId = (desktopId: string) => `notice-column:${desktopId}`;

export function clampNoticeColumnWidth(w: number): number {
  return Math.round(Math.min(NOTICE_COLUMN_MAX_WIDTH, Math.max(NOTICE_COLUMN_MIN_WIDTH, w)));
}

/** A stored width, or null: none chosen, so it fits its content. */
export function parseNoticeColumnWidth(value: string | null | undefined): number | null {
  if (value == null) return null;
  const w = parseInt(value, 10);
  return Number.isFinite(w) ? clampNoticeColumnWidth(w) : null;
}

/** This window's own width, kept over a reload. */
const windowWidth = {
  read(): string | null {
    try { return sessionStorage.getItem(NOTICE_COLUMN_PREF_WIDTH); } catch { return null; }
  },
  clear() {
    try { sessionStorage.removeItem(NOTICE_COLUMN_PREF_WIDTH); } catch { /* there was none */ }
  },
  write(value: string) {
    try { sessionStorage.setItem(NOTICE_COLUMN_PREF_WIDTH, value); } catch { /* the last one chosen anywhere is used then */ }
  }
};

/** A stored choice; null for `closed`, and for what is not one. */
function parseRef(value: string): NoticeColumnRef | null {
  try {
    return refOf(JSON.parse(value));
  } catch {
    return null;
  }
}

function refOf(payload: unknown): NoticeColumnRef | null {
  if (!payload || typeof payload !== 'object') return null;
  const p = payload as Record<string, unknown>;
  return typeof p.hostKey === 'string' && typeof p.noticeId === 'string' && p.noticeId
    ? { hostKey: p.hostKey, noticeId: p.noticeId, windowKey: typeof p.windowKey === 'string' ? p.windowKey : '' }
    : null;
}

/** The key of a question that is a surface (`questionsFrom` gives it the same). */
export const surfaceItemKey = (s: { ownerProcessId: string; id: string }): string => `surface:${s.ownerProcessId}:${s.id}`;
/** A post's key in the panel's list, and in the window's question round. */
export const postItemKey = (p: { hostKey: string; id: string }): string => `post:${p.hostKey}:${p.id}`;

function createNoticeColumnStore() {
  let ref = $state.raw<NoticeColumnRef | null>(null);
  /** The chosen item when it is no post (a surface, a terminal's prompt, a dialog's question): its key in the list. */
  let otherKey = $state<string | null>(null);
  let popped = $state(false);
  let rect = $state.raw<Rect | null>(null);
  let width = $state<number | null>(null);
  /** The user asked for the item: the keyboard goes into it. Counted, so asking twice is two requests. */
  let entered = $state(0);
  /** Not yet acted on by the panel, which may only be drawn after it. */
  let entering = false;
  let returnTo: FocusReturn | null = null;
  /** The stored values are asked for once, by the first panel mounted; what the user does before they land wins. */
  let asked = false;
  let loaded = false;
  const touched = new Set<string>();
  /** A desktop's old column, until the stored values say whether the panel already has a choice of its own. */
  let adopting: NoticeColumnRef | null = null;

  /** Shows an item that has a panel of its own; wired by the panel (NoticeFrame), for this store knows no desktops. */
  let showOut: ((item: { hostKey: string; id: string } | string) => boolean) | null = null;
  /** What is on screen was stored; the user has not asked for it here, and it has had no place beside the terminals yet. */
  let restored = $state(false);

  const save = (key: string, value: string) => send('ui:pref:set', { key, value });

  function choose(next: NoticeColumnRef | null, other: string | null = null) {
    touched.add(NOTICE_COLUMN_PREF_SHOWN);
    adopting = null;
    ref = next;
    otherKey = other;
    restored = false;
    save(NOTICE_COLUMN_PREF_SHOWN, next ? JSON.stringify(next) : CLOSED);
    // No flushSync: the panel's own effects choose the next item, and a flush inside a running one breaks Svelte 5.49
    // ("Cannot read properties of null (reading 'clear')", sveltejs/svelte#18948). Svelte draws this in the same task anyway.
  }

  function adopt() {
    if (!loaded || !adopting || touched.has(NOTICE_COLUMN_PREF_SHOWN)) return;
    choose(adopting);
    restored = ref !== null;
  }

  return {
    /** The post the panel shows, or undefined when it is closed or shows something that is no post. */
    get ref(): NoticeColumnRef | undefined {
      return ref ?? undefined;
    },
    /** The key of the item it shows when that is no post. */
    get otherKey(): string | null {
      return otherKey;
    },
    get isOpen(): boolean {
      return ref !== null || otherKey !== null;
    },
    /** The key of the item it shows, of either sort. */
    get shownKey(): string | null {
      return ref ? postItemKey({ hostKey: ref.hostKey, id: ref.noticeId }) : otherKey;
    },
    /** Whether the panel shows this post. */
    isShown(notice: { hostKey: string; id: string }): boolean {
      return !!ref && ref.hostKey === notice.hostKey && ref.noticeId === notice.id;
    },
    wireTakenOut(show: typeof showOut) {
      showOut = show;
    },
    /** What is shown was open when the window was last used: nobody opened it now. */
    get restored(): boolean {
      return restored;
    },
    /** What was stored has its place, over nothing: it is open like any other, and stays when the window gets narrow. */
    placed() {
      restored = false;
    },
    /**
     * Opens (or switches) the panel to a post. The keyboard stays where it is: `enter` moves it. False when the user has the post in a
     * panel of its own: that is brought to the front instead.
     */
    open(notice: { hostKey: string; id: string; windowKey: string }): boolean {
      if (ref?.hostKey === notice.hostKey && ref.noticeId === notice.id) {
        restored = false;
        return true;
      }
      if (showOut?.({ hostKey: notice.hostKey, id: notice.id })) return false;
      choose({ hostKey: notice.hostKey, noticeId: notice.id, windowKey: notice.windowKey });
      return true;
    },
    /** The same for an item that is no post, by its key in the list. */
    openOther(key: string): boolean {
      if (otherKey === key) {
        restored = false;
        return true;
      }
      if (showOut?.(key)) return false;
      choose(null, key);
      return true;
    },
    /** How often the user asked to go into the item on screen. */
    get entered(): number {
      return entered;
    },
    /**
     * The user chose the item: the keyboard goes into it, and back to where it was (`from`, else what has it now) when the panel
     * closes. Never called for what opens by itself.
     */
    enter(from?: HTMLElement | null) {
      const inside = !from && typeof document !== 'undefined' && !!document.activeElement?.closest('[data-testid="notice-column"]');
      if (!inside) returnTo = captureFocusReturn(from);
      restored = false;
      entering = true;
      entered++;
    },
    /** Whether the keyboard is to go in now; asked once per request. */
    takeEntry(): boolean {
      const now = entering;
      entering = false;
      return now;
    },
    /** Where the keyboard came from, once. */
    takeReturn(): FocusReturn | null {
      const back = returnTo;
      returnTo = null;
      return back;
    },
    /** Closes the panel, at the side or popped out. Nothing is answered; what was typed is kept with the item. */
    close() {
      if (ref || otherKey) choose(null);
    },
    /** Popped out over the window, or in its place at the side. */
    get popped(): boolean {
      return popped;
    },
    setPopped(on: boolean) {
      touched.add(NOTICE_COLUMN_PREF_POPPED);
      popped = on;
      save(NOTICE_COLUMN_PREF_POPPED, on ? 'yes' : 'no');
      flushSync();
    },
    /** Where the user put it when popped out, or null: never moved. It may be larger than the window is now (`fitRect`). */
    get rect(): Rect | null {
      return rect;
    },
    setRect(r: Rect | null, keep = true) {
      touched.add(NOTICE_COLUMN_PREF_RECT);
      rect = r;
      if (keep && r) save(NOTICE_COLUMN_PREF_RECT, JSON.stringify(r));
    },
    /**
     * A desktop's own column, from before there was one panel: opened when the user has not used the panel yet, and its record
     * goes either way, so it is read once.
     */
    restore(desktopId: string, attachments: ReadonlyArray<{ kind: string; payload?: unknown }>) {
      const row = attachments.find((a) => a.kind === NOTICE_COLUMN_KIND);
      if (!row) return;
      adopting ??= refOf(row.payload);
      send('desktop:forgetAttachment', { id: noticeColumnAttachmentId(desktopId) });
      adopt();
    },
    /** The width the user chose, or null: as wide as its content wants. */
    get width(): number | null {
      return width;
    },
    /** Reads what is stored of the panel, once per window. */
    load() {
      if (asked) return;
      asked = true;
      const own = windowWidth.read();
      if (own !== null && !touched.has(NOTICE_COLUMN_PREF_WIDTH)) {
        touched.add(NOTICE_COLUMN_PREF_WIDTH);
        width = parseNoticeColumnWidth(own);
      }
      const keys = [NOTICE_COLUMN_PREF_WIDTH, NOTICE_COLUMN_PREF_SHOWN, NOTICE_COLUMN_PREF_POPPED, NOTICE_COLUMN_PREF_RECT];
      void loadUiPrefs(keys, (key, value) => {
        if (touched.has(key)) return;
        if (key === NOTICE_COLUMN_PREF_WIDTH) width = parseNoticeColumnWidth(value);
        else if (key === NOTICE_COLUMN_PREF_POPPED) popped = value === 'yes';
        else if (key === NOTICE_COLUMN_PREF_RECT) rect = parseRect(value);
        else if (value !== null) {
          // The panel has a choice of its own, closed included: no desktop's old one is taken up.
          ref = parseRef(value);
          restored = ref !== null;
          touched.add(key);
        }
      }, { signal: new AbortController().signal, label: 'notice-column' }).then((complete) => {
        // Not every key answered: what is stored is not known, so nothing is written over it.
        loaded = complete;
        adopt();
      });
    },
    /** Sets the width at the side (clamped), or null to fit the content again; `keep` remembers it. */
    setWidth(w: number | null, keep = true) {
      touched.add(NOTICE_COLUMN_PREF_WIDTH);
      width = w === null ? null : clampNoticeColumnWidth(w);
      if (!keep) return;
      const value = width === null ? FIT : String(width);
      windowWidth.write(value);
      save(NOTICE_COLUMN_PREF_WIDTH, value);
    },
    /** Test seam. */
    reset() {
      ref = null;
      otherKey = null;
      popped = false;
      rect = null;
      width = null;
      windowWidth.clear();
      entered = 0;
      entering = false;
      restored = false;
      showOut = null;
      returnTo = null;
      asked = false;
      loaded = false;
      touched.clear();
      adopting = null;
    }
  };
}

export const noticeColumn = createNoticeColumnStore();
