import { describe, it, expect, vi, beforeEach } from 'vitest';

/**
 * desktop.changed applied live: another client's edits reach this window, this window's own
 * edits are not applied twice, a revision gap re-lists the host, and a focus request switches tab
 * only when the window has focus.
 */

vi.mock('./desktop.svelte', () => ({ desktopStore: { remote: {} } }));
vi.mock('./dock.svelte', () => ({ dockStore: { applyPlacement: vi.fn() } }));
vi.mock('./attention.svelte', () => ({ attentionStore: { request: vi.fn() } }));
vi.mock('./messages', () => ({ on: vi.fn(() => () => {}), send: vi.fn(), discardQueued: vi.fn(), onConnectionChange: vi.fn(() => () => {}) }));
vi.mock('./rpc', () => ({ tryRequest: vi.fn(() => Promise.resolve({ ok: true, value: {} })) }));
vi.mock('./session-manager.svelte', () => ({ sessionManagerStore: { getSessionManager: vi.fn() } }));
vi.mock('./unplaced.svelte', () => ({ unplacedStore: { forget: vi.fn() } }));
vi.mock('./host-desktops.svelte', () => ({ hostDesktopsStore: {} }));
vi.mock('./notifications.svelte', () => ({ notificationStore: { record: () => ({}), showToast: vi.fn() } }));
vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

import { createDesktopSync, type DesktopChanged, type DesktopSyncDeps } from './desktop-sync';
import { noteDesktopEdit, noteDesktopsRestored, resetGoneDesktops } from './desktop-edits';
import { ownWrites, sendLayoutCommand, resetOwnEdits } from './layout-commands';
import { tryRequest } from './rpc';
import type { Desktop } from '$lib/types/desktop';

function desktop(id: string, name = id, processIds: string[] = []): Desktop {
  return {
    id, name, foregroundProcessId: processIds[0] ?? null, outputStream: [], createdAt: '',
    processes: processIds.map((p) => ({ id: p, type: 'pty', name: p, state: 'running', startedAt: '' })) as any
  };
}

function make(initial: Desktop[], opts: { focused?: boolean; listing?: any[] } = {}) {
  let tabs = [...initial];
  const calls = {
    open: [] as string[], rename: [] as [string, string][], drop: [] as string[], relocate: [] as [string, string][],
    focus: [] as string[], light: [] as string[], list: 0, placement: [] as [string, string, string | null | undefined][],
    left: [] as string[], placed: [] as [string, string][], columns: [] as [string, unknown][], placementColumn: [] as [string, string | null | undefined][],
    /** Desktops settled, and how many placements were applied by then. */
    settled: [] as [string, number][]
  };
  const deps: DesktopSyncDeps = {
    desktops: () => tabs,
    activeDesktopId: () => tabs[0]?.id ?? null,
    windowHasFocus: () => opts.focused ?? true,
    remote: {
      rename: (id: string, name: string) => { calls.rename.push([id, name]); tabs = tabs.map((d) => (d.id === id ? { ...d, name } : d)); },
      open: (id: string) => { calls.open.push(id); tabs = [...tabs, desktop(id)]; },
      dropTab: (id: string) => { calls.drop.push(id); tabs = tabs.filter((d) => d.id !== id); },
      relocateProcess: (pid: string, to: string) => {
        if (!tabs.some((d) => d.id === to)) return false;
        calls.relocate.push([pid, to]);
        return true;
      },
      leaveProcess: (pid: string) => { calls.left.push(pid); },
      settlePlacements: (id: string) => { calls.settled.push([id, calls.placement.length]); },
      focus: (id: string, processId?: string) => { calls.focus.push(processId ? `${id}/${processId}` : id); }
    } as any,
    applyPlacement: (d, p, k, c) => { calls.placement.push([d, p, k]); calls.placementColumn.push([p, c]); },
    applyDockColumns: (d, c) => { calls.columns.push([d, c]); },
    light: (id) => { calls.light.push(id); },
    list: async () => { calls.list += 1; return opts.listing ?? []; },
    split: () => undefined,
    place: (desktopId, r) => {
      calls.placed.push([desktopId, r.process ?? '']);
      tabs = tabs.map((d) => (d.id === desktopId ? { ...d, processes: [...d.processes, { id: `tile-${r.process}`, daemonProcessId: r.process } as any] } : d));
      return undefined;
    },
    locate: (daemonProcessId) => {
      const d = tabs.find((t) => t.processes.some((p) => (p as any).daemonProcessId === daemonProcessId));
      return d ? { desktopId: d.id, processId: `tile-${daemonProcessId}` } : undefined;
    }
  };
  return {
    sync: createDesktopSync(deps), deps, calls, tabs: () => tabs,
    close: (id: string) => { tabs = tabs.filter((d) => d.id !== id); },
    rename: (id: string, name: string) => { tabs = tabs.map((d) => (d.id === id ? { ...d, name } : d)); },
    show: (...ds: Desktop[]) => { tabs = [...tabs, ...ds]; }
  };
}

