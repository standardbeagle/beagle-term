/**
 * The desktop's notice column: ONE notice, read beside the terminals (or above them, in a narrow or
 * portrait window: utils/notice-placement.ts) instead of in the rail's narrow queue. Opening another notice switches the column; it never stacks a second.
 *
 * What is held is the BINDING (which host, which notice id), never the notice: the column reads the
 * notice from the notices store every time, so a re-post with the same key (same id, replaced in
 * place) updates it live, and a withdrawn or dismissed one is shown as such from the store's record
 * of what left (`notices.gone`). Each desktop records its binding as a desktop attachment (kind
 * `notice`, one per desktop), so a reload brings the column back; a notice no longer on its host comes
 * back marked gone, never silently dropped.
 *
 * Its width (at the side) and its height (on top) are the user's, each one for every desktop and each
 * remembered on its own (`noticeColumn.width`, `noticeColumn.height` UI prefs). No height chosen: the
 * panel on top is as high as its content, up to a share of the room.
 */
import { flushSync } from 'svelte';
import { send } from './messages';
import { loadUiPrefs } from './ui-prefs';

export const NOTICE_COLUMN_KIND = 'notice';
export const NOTICE_COLUMN_PREF_WIDTH = 'noticeColumn.width';
export const NOTICE_COLUMN_DEFAULT_WIDTH = 460;
export const NOTICE_COLUMN_MIN_WIDTH = 300;
export const NOTICE_COLUMN_MAX_WIDTH = 960;
export const NOTICE_COLUMN_PREF_HEIGHT = 'noticeColumn.height';
export const NOTICE_COLUMN_MIN_HEIGHT = 140;
export const NOTICE_COLUMN_MAX_HEIGHT = 1200;
/** What is stored for "as high as its content" (a preference cannot be empty or unset once written). */
const FIT = 'fit';

export interface NoticeColumnRef {
  hostKey: string;
  noticeId: string;
  /** The project's window key, so the column can lead back to the project's queue. */
  windowKey: string;
}

export const noticeColumnAttachmentId = (desktopId: string) => `notice-column:${desktopId}`;

export function clampNoticeColumnWidth(w: number): number {
  return Math.round(Math.min(NOTICE_COLUMN_MAX_WIDTH, Math.max(NOTICE_COLUMN_MIN_WIDTH, w)));
}

/** A stored width, or null when it is not one. */
export function parseNoticeColumnWidth(value: string | null | undefined): number | null {
  if (value == null) return null;
  const w = parseInt(value, 10);
  return Number.isFinite(w) ? clampNoticeColumnWidth(w) : null;
}

export function clampNoticeColumnHeight(h: number): number {
  return Math.round(Math.min(NOTICE_COLUMN_MAX_HEIGHT, Math.max(NOTICE_COLUMN_MIN_HEIGHT, h)));
}

/** A stored height, or null: none chosen, so it fits its content. */
export function parseNoticeColumnHeight(value: string | null | undefined): number | null {
  if (value == null || value === FIT) return null;
  const h = parseInt(value, 10);
  return Number.isFinite(h) ? clampNoticeColumnHeight(h) : null;
}

function refOf(payload: unknown): NoticeColumnRef | null {
  if (!payload || typeof payload !== 'object') return null;
  const p = payload as Record<string, unknown>;
  return typeof p.hostKey === 'string' && typeof p.noticeId === 'string' && p.noticeId
    ? { hostKey: p.hostKey, noticeId: p.noticeId, windowKey: typeof p.windowKey === 'string' ? p.windowKey : '' }
    : null;
}

