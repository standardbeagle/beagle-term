import { describe, it, expect, beforeEach, vi } from 'vitest';

const mockSend = vi.hoisted(() => vi.fn());
vi.mock('./messages', () => ({ send: (...a: unknown[]) => mockSend(...a) }));
const mockLoadUiPrefs = vi.hoisted(() => vi.fn(async () => true));
vi.mock('./ui-prefs', () => ({ loadUiPrefs: (...a: unknown[]) => (mockLoadUiPrefs as (...x: unknown[]) => Promise<boolean>)(...a) }));

import {
  noticeColumn,
  noticeColumnAttachmentId,
  NOTICE_COLUMN_KIND,
  NOTICE_COLUMN_MAX_WIDTH,
  NOTICE_COLUMN_MIN_WIDTH,
  NOTICE_COLUMN_PREF_WIDTH,
  NOTICE_COLUMN_MAX_HEIGHT,
  NOTICE_COLUMN_MIN_HEIGHT,
  NOTICE_COLUMN_PREF_HEIGHT,
  parseNoticeColumnHeight,
  parseNoticeColumnWidth
} from './notice-column.svelte';

const n1 = { hostKey: 'local', id: 'n-1', windowKey: 'origin:github.com/acme/app' };
const n2 = { hostKey: 'u@widgetco:22', id: 'n-2', windowKey: 'folder:u@widgetco:22|/w/notes' };