const change = (rev: number, extra: Partial<DesktopChanged>): DesktopChanged => ({
  host: null, daemonInstanceId: 'd1', rev, origin: { clientId: 'cli', requestId: null }, self: false, ...extra
});

beforeEach(() => {
  resetOwnEdits();
  vi.mocked(tryRequest).mockClear();
});

describe('desktop-sync', () => {
  it('opens a desktop another client created, without activating it, and lights its tab', async () => {
    const row = { id: 'fleet', name: 'fleet', processes: [] };
    const { sync, calls } = make([desktop('main')], { listing: [row] });
    await sync.onChanged(change(1, { op: 'create', desktops: [row] }));
    expect(calls.open).toEqual(['fleet']);
    expect(calls.light).toEqual(['fleet']);
    expect(calls.focus).toEqual([]);
  });

  it('applies another client\'s rename', async () => {
    const { sync, calls } = make([desktop('main')]);
    await sync.onChanged(change(1, { op: 'rename', desktops: [{ id: 'main', name: 'Work' }] }));
    expect(calls.rename).toEqual([['main', 'Work']]);
  });

  it('runs a layout\'s waiting terminal when the user started it in another window, and never one that still waits', async () => {
    const { sync, deps } = make([desktop('main', 'main', ['srv', 'logs'])]);
    const started = vi.fn();
    (deps.remote as any).startWaiting = started;
    await sync.onChanged(change(1, {
      op: 'startWaiting', processId: 'srv',
      desktops: [{ id: 'main', name: 'main', processes: [
        { id: 'srv', type: 'pty', command: 'npm', args: ['run', 'dev'] },
        { id: 'logs', type: 'pty', waiting: ['tail', '-f', 'x'] }
      ] }] as any
    }));
    expect(started.mock.calls).toEqual([['srv', 'npm', ['run', 'dev']]]);
  });

  it('does not apply this window\'s own edit a second time', async () => {
    const { sync, calls } = make([desktop('main')]);
    sendLayoutCommand('desktop:rename', { id: 'main', name: 'Mine' });
    const sent = vi.mocked(tryRequest).mock.calls[0][1] as { originRequestId: string };
    await sync.onChanged(change(1, {
      op: 'rename', self: true, origin: { clientId: 'gui', requestId: sent.originRequestId },
      desktops: [{ id: 'main', name: 'Mine' }]
    }));
    expect(calls.rename).toEqual([]);
  });

  it('treats an echo made through this backend with no request id as its own', async () => {
    const { sync, calls } = make([desktop('main')]);
    await sync.onChanged(change(1, { op: 'rename', self: true, desktops: [{ id: 'main', name: 'X' }] }));
    expect(calls.rename).toEqual([]);
  });

  it('applies a forwarded edit (this backend made it, a CLI asked for it)', async () => {
    const { sync, calls } = make([desktop('main')]);
    await sync.onChanged(change(1, {
      op: 'rename', self: true, origin: { clientId: 'gui', requestId: 'forward:abc' }, desktops: [{ id: 'main', name: 'Y' }]
    }));
    expect(calls.rename).toEqual([['main', 'Y']]);
  });

  it('a shutdown that comes after a missed change still takes the tab away', async () => {
    const [keep, gone] = [{ id: 'main', name: 'main', processes: [] }, { id: 'old', name: 'old', processes: [] }];
    const { sync, calls } = make([desktop('main'), desktop('old')], { listing: [keep] });
    await sync.onChanged(change(1, { op: 'rename', desktops: [keep, gone] }));
    await sync.onChanged(change(3, { op: 'shutdown', removed: ['old'] }));
    expect(calls.drop).toEqual(['old']);
  });

  it('re-lists the host on a revision gap instead of applying the change', async () => {
    const { sync, calls } = make([desktop('main')], { listing: [{ id: 'main', name: 'Fresh' }] });
    await sync.onChanged(change(1, { op: 'rename', desktops: [{ id: 'main', name: 'A' }] }));
    await sync.onChanged(change(5, { op: 'rename', desktops: [{ id: 'main', name: 'B' }] }));
    expect(calls.list).toBe(1);
    expect(calls.rename.at(-1)).toEqual(['main', 'Fresh']);
    // In sequence again from the new baseline.
    await sync.onChanged(change(6, { op: 'rename', desktops: [{ id: 'main', name: 'C' }] }));
    expect(calls.list).toBe(1);
    expect(calls.rename.at(-1)).toEqual(['main', 'C']);
  });

  it('re-lists when the daemon restarted (a new instance)', async () => {
    const { sync, calls } = make([desktop('main')]);
    await sync.onChanged(change(3, { op: 'rename', desktops: [] }));
    await sync.onChanged({ ...change(1, { op: 'rename', desktops: [] }), daemonInstanceId: 'd2' });
    expect(calls.list).toBe(1);
  });

  it('keeps revisions per host', async () => {
    const { sync, calls } = make([desktop('main')]);
    await sync.onChanged(change(1, { op: 'rename', desktops: [] }));
    await sync.onChanged({ ...change(40, { op: 'rename', desktops: [] }), host: 'ssh://buildhost2', daemonInstanceId: 'b' });
    await sync.onChanged(change(2, { op: 'rename', desktops: [] }));
    expect(calls.list).toBe(0);
  });

  it('a desktop closed elsewhere stops being a tab; one shut down is forgotten', async () => {
    const { sync, calls } = make([desktop('a'), desktop('b')]);
    await sync.onChanged(change(1, { op: 'detach', desktops: [{ id: 'a', name: 'a', detachedAt: '2026-11-28T00:00:00Z' }] }));
    await sync.onChanged(change(2, { op: 'shutdown', removed: ['b'] }));
    expect(calls.drop).toEqual(['a', 'b']);
  });

  it('moves a process between two tabs in place', async () => {
    const { sync, calls } = make([desktop('a', 'a', ['p1']), desktop('b')]);
    await sync.onChanged(change(1, { op: 'moveProcess', processId: 'p1', desktopId: 'b', fromDesktopId: 'a', desktops: [] }));
    expect(calls.relocate).toEqual([['p1', 'b']]);
    expect(calls.list).toBe(0);
  });

  it('applies the placements the rows carry (dock from a CLI)', async () => {
    const { sync, calls } = make([desktop('a', 'a', ['p1'])]);
    await sync.onChanged(change(1, {
      op: 'setPlacement', processId: 'p1', desktops: [{ id: 'a', name: 'a', processes: [{ id: 'p1', placement: { kind: 'drawer' } }] }]
    }));
    expect(calls.placement).toEqual([['a', 'p1', 'drawer']]);
  });

  it('settles a desktop once every row of it is placed, never between two, saying what came off the dock', async () => {
    const { sync, calls } = make([desktop('main', 'main', ['p1', 'p2'])]);
    await sync.onChanged(change(1, {
      op: 'setPlacement',
      desktops: [{ id: 'main', name: 'main', processes: [
        { id: 'p1', placement: { kind: 'drawer' } }, { id: 'p2', placement: { kind: 'pane' } }
      ] }]
    }));
    expect(calls.settled).toEqual([['main', 2]]);
  });

  it('applies a row\'s dock columns before the placements that name them (another window, a CLI)', async () => {
    const { sync, calls } = make([desktop('a', 'a', ['p1'])]);
    const columns = [{ id: 'main', type: 'preview' }, { id: 'icons', type: 'compact' }];
    await sync.onChanged(change(1, {
      op: 'setDockColumns',
      desktops: [{ id: 'a', name: 'a', dockColumns: columns, processes: [{ id: 'p1', placement: { kind: 'drawer', column: 'icons' } }] }]
    }));
    expect(calls.columns).toEqual([['a', columns]]);
    expect(calls.placementColumn).toEqual([['p1', 'icons']]);
  });

  it('focus switches tab only when the window has focus; otherwise it lights the tab', () => {
    const focused = make([desktop('main'), desktop('fleet', 'Fleet')], { focused: true });
    focused.sync.onFocusRequested({ desktop: 'fleet', desktopId: 'fleet' });
    expect(focused.calls.focus).toEqual(['fleet']);
    expect(focused.calls.light).toEqual([]);

    const away = make([desktop('main'), desktop('fleet', 'Fleet')], { focused: false });
    away.sync.onFocusRequested({ desktop: 'FLEET', desktopId: 'fleet' });
    expect(away.calls.focus).toEqual([]);
    expect(away.calls.light).toEqual(['fleet']);
  });

  it('focus acts only on what the backend resolved; the page never resolves a typed name itself', () => {
    // Two tabs are named "buildhost2"; the backend found the reference ambiguous and resolved nothing.
    const { sync, calls } = make([desktop('a', 'buildhost2'), desktop('b', 'buildhost2')], { focused: true });
    sync.onFocusRequested({ desktop: 'buildhost2', ambiguous: ['desktop'] });
    // A name that matches exactly one tab here is still not resolved by the page.
    sync.onFocusRequested({ desktop: 'a' });
    expect(calls.focus).toEqual([]);
    expect(calls.light).toEqual([]);
  });

  it('focus on a process goes to the desktop the backend found it on', () => {
    const { sync, calls } = make([desktop('main'), desktop('work', 'Work', ['p1'])], { focused: true });
    sync.onFocusRequested({ process: 'agent', processId: 'p1', processDesktopId: 'work' });
    expect(calls.focus).toEqual(['work/p1']);
  });

  it('a split naming a desktop that did not resolve to one is refused, never applied to the active tab', () => {
    const split = vi.fn(() => undefined);
    const tabs = [desktop('a', 'buildhost2')];
    const spied = createDesktopSync({
      desktops: () => tabs, activeDesktopId: () => 'a', windowHasFocus: () => true, remote: {} as any,
      applyPlacement: () => {}, applyDockColumns: () => {}, light: () => {}, list: async () => [], split, place: () => undefined
    });
    spied.onSplitRequested({ process: 'p1', desktop: 'buildhost2', ambiguous: ['desktop'] });
    expect(split).not.toHaveBeenCalled();
    spied.onSplitRequested({ process: 'p1', desktop: 'buildhost2', desktopId: 'a' });
    expect(split).toHaveBeenCalledTimes(1);
  });

  it('a read-only terminal created for a desktop is shown on the desktop the backend resolved', () => {
    const { sync, calls } = make([desktop('main'), desktop('dev', 'Dev')]);
    sync.onPlaceRequested({ process: 'ro1', desktop: 'Dev', desktopId: 'dev', sessionManagerId: 'sm1', command: 'web' });
    expect(calls.placed).toEqual([['dev', 'ro1']]);
  });

  it('a place request is never applied to the active tab when its desktop did not resolve, nor repeated for a shown terminal', () => {
    const { sync, calls } = make([desktop('main', 'Main', ['p1'])]);
    sync.onPlaceRequested({ process: 'ro1', desktop: 'nope', sessionManagerId: 'sm1' });
    sync.onPlaceRequested({ process: 'ro1', desktop: 'x', desktopId: 'x', sessionManagerId: 'sm1' });
    sync.onPlaceRequested({ process: 'p1', desktop: 'Main', desktopId: 'main', processId: 'p1', processDesktopId: 'main' });
    expect(calls.placed).toEqual([]);
  });

  it('a listing that no longer has a desktop drops it, and one shut down meanwhile is not opened again', async () => {
    const dropped: string[] = [];
    const opened: string[] = [];
    const rows = [{ id: 'stays', name: 'stays', detachedAt: 'x' }, { id: 'raced', name: 'raced' }];
    const sync = createDesktopSync({
      desktops: () => [], activeDesktopId: () => null, windowHasFocus: () => true,
      detached: () => [{ id: 'stays', host: null }, { id: 'old', host: null }, { id: 'far', host: 'wsl://x' }, { id: 'unknown' }],
      remote: { dropTab: (id: string) => dropped.push(id), open: (id: string) => opened.push(id), settlePlacements: () => {} } as any,
      applyPlacement: () => {}, applyDockColumns: () => {}, light: () => {}, split: () => undefined, place: () => undefined,
      list: async () => { noteDesktopEdit({ kind: 'gone', id: 'raced' }); return rows; }
    });
    await sync.relist(null);
    // Only what is known to be on the host that answered: another host's, or an unplaced one, is not proven gone.
    expect(dropped).toEqual(['old']);
    expect(opened).toEqual([]);
    resetGoneDesktops();
  });

  it('a resubscription after missed changes re-lists; the first one does not', () => {
    const { sync, calls } = make([desktop('main')]);
    sync.onSubscribed({ host: null, daemonInstanceId: 'd1', rev: 4 });
    expect(calls.list).toBe(0);
    sync.onSubscribed({ host: null, daemonInstanceId: 'd1', rev: 9 });
    expect(calls.list).toBe(1);
  });

  it('pane tabs announced by the owner reach the tab record, this window\'s own change included', async () => {
    const said: [string, unknown][] = [];
    const h = make([desktop('a')]);
    const sync = createDesktopSync({ ...h.deps, paneTabs: { announced: (d, s) => said.push([d, s]), restore: () => {} } });
    const paneTabs = { seq: 3, groups: {} };
    await sync.onChanged(change(1, { op: 'paneTabs', desktopId: 'a', paneTabs, self: true }));
    expect(said).toEqual([['a', paneTabs]]);
    expect(h.calls.placement).toEqual([]);
  });

  it('a panel another window peeled or put back is peeled or put back here', async () => {
    const h = make([desktop('a')]);
    const panels: string[] = [];
    Object.assign(h.deps.remote, {
      addPanel: (d: string, p: { id: string }) => panels.push(`+${d}/${p.id}`),
      removePanel: (id: string) => panels.push(`-${id}`)
    });
    await h.sync.onChanged(change(1, {
      op: 'addProcess', processId: 'x',
      desktops: [{ id: 'a', name: 'a', processes: [{ id: 'x', type: 'panel', command: 'widget:w' }, { id: 'y', type: 'pty' }] }]
    }));
    await h.sync.onChanged(change(2, { op: 'removeProcess', processId: 'x', desktops: [] }));
    expect(panels).toEqual(['+a/x', '-x']);
  });

  it('an action\'s terminal placed with focus comes to the front of its desktop, and the desktop with it while the window has focus', () => {
    const { sync, calls } = make([desktop('main'), desktop('dev', 'Dev')], { focused: true });
    sync.onPlaceRequested({ process: 'run1', desktop: 'Dev', desktopId: 'dev', sessionManagerId: 'sm1', command: 'claude', focus: true });
    expect(calls.placed).toEqual([['dev', 'run1']]);
    expect(calls.focus).toEqual(['dev/tile-run1']);
    expect(calls.light).toEqual([]);
  });

  it('placed with focus while the window is elsewhere, its desktop is lit instead of taking the keyboard', () => {
    const { sync, calls } = make([desktop('main'), desktop('dev', 'Dev')], { focused: false });
    sync.onPlaceRequested({ process: 'run1', desktop: 'Dev', desktopId: 'dev', sessionManagerId: 'sm1', focus: true });
    expect(calls.focus).toEqual([]);
    expect(calls.light).toEqual(['dev']);
  });

  it('a placement without focus moves nothing', () => {
    const { sync, calls } = make([desktop('main'), desktop('dev', 'Dev')], { focused: true });
    sync.onPlaceRequested({ process: 'ro1', desktop: 'Dev', desktopId: 'dev', sessionManagerId: 'sm1' });
    expect(calls.focus).toEqual([]);
  });

  it('a terminal for a desktop the daemon just made waits for that desktop to open, then is placed on it', async () => {
    const row = { id: 'agent', name: 'agent/x', processes: [] };
    const { sync, calls } = make([desktop('main')], { focused: true, listing: [row] });
    const opening = sync.onChanged(change(1, { op: 'create', desktops: [row] }));
    sync.onPlaceRequested({ process: 'run1', desktop: 'agent/x', desktopId: 'agent', sessionManagerId: 'sm1', focus: true });
    expect(calls.placed).toEqual([]);
    await opening;
    await Promise.resolve();
    expect(calls.placed).toEqual([['agent', 'run1']]);
    expect(calls.focus).toEqual(['agent/tile-run1']);
  });
});

