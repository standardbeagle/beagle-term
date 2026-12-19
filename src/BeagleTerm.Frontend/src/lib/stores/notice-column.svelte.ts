/**
 * The desktop's notice column: ONE notice, read beside the terminals in a full-height column instead
 * of the rail's narrow queue. Opening another notice switches the column; it never stacks a second.
 *
 * What is held is the BINDING (which host, which notice id), never the notice: the column reads the
 * notice from the notices store every time, so a re-post with the same key (same id, replaced in
 * place) updates it live, and a withdrawn or dismissed one is shown as such from the store's record
 * of what left (`notices.gone`). Each desktop records its binding as a desktop attachment (kind
 * `notice`, one per desktop), so a reload brings the column back; a notice no longer on its host comes
 * back marked gone, never silently dropped.
 *
 * Its width is the user's, one for every desktop (`noticeColumn.width` UI pref).
 */
import { flushSync } from 'svelte';
import { send } from './messages';
import { loadUiPrefs } from './ui-prefs';

export const NOTICE_COLUMN_KIND = 'notice';
export const NOTICE_COLUMN_PREF_WIDTH = 'noticeColumn.width';
export const NOTICE_COLUMN_DEFAULT_WIDTH = 460;
export const NOTICE_COLUMN_MIN_WIDTH = 300;
export const NOTICE_COLUMN_MAX_WIDTH = 960;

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
  /** The stored width is asked for once, by the first column shown; a drag before it lands wins. */
  let widthAsked = false;
  let widthDragged = false;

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
    /** Reads the stored width, once per window. */
    loadWidth() {
      if (widthAsked) return;
      widthAsked = true;
      void loadUiPrefs([NOTICE_COLUMN_PREF_WIDTH], (_key, value) => {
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
    /** Test seam. */
    reset() {
      byDesktop = {};
      width = NOTICE_COLUMN_DEFAULT_WIDTH;
      widthAsked = false;
      widthDragged = false;
    }
  };
}

export const noticeColumn = createNoticeColumnStore();
