import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => {
      handlers.get(type)?.delete(handler);
    };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

import { dockStore, DOCK_DEFAULT_WIDTH, DOCK_MIN_WIDTH, DOCK_MAX_WIDTH } from './dock.svelte';
import { DEFAULT_RPC_TIMEOUT_MS } from './rpc';

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

/** The correlation id of the most recent `ui:pref:get` for a key. */
function getId(key: string): string {
  const call = mockSend.mock.calls.findLast(
    ([type, p]) => type === 'ui:pref:get' && (p as { key: string }).key === key
  );
  return (call![1] as { correlationId: string }).correlationId;
}

/** Answer one pref get, correlated, and let the reply settle. */
async function reply(key: string, value: string | null) {
  emit('ui:pref:value', { key, value, correlationId: getId(key) });
  await vi.advanceTimersByTimeAsync(0);
}

/** Reply to every pref get, which is what flips the store into "loaded". */
async function completeLoad(docked: Record<string, string[]> | null = null, hidden: string | null = null, tasksColumn: string | null = null, work: string | null = null, views: string | null = null) {
  await reply('dock.docked', docked ? JSON.stringify(docked) : null);
  await reply('dock.width', null);
  await reply('dock.collapsed', null);
  await reply('dock.hidden', hidden);
  await reply('dock.columnWidths', null);
  await reply('dock.collapsedColumns', null);
  await reply('dock.backgroundColumn', tasksColumn);
  await reply('dock.backgroundWork', work);
  await reply('dock.itemViews', views);
  await reply('dock.view', null);
  await reply('dock.hiddenColumns', null);
}

function setCalls(key: string) {
  return mockSend.mock.calls.filter(
    (c) => c[0] === 'ui:pref:set' && (c[1] as { key: string }).key === key
  );
}

beforeEach(() => {
  vi.useFakeTimers();
  dockStore.cleanup();
  handlers.clear();
  mockSend.mockClear();
});

afterEach(() => {
  dockStore.cleanup();
  vi.useRealTimers();
});