describe('this window\'s own edit wins over anything older', () => {
  const sentId = () => (vi.mocked(tryRequest).mock.calls.at(-1)![1] as { originRequestId: string }).originRequestId;
  const row = (kind: string, over: Record<string, unknown> = {}) => [{ id: 'a', name: 'a', processes: [{ id: 'p', placement: { kind } }], ...over }];
  const edit = (type: Parameters<typeof sendLayoutCommand>[0], payload: Record<string, unknown>) => { sendLayoutCommand(type, payload); return sentId(); };
  beforeEach(() => { resetOwnEdits(); vi.mocked(tryRequest).mockClear(); });
  /** The first listing is answered by the test; asked again, the host answers as it is now, the edit made. */
  const heldOnce = (hold: (answer: (rows: unknown[]) => void) => void) => {
    let first = true;
    return (() => {
      if (!first) return Promise.resolve(row('pane'));
      first = false;
      return new Promise((r) => hold(r as never));
    }) as never;
  };

  for (const [act, mine, old] of [['dock then undock', 'pane', 'drawer'], ['undock then dock', 'drawer', 'pane']] as const) {
    it(`${act}: rows from before the second act do not take it back`, async () => {
      const { sync, calls } = make([desktop('a', 'a', ['p'])]);
      const id = edit('desktop:setPlacement', { processId: 'p', placement: mine });
      // The daemon's own write about the terminal, made before the edit reached it.
      await sync.onChanged(change(1, { op: 'updateProcess', processId: 'p', desktops: row(old) as never }));
      expect(calls.placement).toEqual([]);
      await sync.onChanged(change(2, { op: 'setPlacement', processId: 'p', origin: { clientId: 'gui', requestId: id }, self: true, desktops: row(mine) as never }));
      // Somebody else's later act is newer: it counts.
      await sync.onChanged(change(3, { op: 'setPlacement', processId: 'p', origin: { clientId: 'cli', requestId: 'x' }, desktops: row(old) as never }));
      expect(calls.placement).toEqual([['a', 'p', old]]);
    });
  }

  it('an older change still being applied when the edit is confirmed does not take it back either', async () => {
    let answer!: (rows: unknown[]) => void;
    const h = make([desktop('a', 'a', ['p'])]);
    h.deps.list = heldOnce((r) => { answer = r; });
    const older = h.sync.onChanged(change(1, { op: 'create', desktops: [...row('drawer'), { id: 'new', name: 'new', processes: [] }] as never }));
    const id = edit('desktop:setPlacement', { processId: 'p', placement: 'pane' });
    await h.sync.onChanged(change(2, { op: 'setPlacement', processId: 'p', origin: { clientId: 'gui', requestId: id }, self: true, desktops: row('pane') as never }));
    answer([]);
    await older;
    expect(h.calls.placement).toEqual([]);
  });

  it('a name, the dock columns and a move are held the same way', async () => {
    const { sync, calls } = make([desktop('a', 'a', ['p']), desktop('b')]);
    edit('desktop:rename', { id: 'a', name: 'mine' });
    edit('desktop:setDockColumns', { desktopId: 'a', columns: [] });
    edit('desktop:addProcess', { desktopId: 'b', process: { id: 'p' } });
    await sync.onChanged(change(1, { op: 'rename', desktops: row('drawer', { name: 'theirs', dockColumns: [{ id: 'x' }] }) as never }));
    await sync.onChanged(change(2, { op: 'moveProcess', processId: 'p', desktopId: 'a', desktops: row('drawer', { dockColumns: [{ id: 'x' }] }) as never }));
    expect([calls.rename, calls.columns, calls.placement, calls.relocate]).toEqual([[], [], [], []]);
  });

  it('a listing asked for before the edit was confirmed does not take it back', async () => {
    let answer!: (rows: unknown[]) => void;
    const h = make([desktop('a', 'a', ['p'])]);
    await h.sync.onChanged(change(1, { op: 'rename', desktops: [] }));
    h.deps.list = heldOnce((r) => { answer = r; });
    const listing = h.sync.relist(null);
    const id = edit('desktop:setPlacement', { processId: 'p', placement: 'pane' });
    await h.sync.onChanged(change(2, { op: 'setPlacement', processId: 'p', origin: { clientId: 'gui', requestId: id }, self: true, desktops: row('pane') as never }));
    answer(row('drawer'));
    await listing;
    expect(h.calls.placement).toEqual([]);
  });
});