describe('noticeColumn', () => {
  beforeEach(() => {
    noticeColumn.reset();
    mockSend.mockReset();
    mockLoadUiPrefs.mockReset();
    mockLoadUiPrefs.mockResolvedValue(true);
  });

  it('opens one column per desktop and records it as the desktop attachment — a binding, not the notice', () => {
    noticeColumn.open('d1', n1);
    expect(noticeColumn.refOf('d1')).toEqual({ hostKey: 'local', noticeId: 'n-1', windowKey: n1.windowKey });
    expect(noticeColumn.refOf('d2')).toBeUndefined();
    expect(mockSend).toHaveBeenCalledWith('desktop:recordAttachment', {
      desktopId: 'd1',
      id: noticeColumnAttachmentId('d1'),
      kind: NOTICE_COLUMN_KIND,
      payload: { hostKey: 'local', noticeId: 'n-1', windowKey: n1.windowKey }
    });
  });

  it('switches the one column to another notice rather than stacking a second, and re-opening the same writes nothing', () => {
    noticeColumn.open('d1', n1);
    noticeColumn.open('d1', n2);
    expect(noticeColumn.refOf('d1')?.noticeId).toBe('n-2');
    const records = mockSend.mock.calls.filter(([t]) => t === 'desktop:recordAttachment');
    // Same attachment id both times: an upsert of the one row.
    expect(records.map(([, p]) => (p as { id: string }).id)).toEqual([noticeColumnAttachmentId('d1'), noticeColumnAttachmentId('d1')]);
    mockSend.mockClear();
    noticeColumn.open('d1', n2);
    expect(mockSend).not.toHaveBeenCalled();
  });

  it('closes and forgets the attachment', () => {
    noticeColumn.open('d1', n1);
    noticeColumn.close('d1');
    expect(noticeColumn.refOf('d1')).toBeUndefined();
    expect(mockSend).toHaveBeenLastCalledWith('desktop:forgetAttachment', { id: noticeColumnAttachmentId('d1') });
    mockSend.mockClear();
    noticeColumn.close('d1');
    expect(mockSend).not.toHaveBeenCalled();
  });

  it("restores a desktop's recorded column without writing it back, and ignores a malformed row", () => {
    noticeColumn.restore('d1', [
      { kind: 'widget', payload: {} },
      { kind: NOTICE_COLUMN_KIND, payload: { hostKey: 'local', noticeId: 'n-1', windowKey: 'w' } }
    ]);
    expect(noticeColumn.refOf('d1')).toEqual({ hostKey: 'local', noticeId: 'n-1', windowKey: 'w' });
    noticeColumn.restore('d2', [{ kind: NOTICE_COLUMN_KIND, payload: { hostKey: 'local' } }]);
    expect(noticeColumn.refOf('d2')).toBeUndefined();
    // A restore without the row (closed in another window) closes it here.
    noticeColumn.restore('d1', []);
    expect(noticeColumn.refOf('d1')).toBeUndefined();
    expect(mockSend).not.toHaveBeenCalled();
  });

  it('clamps its width, saves it only when asked, and reads the stored width once', async () => {
    noticeColumn.setWidth(10, false);
    expect(noticeColumn.width).toBe(NOTICE_COLUMN_MIN_WIDTH);
    expect(mockSend).not.toHaveBeenCalled();
    noticeColumn.setWidth(5000);
    expect(noticeColumn.width).toBe(NOTICE_COLUMN_MAX_WIDTH);
    expect(mockSend).toHaveBeenCalledWith('ui:pref:set', { key: NOTICE_COLUMN_PREF_WIDTH, value: String(NOTICE_COLUMN_MAX_WIDTH) });

    noticeColumn.reset();
    mockLoadUiPrefs.mockImplementation((async (_keys: string[], onValue: (k: string, v: string | null) => void) => {
      onValue(NOTICE_COLUMN_PREF_WIDTH, '612');
      return true;
    }) as never);
    noticeColumn.loadSizes();
    noticeColumn.loadSizes();
    await Promise.resolve();
    expect(mockLoadUiPrefs).toHaveBeenCalledTimes(1);
    expect(noticeColumn.width).toBe(612);
  });

  it('keeps its height on top apart from its width: clamped, saved when asked, and given back to its content', async () => {
    expect(noticeColumn.height).toBeNull();
    noticeColumn.setHeight(10, false);
    expect(noticeColumn.height).toBe(NOTICE_COLUMN_MIN_HEIGHT);
    expect(mockSend).not.toHaveBeenCalled();
    noticeColumn.setHeight(5000);
    expect(mockSend).toHaveBeenLastCalledWith('ui:pref:set', { key: NOTICE_COLUMN_PREF_HEIGHT, value: String(NOTICE_COLUMN_MAX_HEIGHT) });
    noticeColumn.setHeight(null);
    expect(noticeColumn.height).toBeNull();
    const fit = mockSend.mock.lastCall![1] as { value: string };
    expect(parseNoticeColumnHeight(fit.value)).toBeNull();

    const stored = async (_keys: string[], onValue: (k: string, v: string | null) => void) => {
      onValue(NOTICE_COLUMN_PREF_WIDTH, '612');
      onValue(NOTICE_COLUMN_PREF_HEIGHT, '333');
      return true;
    };
    noticeColumn.reset();
    mockLoadUiPrefs.mockImplementation(stored as never);
    noticeColumn.loadSizes();
    expect([noticeColumn.width, noticeColumn.height]).toEqual([612, 333]);

    // A drag before the stored sizes land wins, for the size it set only.
    noticeColumn.reset();
    noticeColumn.setHeight(200);
    noticeColumn.loadSizes();
    expect([noticeColumn.width, noticeColumn.height]).toEqual([612, 200]);
  });

  it('parses a stored height defensively', () => {
    expect(parseNoticeColumnHeight(null)).toBeNull();
    expect(parseNoticeColumnHeight('tall')).toBeNull();
    expect(parseNoticeColumnHeight('20')).toBe(NOTICE_COLUMN_MIN_HEIGHT);
  });

  it('parses a stored width defensively', () => {
    expect(parseNoticeColumnWidth(null)).toBeNull();
    expect(parseNoticeColumnWidth('wide')).toBeNull();
    expect(parseNoticeColumnWidth('100')).toBe(NOTICE_COLUMN_MIN_WIDTH);
  });
});