describe('dockStore', () => {
  it('docks and undocks a process, scoped to its desktop', async () => {
    dockStore.initialize();
    await completeLoad();

    dockStore.dock('d1', 'p1');
    dockStore.dock('d2', 'p2');

    expect(dockStore.dockedFor('d1')).toEqual(['p1']);
    expect(dockStore.dockedFor('d2')).toEqual(['p2']);
    expect(dockStore.isDocked('d1', 'p2')).toBe(false);

    dockStore.undock('d1', 'p1');
    expect(dockStore.dockedFor('d1')).toEqual([]);
    // The other desktop is untouched.
    expect(dockStore.dockedFor('d2')).toEqual(['p2']);
  });

  it('keeps dock order and ignores a duplicate dock', async () => {
    dockStore.initialize();
    await completeLoad();

    dockStore.dock('d1', 'a');
    dockStore.dock('d1', 'b');
    dockStore.dock('d1', 'a');

    expect(dockStore.dockedFor('d1')).toEqual(['a', 'b']);
  });

  it('does not persist before the stored values have arrived', async () => {
    dockStore.initialize();

    // A dock BEFORE the load completes must not write — that would race the in-flight
    // reads and overwrite the stored rail with a half-built one.
    dockStore.dock('d1', 'p1');
    expect(setCalls('dock.docked')).toHaveLength(0);

    await completeLoad();
    dockStore.dock('d1', 'p2');
    expect(setCalls('dock.docked').length).toBeGreaterThan(0);
  });

  it('restores a persisted rail', async () => {
    dockStore.initialize();
    await completeLoad({ d1: ['p1', 'p2'] });

    expect(dockStore.dockedFor('d1')).toEqual(['p1', 'p2']);
  });

  it('treats a corrupt stored value as an empty rail rather than throwing', async () => {
    dockStore.initialize();
    await expect((async () => {
      await reply('dock.docked', '{not json');
      await reply('dock.width', null);
      await reply('dock.collapsed', null);
    })()).resolves.toBeUndefined();

    expect(dockStore.dockedFor('d1')).toEqual([]);
  });

  it('reorder takes the user\'s order, keeps what it left out, and saves it', async () => {
    dockStore.initialize();
    await completeLoad({ d1: ['a', 'b', 'c'] });

    dockStore.reorder('d1', ['c', 'stranger', 'a', 'c']);

    expect(dockStore.dockedFor('d1')).toEqual(['c', 'a', 'b']);
    const saved = setCalls('dock.docked').at(-1)?.[1] as { value: string } | undefined;
    expect(JSON.parse(saved!.value)).toEqual({ d1: ['c', 'a', 'b'] });
  });

  it('reconcile drops ids whose process is gone but keeps the rest', async () => {
    dockStore.initialize();
    await completeLoad({ d1: ['gone', 'alive'] });

    dockStore.reconcile('d1', ['alive']);

    expect(dockStore.dockedFor('d1')).toEqual(['alive']);
  });

  it('reconcile keeps an exited-but-still-present process docked', async () => {
    dockStore.initialize();
    await completeLoad({ d1: ['exited-but-listed'] });

    // Exited processes remain in the desktop's process list; the rail is where the user
    // notices the outcome, so reconcile must not treat "exited" as "gone".
    dockStore.reconcile('d1', ['exited-but-listed']);

    expect(dockStore.dockedFor('d1')).toEqual(['exited-but-listed']);
  });

  it('reconcile does not write when nothing changed', async () => {
    dockStore.initialize();
    await completeLoad({ d1: ['a'] });
    mockSend.mockClear();

    dockStore.reconcile('d1', ['a']);

    expect(setCalls('dock.docked')).toHaveLength(0);
  });

  it('clamps width and resets to the default', async () => {
    dockStore.initialize();
    await completeLoad();

    dockStore.setWidth(10_000);
    expect(dockStore.width).toBe(DOCK_MAX_WIDTH);

    dockStore.setWidth(1);
    expect(dockStore.width).toBe(DOCK_MIN_WIDTH);

    dockStore.resetWidth();
    expect(dockStore.width).toBe(DOCK_DEFAULT_WIDTH);
  });

  it('forgetDesktop clears only that desktop', async () => {
    dockStore.initialize();
    await completeLoad({ d1: ['p1'], d2: ['p2'] });

    dockStore.forgetDesktop('d1');

    expect(dockStore.dockedFor('d1')).toEqual([]);
    expect(dockStore.dockedFor('d2')).toEqual(['p2']);
  });

  it('toggle flips both ways', async () => {
    dockStore.initialize();
    await completeLoad();

    dockStore.toggle('d1', 'p1');
    expect(dockStore.isDocked('d1', 'p1')).toBe(true);

    dockStore.toggle('d1', 'p1');
    expect(dockStore.isDocked('d1', 'p1')).toBe(false);
  });

  it('still saves after a pref reply is lost — the missing key keeps its default', async () => {
    dockStore.initialize();
    await reply('dock.docked', JSON.stringify({ d1: ['p1'] }));
    await reply('dock.width', '300');
    // dock.collapsed never answers.

    dockStore.dock('d1', 'p2');
    expect(setCalls('dock.docked')).toHaveLength(0);

    await vi.advanceTimersByTimeAsync(DEFAULT_RPC_TIMEOUT_MS + 1);

    expect(dockStore.collapsed).toBe(false);
    expect(dockStore.width).toBe(300);
    dockStore.dock('d1', 'p3');
    const writes = setCalls('dock.docked');
    expect(writes.length).toBeGreaterThan(0);
    expect(JSON.parse((writes.at(-1)![1] as { value: string }).value)).toEqual({ d1: ['p1', 'p2', 'p3'] });
  });

  it('still saves after a pref read fails', async () => {
    dockStore.initialize();
    emit('ui:pref:error', { error: 'db locked', correlationId: getId('dock.docked') });
    await reply('dock.width', null);
    await reply('dock.collapsed', null);
    await reply('dock.hidden', null);
    await reply('dock.columnWidths', null);
    await reply('dock.collapsedColumns', null);
    await reply('dock.backgroundColumn', null);
    await reply('dock.backgroundWork', null);
    await reply('dock.itemViews', null);
    await reply('dock.view', null);
    await reply('dock.hiddenColumns', null);

    dockStore.setCollapsed(true);
    expect(setCalls('dock.collapsed').length).toBeGreaterThan(0);
  });

  it('ignores replies that land after cleanup', async () => {
    dockStore.initialize();
    const id = getId('dock.docked');
    dockStore.cleanup();

    emit('ui:pref:value', { key: 'dock.docked', value: JSON.stringify({ d1: ['late'] }), correlationId: id });
    await vi.advanceTimersByTimeAsync(0);

    expect(dockStore.dockedFor('d1')).toEqual([]);
  });
});

/**
 * The dock absorbed the "Background Tasks" panel, so it is the one rail for work running out of
 * the way: it shows itself when it holds something and the status bar toggles it. Put away, it
 * stays away until the user asks for it — new work, a restore or an agent's dock never brings it back.
 */