function createNoticeColumnStore() {
  let byDesktop = $state<Record<string, NoticeColumnRef>>({});
  let width = $state(NOTICE_COLUMN_DEFAULT_WIDTH);
  let height = $state<number | null>(null);
  /** The stored sizes are asked for once, by the first column shown; a drag before they land wins. */
  let sizesAsked = false;
  let widthDragged = false;
  let heightDragged = false;

  function persist(desktopId: string, ref: NoticeColumnRef | null) {
    const id = noticeColumnAttachmentId(desktopId);
    if (ref) send('desktop:recordAttachment', { desktopId, id, kind: NOTICE_COLUMN_KIND, payload: { ...ref } });
    else send('desktop:forgetAttachment', { id });
  }

  return {
    /** The notice a desktop's column shows, or undefined when it has none open. */
    refOf(desktopId: string): NoticeColumnRef | undefined {
      return byDesktop[desktopId];
    },
    /** Whether a desktop's column shows this notice. */
    isShown(desktopId: string | null | undefined, notice: { hostKey: string; id: string }): boolean {
      const r = desktopId ? byDesktop[desktopId] : undefined;
      return !!r && r.hostKey === notice.hostKey && r.noticeId === notice.id;
    },
    /** Opens (or switches) a desktop's column to a notice. */
    open(desktopId: string, notice: { hostKey: string; id: string; windowKey: string }) {
      const prior = byDesktop[desktopId];
      if (prior?.hostKey === notice.hostKey && prior.noticeId === notice.id) return;
      const ref = { hostKey: notice.hostKey, noticeId: notice.id, windowKey: notice.windowKey };
      byDesktop = { ...byDesktop, [desktopId]: ref };
      persist(desktopId, ref);
      flushSync();
    },
    close(desktopId: string) {
      if (!(desktopId in byDesktop)) return;
      const next = { ...byDesktop };
      delete next[desktopId];
      byDesktop = next;
      persist(desktopId, null);
      flushSync();
    },
    /** A desktop's recorded column, from its restored attachments. Nothing is written back. */
    restore(desktopId: string, attachments: ReadonlyArray<{ kind: string; payload?: unknown }>) {
      const row = attachments.find((a) => a.kind === NOTICE_COLUMN_KIND);
      const ref = row ? refOf(row.payload) : null;
      if (!ref) {
        if (!(desktopId in byDesktop)) return;
        const next = { ...byDesktop };
        delete next[desktopId];
        byDesktop = next;
      } else byDesktop = { ...byDesktop, [desktopId]: ref };
      flushSync();
    },
    get width(): number {
      return width;
    },
    /** The height the user chose for the panel on top, or null: as high as its content. */
    get height(): number | null {
      return height;
    },
    /** Reads the stored width and height, once per window. */
    loadSizes() {
      if (sizesAsked) return;
      sizesAsked = true;
      void loadUiPrefs([NOTICE_COLUMN_PREF_WIDTH, NOTICE_COLUMN_PREF_HEIGHT], (key, value) => {
        if (key === NOTICE_COLUMN_PREF_HEIGHT) {
          if (!heightDragged) height = parseNoticeColumnHeight(value);
          return;
        }
        const w = parseNoticeColumnWidth(value);
        if (w !== null && !widthDragged) width = w;
      }, { signal: new AbortController().signal, label: 'notice-column' });
    },
    /** Sets the column's width (clamped); `save` writes the preference. */
    setWidth(w: number, save = true) {
      widthDragged = true;
      width = clampNoticeColumnWidth(w);
      if (save) send('ui:pref:set', { key: NOTICE_COLUMN_PREF_WIDTH, value: String(width) });
    },
    /** Sets the height on top (clamped), or null to fit the content again; `save` writes the preference. */
    setHeight(h: number | null, save = true) {
      heightDragged = true;
      height = h === null ? null : clampNoticeColumnHeight(h);
      if (save) send('ui:pref:set', { key: NOTICE_COLUMN_PREF_HEIGHT, value: height === null ? FIT : String(height) });
    },
    /** Test seam. */
    reset() {
      byDesktop = {};
      width = NOTICE_COLUMN_DEFAULT_WIDTH;
      height = null;
      sizesAsked = false;
      widthDragged = false;
      heightDragged = false;
    }
  };
}

export const noticeColumn = createNoticeColumnStore();