/**
 * A host's answer and what it announces reach the page by two ways nothing orders, and an answer can take seconds
 * (model `listing-older-than-a-change`). An answer from before a change must not stand in for one from after it.
 */
describe('a listing older than a change', () => {
  beforeEach(() => {
    resetOwnEdits();
    resetGoneDesktops();
  });

  /** A window whose listings the test answers one by one. */
  function slow(initial: Desktop[], opts: { awaitsRestore?: boolean } = {}) {
    const asked: Array<(rows: any[] | null) => void> = [];
    const base = make(initial);
    const sync = createDesktopSync({
      ...base.deps,
      ownWrites,
      list: () => new Promise((resolve) => { asked.push(resolve); }),
      ...opts
    });
    return { ...base, sync, asked };
  }
  const settle = async () => { for (let i = 0; i < 10; i++) await Promise.resolve(); };
  const row = (id: string, name = id, extra: Record<string, unknown> = {}) => ({ id, name, detachedAt: null, processes: [], ...extra });

  it('a second gap while the host is being listed asks again: the answer on its way is from before it', async () => {
    const { sync, asked, tabs } = slow([desktop('main')]);
    await sync.onChanged(change(1, { op: 'rename', desktops: [row('main')] }));
    void sync.onChanged(change(3, { op: 'rename', desktops: [row('main')] }));   // 2 was lost
    await settle();
    expect(asked).toHaveLength(1);
    void sync.onChanged(change(5, { op: 'rename', desktops: [row('main')] }));   // 4 was lost: it made `new`
    asked[0]([row('main')]);
    await settle();
    expect(asked).toHaveLength(2);
    asked[1]([row('main'), row('new')]);
    await settle();
    expect(tabs().map((d) => d.id)).toEqual(['main', 'new']);
  });

  it('a host that comes back is listed, even when the listing asked of its last connection is still out', async () => {
    const { sync, asked, tabs } = slow([desktop('main')]);
    sync.onSubscribed({ host: 'wsl://box', daemonInstanceId: 'd1', rev: 1 });
    void sync.onChanged(change(4, { host: 'wsl://box', op: 'rename', desktops: [] }));
    await settle();
    sync.onSubscribed({ host: 'wsl://box', daemonInstanceId: 'd2', rev: 0 });    // the host restarted meanwhile
    asked[0](null);                                                              // and the first question died with it
    await settle();
    expect(asked).toHaveLength(2);
    asked[1]([row('main'), row('made-there')]);
    await settle();
    expect(tabs().map((d) => d.id)).toContain('made-there');
  });

  it('a desktop closed in another window while it is being opened here is not opened', async () => {
    const { sync, asked, calls } = slow([desktop('main')]);
    await sync.onChanged(change(1, { op: 'rename', desktops: [row('main')] }));
    void sync.onChanged(change(2, { op: 'create', desktopId: 'n', desktops: [row('n')] }));
    await settle();
    void sync.onChanged(change(3, { op: 'detach', desktopId: 'n', desktops: [row('n', 'n', { detachedAt: 'x' })] }));
    asked[0]([row('main'), row('n')]);
    await settle();
    asked[1]?.([row('main'), row('n', 'n', { detachedAt: 'x' })]);
    await settle();
    expect(calls.open).toEqual([]);
  });

  it('what a change placed is not undone by the older rows of the one before it', async () => {
    const { sync, asked, calls } = slow([desktop('main')]);
    await sync.onChanged(change(1, { op: 'rename', desktops: [row('main')] }));
    const at = (kind: string) => [row('n', 'n', { processes: [{ id: 'p', placement: { kind } }] })];
    void sync.onChanged(change(2, { op: 'create', desktopId: 'n', desktops: at('pane') }));
    await settle();
    void sync.onChanged(change(3, { op: 'setPlacement', desktopId: 'n', desktops: at('drawer') }));
    asked[0](at('pane'));
    await settle();
    asked[1]?.(at('drawer'));
    await settle();
    expect(calls.placement.filter(([d]) => d === 'n').at(-1)).toEqual(['n', 'p', 'drawer']);
  });

  it('a listing taken although the host never stopped changing removes no panel', async () => {
    const tab = desktop('main', 'main', ['new']);
    tab.processes[0].type = 'panel' as any;
    const { deps } = slow([tab]);
    const asked: Array<(rows: any[]) => void> = [], removed: string[] = [];
    const sync = createDesktopSync({
      ...deps, list: () => new Promise((r) => { asked.push(r); }),
      remote: { ...deps.remote, addPanel: () => {}, removePanel: (p: string) => { removed.push(p); } } as any
    });
    await sync.onChanged(change(1, { op: 'rename', desktops: [row('main')] }));
    void sync.onChanged(change(3, { op: 'rename', desktops: [row('main')] }));
    for (let i = 0; i < 8; i++) {
      await settle();
      void sync.onChanged(change(4 + i, { op: 'rename', desktops: [row('main')] }));
      asked[i]([row('main')]);                 // from before the panel
    }
    await settle();
    expect(asked).toHaveLength(8);
    expect(removed).toEqual([]);
  });

  it('a process moved while this window was not told is moved by the listing', async () => {
    const { sync, asked, calls } = slow([desktop('a', 'a', ['p', 'q']), desktop('b')]);
    await sync.onChanged(change(1, { op: 'rename', desktops: [row('a')] }));
    void sync.onChanged(change(3, { op: 'rename', desktops: [row('a')] }));   // 2 moved p to b
    await settle();
    asked[0]([row('a', 'a', { processes: [{ id: 'q' }] }), row('b', 'b', { processes: [{ id: 'p' }] })]);
    await settle();
    expect(calls.relocate).toEqual([['p', 'b']]);
    expect(calls.left).toEqual([]);
  });

  it('a process moved to a desktop that is no tab here leaves the tab it was on; one no listing names stays', async () => {
    const { sync, asked, calls } = slow([desktop('a', 'a', ['p', 'q'])]);
    await sync.onChanged(change(1, { op: 'rename', desktops: [row('a')] }));
    const closed = row('closed', 'closed', { detachedAt: 'x', processes: [{ id: 'p' }] });
    void sync.onChanged(change(2, { op: 'moveProcess', processId: 'p', desktopId: 'closed', desktops: [row('a'), closed] }));
    await settle();
    asked[0]([row('a', 'a', { processes: [] }), closed]);
    await settle();
    expect(calls.left).toEqual(['p']);       // q is on no row: not proof that it is gone
  });

  it('what this window did while a host was being listed is not undone by the answer', async () => {
    const { sync, asked, calls, tabs, close, rename } = slow([desktop('main'), desktop('mine')]);
    await sync.onChanged(change(1, { op: 'rename', desktops: [row('main')] }));
    void sync.onChanged(change(3, { op: 'rename', desktops: [row('main')] }));
    await settle();
    const saved: Array<(v: unknown) => void> = [];
    vi.mocked(tryRequest).mockImplementation(() => new Promise<any>((r) => { saved.push(r); }));
    close('mine');
    sendLayoutCommand('desktop:close', { desktopId: 'mine' });
    rename('main', 'my name');
    sendLayoutCommand('desktop:rename', { desktopId: 'main', name: 'my name' });
    asked[0]([row('main'), row('mine')]);          // from before both
    await settle();
    expect(asked).toHaveLength(1);                 // not asked again until the host has them
    saved.forEach((r) => r({ ok: true, value: {} }));
    await settle();
    expect(asked).toHaveLength(2);
    asked[1]([row('main', 'my name'), row('mine', 'mine', { detachedAt: 'x' })]);
    await settle();
    expect(calls.open).toEqual([]);
    expect(tabs().map((d) => [d.id, d.name])).toEqual([['main', 'my name']]);
    vi.mocked(tryRequest).mockImplementation(() => Promise.resolve({ ok: true, value: {} }) as any);
  });

  it('what others did while this window was restoring is not lost: the restored desktops are listed again', async () => {
    // A restore waits for every host, so a rename on this computer can be seconds older than what is drawn.
    const { sync, asked, calls, tabs, show } = slow([], { awaitsRestore: true });
    await sync.onChanged(change(7, { op: 'rename', desktops: [row('main', 'after')] }));
    await sync.onChanged(change(8, { op: 'shutdown', removed: ['ended'] }));
    expect(asked).toHaveLength(0);
    show(desktop('main', 'before'), desktop('ended'));
    noteDesktopsRestored([{ id: 'main', host: null }, { id: 'ended', host: null }]);
    await settle();
    asked[0]([row('main', 'after')]);
    await settle();
    expect(tabs().map((d) => [d.id, d.name])).toEqual([['main', 'after']]);
    expect(calls.drop).toEqual(['ended']);
  });

  it('a panel peeled out, one put back and the tabs chosen while this window was restoring are not lost', async () => {
    const { deps, show } = slow([], { awaitsRestore: true });
    const added: string[] = [], removed: string[] = [], said: string[] = [], asked: Array<(rows: any[]) => void> = [];
    const sync = createDesktopSync({
      ...deps, awaitsRestore: true, list: () => new Promise((r) => { asked.push(r); }),
      remote: { ...deps.remote, addPanel: (d: string, p: { id: string }) => { added.push(`${d}/${p.id}`); }, removePanel: (p: string) => { removed.push(p); } } as any,
      paneTabs: { announced: (d: string) => { said.push(d); }, restore: () => {} } as any
    });
    resetGoneDesktops();
    void sync.onChanged(change(7, { op: 'addProcess', desktops: [row('main', 'main', { processes: [{ id: 'out', type: 'panel', command: 'c' }] })] }));
    void sync.onChanged(change(8, { op: 'paneTabs', desktopId: 'main', paneTabs: {} as any }));
    expect(said).toEqual(['main']);
    const main = desktop('main', 'main', ['shell', 'back']);
    main.processes[1].type = 'panel' as any;
    show(main);
    noteDesktopsRestored([{ id: 'main', host: null }]);
    await settle();
    asked[0]([row('main', 'main', { processes: [{ id: 'shell' }, { id: 'out', type: 'panel', command: 'c' }] })]);
    await settle();
    expect(added).toEqual(['main/out']);
    expect(removed).toEqual(['back']);
    expect(said).toEqual(['main', 'main']);     // again over what the restore drew
  });

  it('a terminal for a desktop made while this window was restoring is placed once that desktop is a tab', async () => {
    const { sync, asked, calls, show } = slow([], { awaitsRestore: true });
    void sync.onChanged(change(7, { op: 'create', desktopId: 'agent', desktops: [row('agent')] }));
    sync.onPlaceRequested({ process: 'run1', desktop: 'agent', desktopId: 'agent', sessionManagerId: 'sm1' });
    show(desktop('main'));
    noteDesktopsRestored([{ id: 'main', host: null }]);
    await settle();
    expect(calls.placed).toEqual([]);
    asked[0]([row('main'), row('agent')]);
    await settle();
    expect(calls.placed).toEqual([['agent', 'run1']]);
  });

  it('a terminal waits for the desktop made for it, not only for the last change heard', async () => {
    const { sync, asked, calls } = slow([desktop('main')]);
    await sync.onChanged(change(1, { op: 'rename', desktops: [row('main')] }));
    void sync.onChanged(change(2, { op: 'create', desktopId: 'agent', desktops: [row('agent')] }));
    void sync.onChanged(change(3, { op: 'rename', desktops: [row('main', 'renamed')] }));
    sync.onPlaceRequested({ process: 'run1', desktop: 'agent', desktopId: 'agent', sessionManagerId: 'sm1' });
    await settle();
    expect(calls.placed).toEqual([]);
    asked[0]([row('main'), row('agent')]);          // from before the rename, so it is asked again
    await settle();
    asked[1]?.([row('main', 'renamed'), row('agent')]);
    await settle();
    expect(calls.placed).toEqual([['agent', 'run1']]);
  });

  it('a restored tab whose desktop was shut down while its host was away goes when the host is back', async () => {
    const { sync, asked, tabs, show } = slow([], { awaitsRestore: true });
    show(desktop('main'), desktop('there'), desktop('here'));
    noteDesktopsRestored([{ id: 'main', host: null }, { id: 'there', host: 'wsl://box' }, { id: 'here', host: null }]);
    sync.onSubscribed({ host: 'wsl://box', daemonInstanceId: 'd1', rev: 4 });
    sync.onSubscribed({ host: 'wsl://box', daemonInstanceId: 'd1', rev: 6 });
    await settle();
    asked[0]([]);
    await settle();
    expect(tabs().map((d) => d.id)).toEqual(['main', 'here']);   // another host's are not this one's to end
  });
});