describe('dockStore visibility', () => {
  it('is on screen for what the user put there (docked, tasks), and off when that is empty', () => {
    expect(dockStore.visible).toBe(false);
    dockStore.setContentCount(2, 'd1', 1);
    expect(dockStore.visible).toBe(true);
    dockStore.setContentCount(0, 'd1', 0);
    expect(dockStore.visible).toBe(false);
  });

  it('background work coming and going never shows or hides the rail: it is counted, not drawn', () => {
    // "When a process goes back to the cli flow the Background column drops back in": the rail
    // followed every count change. Only the user's own acts bring it out or put it away.
    for (const n of [1, 0, 3, 0, 2]) {
      dockStore.setContentCount(n, 'd1', 0, n);
      expect(dockStore.visible).toBe(false);
      expect(dockStore.contentCount).toBe(n);
      expect(dockStore.backgroundItems).toBe(n);
    }
    dockStore.setContentCount(1, 'd1', 1, 0);
    expect(dockStore.visible).toBe(true);
    for (const n of [1, 0, 4, 0]) {
      dockStore.setContentCount(1 + n, 'd1', 1, n);
      expect(dockStore.visible).toBe(true);
    }
  });

  it('the toggle opens an empty rail, and puts away a full one', () => {
    dockStore.toggleVisible();
    expect(dockStore.visible).toBe(true);
    dockStore.toggleVisible();
    expect(dockStore.visible).toBe(false);
    dockStore.toggleVisible();
    expect(dockStore.visible).toBe(true);
  });

  it('put away, it stays away however much work arrives, on this desktop or another', () => {
    dockStore.setContentCount(1, 'd1');
    dockStore.hide();
    expect(dockStore.visible).toBe(false);
    expect(dockStore.hidden).toBe(true);
    dockStore.setContentCount(2, 'd1', 1);
    dockStore.setContentCount(0, 'd1');
    dockStore.setContentCount(4, 'd1', 2);
    dockStore.setContentCount(3, 'd2', 1);
    expect(dockStore.visible).toBe(false);
    // Still counted: the status bar's DOCK says there is something there.
    expect(dockStore.contentCount).toBe(3);
    dockStore.toggleVisible();
    expect(dockStore.visible).toBe(true);
  });

  it('a restore or another window docking something does not bring a hidden rail back', () => {
    dockStore.setContentCount(1, 'd1');
    dockStore.hide();
    dockStore.applyPlacement('d1', 'p1', 'drawer');
    dockStore.setContentCount(2, 'd1', 1);
    expect(dockStore.visible).toBe(false);
  });

  it('a dock nobody here asked for (reveal: false) leaves a hidden rail hidden', () => {
    dockStore.setContentCount(1, 'd1');
    dockStore.hide();
    dockStore.dock('d1', 'p1', { reveal: false });
    expect(dockStore.isDocked('d1', 'p1')).toBe(true);
    expect(dockStore.visible).toBe(false);
  });

  it('hidden is persisted, and a reload brings it back hidden', async () => {
    dockStore.initialize();
    await completeLoad();
    dockStore.setContentCount(1, 'd1');
    dockStore.hide();
    expect(setCalls('dock.hidden').at(-1)?.[1]).toMatchObject({ value: 'true' });

    dockStore.cleanup();
    dockStore.initialize();
    await completeLoad(null, 'true');
    dockStore.setContentCount(2, 'd1', 1);
    expect(dockStore.visible).toBe(false);

    dockStore.open();
    expect(dockStore.visible).toBe(true);
    expect(setCalls('dock.hidden').at(-1)?.[1]).toMatchObject({ value: 'false' });
  });

  it('reveal() takes a put-away rail out of hiding', () => {
    dockStore.setContentCount(1, 'd1', 1);
    dockStore.toggleVisible();
    expect(dockStore.visible).toBe(false);
    dockStore.reveal();
    expect(dockStore.visible).toBe(true);
  });

  it('docking a process brings a put-away rail back', async () => {
    dockStore.initialize();
    await completeLoad();
    dockStore.setContentCount(1, 'd1', 1);
    dockStore.toggleVisible();
    expect(dockStore.visible).toBe(false);

    dockStore.dock('d1', 'p1');
    expect(dockStore.visible).toBe(true);
  });

  it('open() (the bell) expands a collapsed rail', async () => {
    dockStore.initialize();
    await completeLoad();
    dockStore.setCollapsed(true);
    dockStore.open();
    expect(dockStore.visible).toBe(true);
    expect(dockStore.collapsed).toBe(false);
  });
  it('writes each dock and undock to the daemon as the process placement', async () => {
    dockStore.initialize();
    await completeLoad();
    mockSend.mockClear();
    dockStore.dock('d1', 'p1');
    dockStore.undock('d1', 'p1');
    const placements = mockSend.mock.calls.filter((c) => c[0] === 'desktop:setPlacement').map((c) => c[1]);
    expect(placements).toEqual([
      expect.objectContaining({ processId: 'p1', placement: 'drawer' }),
      expect.objectContaining({ processId: 'p1', placement: 'pane' })
    ]);
  });

  it('applies a daemon placement without sending it back', async () => {
    dockStore.initialize();
    await completeLoad();
    mockSend.mockClear();
    dockStore.applyPlacement('d1', 'p1', 'drawer');
    expect(dockStore.dockedFor('d1')).toEqual(['p1']);
    dockStore.applyPlacement('d1', 'p1', null);
    expect(dockStore.dockedFor('d1')).toEqual(['p1']);
    dockStore.applyPlacement('d2', 'p1', 'drawer');
    expect(dockStore.dockedFor('d1')).toEqual([]);
    expect(dockStore.dockedFor('d2')).toEqual(['p1']);
    dockStore.applyPlacement('d2', 'p1', 'pane');
    expect(dockStore.dockedFor('d2')).toEqual([]);
    expect(mockSend.mock.calls.filter((c) => c[0] === 'desktop:setPlacement')).toHaveLength(0);
  });

  const listed = (id: string, ...procs: Array<string | [string, string]>) => ({
    id,
    processes: procs.map((p) => (Array.isArray(p) ? { id: p[0], placement: { kind: p[1] } } : { id: p }))
  });
  const placementWrites = () => mockSend.mock.calls.filter((c) => c[0] === 'desktop:setPlacement');
  const writtenIds = () => placementWrites().map((c) => (c[1] as { processId: string }).processId);

  it('migrates dock.docked to the daemon once, keeps the pref, and marks it done', async () => {
    dockStore.initialize();
    await completeLoad({ d1: ['a', 'b'] });
    await reply('dock.migrated', null);
    // Nothing is written until the owner has listed the desktop.
    expect(placementWrites()).toHaveLength(0);
    dockStore.desktopsListed([listed('d1', 'a', 'b')]);
    const writes = placementWrites();
    expect(writes.map((c) => (c[1] as { processId: string }).processId)).toEqual(['a', 'b']);
    expect(setCalls('dock.migrated')).toHaveLength(0);
    for (const [, p] of writes) {
      emit('desktop:setPlacement:result', { correlationId: (p as { correlationId: string }).correlationId, status: 'ok' });
    }
    await vi.advanceTimersByTimeAsync(0);
    expect(setCalls('dock.migrated')).toHaveLength(1);
    // The window's own record is never deleted.
    expect(mockSend.mock.calls.some((c) => c[0] === 'ui:pref:delete')).toBe(false);
  });

  it('does not migrate again once dock.migrated is set, and retries after a failure', async () => {
    dockStore.initialize();
    await completeLoad({ d1: ['a'] });
    await reply('dock.migrated', '1');
    dockStore.desktopsListed([listed('d1', 'a')]);
    expect(placementWrites()).toHaveLength(0);

    dockStore.cleanup();
    mockSend.mockClear();
    dockStore.initialize();
    await completeLoad({ d1: ['a'] });
    await reply('dock.migrated', null);
    dockStore.desktopsListed([listed('d1', 'a')]);
    const w = placementWrites()[0];
    emit('desktop:setPlacement:error', { correlationId: (w[1] as { correlationId: string }).correlationId, error: 'no' });
    await vi.advanceTimersByTimeAsync(0);
    expect(setCalls('dock.migrated')).toHaveLength(0);
  });

  it('uses rows listed before the prefs arrived', async () => {
    dockStore.initialize();
    dockStore.desktopsListed([listed('d1', 'a')]);
    await completeLoad({ d1: ['a'] });
    await reply('dock.migrated', null);
    expect(writtenIds()).toEqual(['a']);
  });

  it('never writes a docked id its owner no longer holds, nor one already placed', async () => {
    // The E2E instance's record held 16 ids from desktops long shut down; each was a refused
    // setPlacement on every start, and the refusals kept dock.migrated unset forever.
    dockStore.initialize();
    await completeLoad({ gone: ['x', 'y'], d1: ['stale', 'placed', 'live'] });
    await reply('dock.migrated', null);
    dockStore.desktopsListed([listed('d1', ['placed', 'pane'], 'live', 'other')]);
    expect(writtenIds()).toEqual(['live']);
    const [, p] = placementWrites()[0];
    emit('desktop:setPlacement:result', { correlationId: (p as { correlationId: string }).correlationId, status: 'ok' });
    await vi.advanceTimersByTimeAsync(0);
    // `gone` was never listed: unproven, so it waits, unsent, and the migration is not done.
    expect(setCalls('dock.migrated')).toHaveLength(0);
    // Its owner lists it without them: nothing to move, and the migration finishes.
    dockStore.desktopsListed([listed('gone')]);
    expect(writtenIds()).toEqual(['live']);
    expect(setCalls('dock.migrated')).toHaveLength(1);
  });

  it('moves a docked process its owner lists on another desktop than the record names', async () => {
    dockStore.initialize();
    await completeLoad({ d1: ['moved'] });
    await reply('dock.migrated', null);
    dockStore.desktopsListed([listed('d1', 'other'), listed('d2', 'moved')]);
    expect(writtenIds()).toEqual(['moved']);
    expect(setCalls('dock.migrated')).toHaveLength(0);
  });

  it('a record that could not be read is not marked as moved', async () => {
    dockStore.initialize();
    emit('ui:pref:error', { key: 'dock.docked', error: 'no', correlationId: getId('dock.docked') });
    await completeLoad();
    dockStore.desktopsListed([listed('d1', 'a')]);
    await vi.advanceTimersByTimeAsync(0);
    expect(mockSend.mock.calls.some((c) => c[0] === 'ui:pref:get' && (c[1] as { key: string }).key === 'dock.migrated')).toBe(false);
    expect(setCalls('dock.migrated')).toHaveLength(0);
  });
});

