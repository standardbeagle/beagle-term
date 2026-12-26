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
  NOTICE_COLUMN_PREF_POPPED,
  NOTICE_COLUMN_PREF_RECT,
  NOTICE_COLUMN_PREF_SHOWN,
  NOTICE_COLUMN_PREF_WIDTH,
  parseNoticeColumnWidth,
  postItemKey,
  surfaceItemKey
} from './notice-column.svelte';

const n1 = { hostKey: 'local', id: 'n-1', windowKey: 'origin:github.com/acme/app' };
const n2 = { hostKey: 'u@widgetco:22', id: 'n-2', windowKey: 'folder:u@widgetco:22|/w/notes' };

describe('noticeColumn', () => {
  beforeEach(() => {
    noticeColumn.reset();
    if (typeof sessionStorage !== 'undefined') sessionStorage.clear();
    mockSend.mockReset();
    mockLoadUiPrefs.mockReset();
    mockLoadUiPrefs.mockResolvedValue(true);
  });

  const lastSaved = (key: string) => mockSend.mock.calls.filter(([type, p]) => type === 'ui:pref:set' && (p as { key: string }).key === key).at(-1)?.[1]?.value;
  /** What is stored, answered in one go; `complete` false when not every key was. */
  const stored = (values: Record<string, string | null>, complete = true) =>
    mockLoadUiPrefs.mockImplementation((async (keys: string[], onValue: (k: string, v: string | null) => void) => {
      for (const k of keys) if (k in values) onValue(k, values[k]);
      return complete;
    }) as never);
  const loaded = async () => {
    noticeColumn.load();
    await new Promise((done) => setTimeout(done, 0));
  };
  const row = (noticeId: string) => [{ kind: 'widget', payload: {} }, { kind: NOTICE_COLUMN_KIND, payload: { hostKey: 'local', noticeId, windowKey: 'w' } }];

  it('is one panel: another item takes the place of the one shown, and the same one again writes nothing', () => {
    noticeColumn.open(n1);
    expect(noticeColumn.ref).toEqual({ hostKey: 'local', noticeId: 'n-1', windowKey: n1.windowKey });
    noticeColumn.open(n2);
    expect(noticeColumn.isShown(n1)).toBe(false);
    expect(noticeColumn.isShown(n2)).toBe(true);
    expect(noticeColumn.shownKey).toBe(postItemKey(n2));
    mockSend.mockClear();
    noticeColumn.open(n2);
    expect(mockSend).not.toHaveBeenCalled();

    noticeColumn.openOther(surfaceItemKey({ ownerProcessId: 'p1', id: 's1' }));
    expect(noticeColumn.ref).toBeUndefined();
    expect(noticeColumn.shownKey).toBe('surface:p1:s1');
    noticeColumn.open(n1);
    expect(noticeColumn.otherKey).toBeNull();
  });

  it('tells what was open the last time from what was opened now', async () => {
    stored({ [NOTICE_COLUMN_PREF_SHOWN]: JSON.stringify({ hostKey: 'local', noticeId: 'n-1', windowKey: 'w' }) });
    await loaded();
    expect(noticeColumn.isShown(n1)).toBe(true);
    expect(noticeColumn.restored).toBe(true);
    noticeColumn.open(n2);
    expect(noticeColumn.restored).toBe(false);
  });

  it.each([['asked for again', () => noticeColumn.open(n1)], ['gone into', () => noticeColumn.enter()], ['placed beside the terminals', () => noticeColumn.placed()]])(
    'what was open the last time is open like any other once it was %s', async (_how, act) => {
      stored({ [NOTICE_COLUMN_PREF_SHOWN]: JSON.stringify({ hostKey: 'local', noticeId: 'n-1', windowKey: 'w' }) });
      await loaded();
      expect(noticeColumn.restored).toBe(true);
      act();
      expect(noticeColumn.restored).toBe(false);
      expect(noticeColumn.isShown(n1)).toBe(true);
    });

  it('opens without asking for the keyboard, which only `enter` does', () => {
    noticeColumn.open(n1);
    noticeColumn.openOther('surface:p1:s1');
    expect(noticeColumn.entered).toBe(0);
    noticeColumn.enter();
    expect(noticeColumn.entered).toBe(1);
  });

  it('comes back after a reload with its post, popped out where it was, and stays closed once closed', async () => {
    noticeColumn.open(n1);
    noticeColumn.setPopped(true);
    noticeColumn.setRect({ left: 10, top: 20, width: 400, height: 300 });
    const kept = Object.fromEntries([NOTICE_COLUMN_PREF_SHOWN, NOTICE_COLUMN_PREF_POPPED, NOTICE_COLUMN_PREF_RECT].map((k) => [k, lastSaved(k)]));
    noticeColumn.reset();
    stored(kept);
    await loaded();
    expect(noticeColumn.isShown(n1)).toBe(true);
    expect(noticeColumn.popped).toBe(true);
    expect(noticeColumn.rect).toEqual({ left: 10, top: 20, width: 400, height: 300 });

    noticeColumn.close();
    const shown = lastSaved(NOTICE_COLUMN_PREF_SHOWN);
    noticeColumn.reset();
    stored({ [NOTICE_COLUMN_PREF_SHOWN]: shown });
    await loaded();
    expect(noticeColumn.isOpen).toBe(false);
  });

  it('what the user opened before the stored choice arrived stays', async () => {
    noticeColumn.open(n2);
    stored({ [NOTICE_COLUMN_PREF_SHOWN]: JSON.stringify({ hostKey: 'local', noticeId: 'n-1', windowKey: '' }) });
    await loaded();
    expect(noticeColumn.isShown(n2)).toBe(true);
  });

  it("takes up a desktop's old column once, and forgets its record", async () => {
    stored({ [NOTICE_COLUMN_PREF_SHOWN]: null });
    noticeColumn.restore('d1', row('n-1'));
    expect(noticeColumn.isOpen).toBe(false);
    expect(mockSend).toHaveBeenCalledWith('desktop:forgetAttachment', { id: noticeColumnAttachmentId('d1') });
    await loaded();
    expect(noticeColumn.ref?.noticeId).toBe('n-1');
    noticeColumn.restore('d2', row('n-2'));
    expect(noticeColumn.ref?.noticeId).toBe('n-1');
  });

  it.each([
    ['the panel was closed by the user', { [NOTICE_COLUMN_PREF_SHOWN]: 'closed' }, true],
    ['what is stored could not be read', {}, false]
  ])("leaves a desktop's old column closed when %s", async (_why, values, complete) => {
    stored(values, complete);
    noticeColumn.restore('d1', row('n-1'));
    await loaded();
    expect(noticeColumn.isOpen).toBe(false);
  });

  it('clamps its width, saves it only when asked, and reads the stored width once', async () => {
    noticeColumn.setWidth(10, false);
    expect(noticeColumn.width).toBe(NOTICE_COLUMN_MIN_WIDTH);
    expect(mockSend).not.toHaveBeenCalled();
    noticeColumn.setWidth(50_000);
    expect(noticeColumn.width).toBe(NOTICE_COLUMN_MAX_WIDTH);
    expect(mockSend).toHaveBeenCalledWith('ui:pref:set', { key: NOTICE_COLUMN_PREF_WIDTH, value: String(NOTICE_COLUMN_MAX_WIDTH) });

    noticeColumn.reset();
    mockLoadUiPrefs.mockImplementation((async (_keys: string[], onValue: (k: string, v: string | null) => void) => {
      onValue(NOTICE_COLUMN_PREF_WIDTH, '612');
      return true;
    }) as never);
    noticeColumn.load();
    noticeColumn.load();
    await Promise.resolve();
    expect(mockLoadUiPrefs).toHaveBeenCalledTimes(1);
    expect(noticeColumn.width).toBe(612);
  });

  it('fits its content until a width is chosen, and again after', async () => {
    expect(noticeColumn.width).toBeNull();
    noticeColumn.setWidth(700);
    noticeColumn.setWidth(null);
    expect(noticeColumn.width).toBeNull();
    const fit = mockSend.mock.lastCall![1] as { value: string };
    expect(parseNoticeColumnWidth(fit.value)).toBeNull();
  });

  it("a window's own width wins over the one last chosen in another", async () => {
    const kept = new Map<string, string>();
    vi.stubGlobal('sessionStorage', { getItem: (k: string) => kept.get(k) ?? null, setItem: (k: string, v: string) => void kept.set(k, v) });
    try {
      stored({ [NOTICE_COLUMN_PREF_WIDTH]: '900' });
      noticeColumn.setWidth(500);
      noticeColumn.reset();
      await loaded();
      expect(noticeColumn.width).toBe(500);
      noticeColumn.setWidth(null);
      noticeColumn.reset();
      await loaded();
      expect(noticeColumn.width).toBeNull();
      kept.clear();
      noticeColumn.reset();
      await loaded();
      expect(noticeColumn.width).toBe(900);
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('parses a stored width defensively', () => {
    expect(parseNoticeColumnWidth(null)).toBeNull();
    expect(parseNoticeColumnWidth('wide')).toBeNull();
    expect(parseNoticeColumnWidth('100')).toBe(NOTICE_COLUMN_MIN_WIDTH);
  });
});