/**
 * Collapse and hide are two controls: » collapses the rail to the strip of its cards' rings, × (and
 * the status bar's DOCK) hides it — docked processes or not, since a hide that left a strip behind
 * was a hide the user could not do.
 */
describe('dockStore strip', () => {
  it('collapse draws the strip; hide takes it away even with docked processes', () => {
    dockStore.setContentCount(2, 'd1', 1);
    expect(dockStore.visible).toBe(true);
    expect(dockStore.collapsed).toBe(false);
    dockStore.setCollapsed(true);
    expect(dockStore.visible).toBe(true);
    expect(dockStore.collapsed).toBe(true);
    dockStore.setCollapsed(false);
    expect(dockStore.collapsed).toBe(false);
    dockStore.toggleVisible();
    expect(dockStore.visible).toBe(false);
    dockStore.toggleVisible();
    expect(dockStore.visible).toBe(true);
    expect(dockStore.collapsed).toBe(false);
  });

  it('with only background work it stays off until asked for, and the toggle puts it away again', () => {
    dockStore.setContentCount(2, 'd1', 0, 2);
    expect(dockStore.visible).toBe(false);
    dockStore.toggleVisible();
    expect(dockStore.visible).toBe(true);
    dockStore.toggleVisible();
    expect(dockStore.visible).toBe(false);
  });

  it('tells listeners where a process went, and who moved it', async () => {
    dockStore.initialize();
    await completeLoad();
    const seen: string[] = [];
    const off = dockStore.onPlacement((d, p, kind, origin) => seen.push(`${d}/${p}/${kind}/${origin}`));
    dockStore.dock('d1', 'p1');
    dockStore.undock('d1', 'p1');
    dockStore.applyPlacement('d1', 'p2', 'drawer');
    off();
    dockStore.dock('d1', 'p3');
    expect(seen).toEqual(['d1/p1/drawer/local', 'd1/p1/pane/local', 'd1/p2/drawer/applied']);
  });
});

/**
 * Ctrl+Shift+F puts the keyboard in the dock (App focusDock → requestFocus; DockSidebar focuses
 * the card). The dock is per desktop, so everything here is keyed by desktop.
 */
describe('dockStore keyboard entry', () => {
  beforeEach(() => dockStore.cleanup());
  afterEach(() => dockStore.cleanup());

  it('remembers the most recently docked process per desktop, from either path', () => {
    dockStore.dock('d1', 'p1');
    dockStore.dock('d1', 'p2');
    dockStore.dock('d2', 'q1');
    dockStore.applyPlacement('d2', 'q2', 'drawer');
    expect(dockStore.lastDockedFor('d1')).toBe('p2');
    expect(dockStore.lastDockedFor('d2')).toBe('q2');
    dockStore.forgetDesktop('d1');
    expect(dockStore.lastDockedFor('d1')).toBeNull();
  });

  it('requests focus for a card docked on that desktop, expanding a collapsed rail', () => {
    dockStore.dock('d1', 'p1');
    dockStore.setContentCount(1, 'd1', 1);
    dockStore.setCollapsed(true);
    expect(dockStore.requestFocus('d1', 'p1')).toBe(true);
    expect(dockStore.collapsed).toBe(false);
    expect(dockStore.visible).toBe(true);
    const first = dockStore.focusRequest;
    expect(first).toMatchObject({ desktopId: 'd1', processId: 'p1' });
    // A second press is a new request, even for the same card.
    dockStore.requestFocus('d1', 'p1');
    expect(dockStore.focusRequest!.seq).toBeGreaterThan(first!.seq);
  });

  it('refuses a card that is not docked on that desktop (or nothing at all)', () => {
    dockStore.dock('d1', 'p1');
    expect(dockStore.requestFocus('d2', 'p1')).toBe(false);
    expect(dockStore.requestFocus('d1', null)).toBe(false);
    expect(dockStore.focusRequest).toBeNull();
  });

  it('hands back where the keyboard came from, once', () => {
    const el = {} as HTMLElement;
    dockStore.rememberReturn(el);
    expect(dockStore.takeReturn()).toBe(el);
    expect(dockStore.takeReturn()).toBeNull();
  });
});

describe('dock columns', () => {
  const sent = (type: string) => mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1] as Record<string, unknown>);
  const dockedInColumn = (column: string) => dockStore.dockedFor('d1').filter((id) => dockStore.columnOf('d1', id) === column);

  it('a desktop the daemon never described has one preview column, and every docked process is in it', () => {
    dockStore.dock('d1', 'p1');
    expect(dockStore.columnsFor('d1')).toEqual([{ id: 'main', type: 'preview' }]);
    expect(dockStore.columnOf('d1', 'p1')).toBe('main');
    expect(dockedInColumn('main')).toEqual(['p1']);
  });

  it('applies the daemon\'s columns and placement columns, and ignores a row without columns', () => {
    dockStore.applyDockColumns('d1', [{ id: 'main', type: 'preview' }, { id: 'icons', type: 'compact' }]);
    dockStore.applyPlacement('d1', 'p1', 'drawer', 'icons');
    dockStore.applyPlacement('d1', 'p2', 'drawer', null);
    expect(dockedInColumn('icons')).toEqual(['p1']);
    expect(dockedInColumn('main')).toEqual(['p2']);
    dockStore.applyDockColumns('d1', undefined);
    expect(dockStore.columnsFor('d1').map((c) => c.id)).toEqual(['main', 'icons']);
  });

  it('adding, retyping and removing a column is written to the daemon, and a removed column\'s cards go to the first', () => {
    const id = dockStore.addColumn('d1', 'compact')!;
    expect(dockStore.columnsFor('d1')).toEqual([{ id: 'main', type: 'preview' }, { id, type: 'compact' }]);
    dockStore.dock('d1', 'p1', { column: id });
    expect(dockStore.columnOf('d1', 'p1')).toBe(id);
    expect(sent('desktop:setPlacement').at(-1)).toMatchObject({ processId: 'p1', placement: 'drawer', column: id });

    expect(dockStore.setColumnType('d1', id, 'preview')).toBe(true);
    expect(dockStore.columnsFor('d1')[1].type).toBe('preview');

    expect(dockStore.removeColumn('d1', id)).toBe(true);
    expect(dockStore.columnOf('d1', 'p1')).toBe('main');
    expect(dockStore.isDocked('d1', 'p1')).toBe(true);
    const writes = sent('desktop:setDockColumns');
    expect(writes).toHaveLength(3);
    expect(writes.at(-1)).toMatchObject({ desktopId: 'd1', columns: [{ id: 'main', type: 'preview' }] });

    // The last column stays.
    expect(dockStore.removeColumn('d1', 'main')).toBe(false);
  });

  it('moving a card to another column sends only its column, and places it before the card it was dropped on', () => {
    const icons = dockStore.addColumn('d1', 'compact')!;
    dockStore.dock('d1', 'p1');
    dockStore.dock('d1', 'p2', { column: icons });
    mockSend.mockClear();
    dockStore.moveToColumn('d1', 'p1', icons, 'p2');
    expect(dockedInColumn(icons)).toEqual(['p1', 'p2']);
    expect(sent('desktop:setPlacement')).toEqual([expect.objectContaining({ processId: 'p1', column: icons })]);
    expect(sent('desktop:setPlacement')[0].placement).toBeUndefined();
  });

  it('moving a process that is not docked docks it in that column', () => {
    const icons = dockStore.addColumn('d1', 'compact')!;
    dockStore.moveToColumn('d1', 'p9', icons);
    expect(dockStore.isDocked('d1', 'p9')).toBe(true);
    expect(dockStore.columnOf('d1', 'p9')).toBe(icons);
  });

  it('a column the desktop does not have is refused', () => {
    dockStore.dock('d1', 'p1');
    dockStore.moveToColumn('d1', 'p1', 'nope');
    expect(dockStore.columnOf('d1', 'p1')).toBe('main');
  });
});

describe('dock column widths and collapse (window preferences)', () => {
  it('draws a column at its type\'s default, keeps a resize within the type\'s range, and saves it once loaded', async () => {
    dockStore.initialize();
    await completeLoad();
    const col = { id: 'main', type: 'compact' as const };
    expect(dockStore.columnWidth(col)).toBe(112);
    dockStore.setColumnWidth(col, 5000);
    expect(dockStore.columnWidth(col)).toBe(180);
    expect(JSON.parse((setCalls('dock.columnWidths').at(-1)![1] as { value: string }).value)).toEqual({ main: 180 });
    dockStore.resetColumnWidth(col);
    expect(dockStore.columnWidth(col)).toBe(112);
  });

  it('collapses a column by id and restores the stored state on load', async () => {
    dockStore.initialize();
    await reply('dock.collapsedColumns', JSON.stringify(['c-1', 7]));
    expect(dockStore.isColumnCollapsed('c-1')).toBe(true);
    dockStore.setColumnCollapsed('c-1', false);
    expect(dockStore.isColumnCollapsed('c-1')).toBe(false);
  });
});

/** The tasks have a column of their own, as the user set it: shown, a strip, or not at all. Persisted per window. */
describe('dockStore Tasks column', () => {
  it('starts as a strip, is changed only by the user, and comes back as they left it', async () => {
    dockStore.initialize();
    await completeLoad();
    expect(dockStore.tasksColumn).toBe('collapsed');
    dockStore.setTasksColumn('shown');
    expect(dockStore.tasksColumn).toBe('shown');
    expect(setCalls('dock.backgroundColumn').at(-1)?.[1]).toMatchObject({ value: 'shown' });

    dockStore.cleanup();
    dockStore.initialize();
    await completeLoad(null, null, 'hidden');
    expect(dockStore.tasksColumn).toBe('hidden');
  });

  it('a corrupt stored value keeps the strip', async () => {
    dockStore.initialize();
    await completeLoad(null, null, 'sideways');
    expect(dockStore.tasksColumn).toBe('collapsed');
  });
});

/** Background work is among the docked terminals: shown or not, and each command as the user chose. */
describe('dockStore background work', () => {
  it.each([['hidden', true], ['shown', false], ['collapsed', false], [null, false]])(
    'an old Background column left %s: its work is hidden %s', async (old, hidden) => {
      dockStore.initialize();
      await completeLoad(null, null, old);
      expect(dockStore.workHidden).toBe(hidden);
    });

  it('its own choice outranks what the old column said, and is stored', async () => {
    dockStore.initialize();
    await completeLoad(null, null, 'hidden', 'shown');
    expect(dockStore.workHidden).toBe(false);
    dockStore.setWorkHidden(true);
    expect(setCalls('dock.backgroundWork').at(-1)?.[1]).toMatchObject({ value: 'hidden' });
  });

  it('the way back from hidden brings the work and the tasks', async () => {
    dockStore.initialize();
    await completeLoad(null, null, 'hidden');
    dockStore.showHidden('d1');
    expect(dockStore.workHidden).toBe(false);
    expect(dockStore.tasksColumn).toBe('collapsed');
  });

  it('draws a command as the host says until the user chooses, and remembers the choice per command', async () => {
    dockStore.initialize();
    await completeLoad(null, null, null, null, JSON.stringify({ htop: 'icon', bad: 'huge' }));
    expect(dockStore.itemView({ commandKey: 'htop', view: 'mini' })).toBe('icon');
    expect(dockStore.itemView({ commandKey: 'bad', view: 'mini' })).toBe('mini');
    expect(dockStore.itemView({ commandKey: null, view: 'icon' })).toBe('icon');
    dockStore.setItemView('pnpm dev', 'mini');
    expect(dockStore.itemView({ commandKey: 'pnpm dev', view: 'icon' })).toBe('mini');
    expect(JSON.parse((setCalls('dock.itemViews').at(-1)?.[1] as { value: string }).value)).toEqual({ htop: 'icon', 'pnpm dev': 'mini' });
  });
});

describe('what the window shows of a dock', () => {
  const ids = (d: string) => dockStore.drawnFor(d).map((x) => x.column.id);
  const shown = (d: string) => dockStore.drawnFor(d).map((x) => dockStore.dockedInDrawn(d, x));
  const placements = () => mockSend.mock.calls.filter(([t]) => t === 'desktop:setPlacement').map(([, p]) => p as Record<string, unknown>);

  beforeEach(() => {
    dockStore.cleanup();
    dockStore.applyDockColumns('d1', [{ id: 'main', type: 'preview' }, { id: 'c2', type: 'compact' }]);
    dockStore.applyPlacement('d1', 'mini', 'drawer', 'main');
    dockStore.applyPlacement('d1', 'icon', 'drawer', 'c2');
    mockSend.mockClear();
  });

  it('closes one column alone, on its desktop alone, and moves or undocks nothing', () => {
    dockStore.hideColumn('d1', 'main');
    expect(ids('d1')).toEqual(['c2']);
    expect(ids('d2')).toEqual(['main']);
    expect(dockStore.dockedFor('d1')).toEqual(['mini', 'icon']);
    expect(dockStore.columnOf('d1', 'mini')).toBe('main');
    expect(placements()).toEqual([]);
    dockStore.hideColumn('d1', 'c2');
    expect(ids('d1')).toEqual([]);
    dockStore.showColumns('d1');
    expect(shown('d1')).toEqual([['mini'], ['icon']]);
  });

  it('icons only and minis only draw every docked terminal, and both puts each back in its column', () => {
    dockStore.setView('icons');
    expect(dockStore.drawnFor('d1').map((d) => d.column.type)).toEqual(['compact']);
    expect(shown('d1')).toEqual([['mini', 'icon']]);
    dockStore.setView('minis');
    expect(dockStore.drawnFor('d1').map((d) => d.column.type)).toEqual(['preview']);
    expect(shown('d1')).toEqual([['mini', 'icon']]);
    dockStore.setView('both');
    expect(shown('d1')).toEqual([['mini'], ['icon']]);
    expect(placements()).toEqual([]);
  });

  it('choosing a view shows everything, whatever was closed', () => {
    dockStore.setContentCount(2, 'd1', 2, 0);
    dockStore.hideColumn('d1', 'main');
    dockStore.setView('icons');
    expect(shown('d1')).toEqual([['mini', 'icon']]);
    dockStore.setView('both');
    expect(shown('d1')).toEqual([['mini'], ['icon']]);
  });

  it('docks something new where it is seen', () => {
    dockStore.hideColumn('d1', 'main');
    dockStore.dock('d1', 'new');
    expect(dockStore.columnOf('d1', 'new')).toBe('c2');
    expect(placements()).toMatchObject([{ processId: 'new', placement: 'drawer', column: 'c2' }]);
    // Every column closed: the user's dock opens the one it goes to, an agent's opens nothing.
    dockStore.hideColumn('d1', 'c2');
    dockStore.dock('d1', 'by-agent', { reveal: false });
    expect(ids('d1')).toEqual([]);
    dockStore.dock('d1', 'mine');
    expect(ids('d1')).toEqual(['main']);
  });

  it('the keyboard goes to a card in a closed column by opening that column', () => {
    dockStore.hideColumn('d1', 'main');
    dockStore.hideColumn('d1', 'c2');
    expect(dockStore.requestFocus('d1', 'icon')).toBe(true);
    expect(ids('d1')).toEqual(['c2']);
  });

  it('a drop on a view’s column docks it, and leaves its own column its own', () => {
    dockStore.setView('icons');
    const view = dockStore.drawnFor('d1')[0].column.id;
    dockStore.moveToColumn('d1', 'new', view, 'mini');
    expect(dockStore.dockedFor('d1')).toEqual(['new', 'mini', 'icon']);
    dockStore.moveToColumn('d1', 'icon', view, 'new');
    expect(dockStore.columnOf('d1', 'icon')).toBe('c2');
    expect(dockStore.dockedFor('d1')).toEqual(['icon', 'new', 'mini']);
  });

  it('comes back after a reload as this window left it, and a corrupt record shows everything', async () => {
    vi.useFakeTimers();
    try {
      dockStore.initialize();
      await completeLoad();
      dockStore.applyDockColumns('d1', [{ id: 'main', type: 'preview' }, { id: 'c2', type: 'compact' }]);
      dockStore.setView('icons');
      dockStore.setView('both');
      dockStore.hideColumn('d1', 'main');
      const view = (setCalls('dock.view').at(-1)![1] as { value: string }).value;
      const closed = (setCalls('dock.hiddenColumns').at(-1)![1] as { value: string }).value;
      expect(view).toBe('both');

      for (const [hidden, want] of [[closed, ['c2']], ['{"d1":7}', ['main', 'c2']], ['nope', ['main', 'c2']]] as const) {
        dockStore.initialize();
        await reply('dock.view', view);
        await reply('dock.hiddenColumns', hidden);
        dockStore.applyDockColumns('d1', [{ id: 'main', type: 'preview' }, { id: 'c2', type: 'compact' }]);
        expect(ids('d1')).toEqual(want);
      }
    } finally {
      dockStore.cleanup();
      vi.useRealTimers();
    }
  });
});
