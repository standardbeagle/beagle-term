import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

/**
 * Every way a process is docked, undocked or moved, over the REAL desktop, dock and pane stores, with a small
 * copy of the owning daemon's record (LayoutService) applying what the window sends.
 *
 * The shortcuts shipped broken because each act was tested alone, with one or two processes and only the acted
 * process looked at. So every act here goes through `act()`, which compares the WHOLE dock before and after, in
 * the window and in the daemon's record: exactly the named processes changed place, both agree on who is docked,
 * on the list order and on the front, no pane shows a docked process, and nothing was killed or started.
 *
 * What needs a browser (which keys reach what, where the caret is, the screen) is dock-situations.spec.ts.
 */

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {}),
  getConnectionStatus: vi.fn(() => 'connected')
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

// A session of its own per process, as the app has (the process id is the session key).
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    connectingMessageFor: () => null,
    getSessionManager: vi.fn((id: string) => ({ id, connectionKind: 'local', connectionUri: null, daemonInstanceId: 'daemon-A' })),
    getCwd: vi.fn(() => '/work'),
    createSessionManager: vi.fn((_kind: string, _uri: unknown, _cwd: unknown, key: string) =>
      Promise.resolve({ sessionManagerId: `sm-${key}` })),
    reconnect: vi.fn(),
    disconnect: vi.fn(() => Promise.resolve({ retained: false }))
  }
}));

import { desktopStore } from './desktop.svelte';
import { dockStore } from './dock.svelte';
import { processStore } from './process.svelte';
import { paneActions } from './pane-actions-live';
import { startDesktopSync } from './desktop-sync';
import { leaves } from '$lib/utils/pane-layout';

type Place = 'drawer' | 'pane';
interface Row {
  id: string; type: string; name?: string; command?: string | null; args?: string[] | null;
  sessionKey?: string | null; daemonProcessId?: string | null; daemonInstanceId?: string | null;
  placement?: { kind: Place; column: string | null };
}
interface DaemonDesktop { id: string; name: string; fg: string | null; detachedAt: string | null; rows: Row[]; columns?: { id: string; type: string }[] }

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}
const settle = async () => { for (let i = 0; i < 30; i++) await Promise.resolve(); };

/** The rules of LayoutService the window must agree with, and no more (LayoutServiceTests holds the original). */
class Daemon {
  desktops: DaemonDesktop[] = [];
  rev = 0;

  constructor() {
    mockSend.mockImplementation((type: string, payload: Record<string, unknown>) => {
      const before = this.wire();
      this.receive(type, payload);
      if (typeof payload?.originRequestId === 'string') this.confirm(type, payload, before);
    });
  }

  /**
   * What the real daemon sends back for a window's write: the answer, and the announcement with the window's own origin.
   * Ahead of it goes one about something else, made just before the write reached the daemon: its rows are the old ones,
   * and they arrive after the user's act (desktop-sync.ts, "your own edit wins over anything older").
   */
  confirm(type: string, payload: Record<string, unknown>, before: ReturnType<Daemon['wire']>): void {
    const older = { host: null, daemonInstanceId: 'daemon-A', rev: ++this.rev, op: 'updateProcess', origin: { clientId: null, requestId: null }, self: false, desktops: before };
    const echo = { host: null, daemonInstanceId: 'daemon-A', rev: ++this.rev, op: type.slice('desktop:'.length), origin: { clientId: 'gui', requestId: payload.originRequestId }, self: true, desktops: this.wire() };
    queueMicrotask(() => {
      emit('desktop:changed', older);
      emit(`${type}:result`, { correlationId: payload.correlationId, requestId: payload.requestId });
      emit('desktop:changed', echo);
    });
  }

  row(id: string): Row | undefined { return this.desktops.flatMap((d) => d.rows).find((r) => r.id === id); }
  ownerOf(id: string): DaemonDesktop { return this.desktops.find((d) => d.rows.some((r) => r.id === id))!; }

  setPlacement(id: string, kind: Place | undefined, column?: string): void {
    const d = this.ownerOf(id);
    const row = d.rows.find((r) => r.id === id)!;
    row.placement = { kind: kind ?? row.placement?.kind ?? 'pane', column: column ?? row.placement?.column ?? null };
  }

  receive(type: string, p: Record<string, unknown>): void {
    if (type === 'desktop:addProcess') {
      const given = p.process as Row & { isForeground?: boolean };
      const prior = this.row(given.id);
      for (const d of this.desktops) {
        if (!d.rows.some((r) => r.id === given.id)) continue;
        d.rows = d.rows.filter((r) => r.id !== given.id);
      }
      const to = this.desktops.find((d) => d.id === p.desktopId)!;
      to.rows.push({ ...given, placement: prior?.placement });
      if (given.isForeground || !to.fg) to.fg = given.id;
    } else if (type === 'desktop:removeProcess') {
      for (const d of this.desktops) {
        d.rows = d.rows.filter((r) => r.id !== p.processId);
        if (d.fg === p.processId) d.fg = d.rows[0]?.id ?? null;
      }
    } else if (type === 'desktop:setForeground') {
      const d = this.desktops.find((x) => x.id === p.desktopId);
      if (d?.rows.some((r) => r.id === p.processId)) d.fg = p.processId as string;
    } else if (type === 'desktop:setPlacement') {
      this.setPlacement(p.processId as string, p.placement as Place | undefined, p.column as string | undefined);
    } else if (type === 'desktop:setDockColumns') {
      const d = this.desktops.find((x) => x.id === p.desktopId)!;
      d.columns = p.columns as { id: string; type: string }[];
      for (const r of d.rows) {
        if (r.placement?.column && !d.columns.some((c) => c.id === r.placement!.column)) r.placement = { ...r.placement, column: null };
      }
    } else if (type === 'desktop:close') {
      this.desktops.find((d) => d.id === p.id)!.detachedAt = '2026-01-01T00:00:00Z';
    } else if (type === 'desktop:reattach') {
      this.desktops.find((d) => d.id === p.id)!.detachedAt = null;
      const correlationId = p.correlationId;
      queueMicrotask(() => emit('desktop:reattached', { correlationId, id: p.id, desktops: this.wire() }));
    }
  }

  wire(activeId = this.desktops[0]?.id) {
    return this.desktops.map((d, sortOrder) => ({
      id: d.id, name: d.name, sortOrder, isActive: d.id === activeId, foregroundProcessId: d.fg, detachedAt: d.detachedAt,
      dockColumns: d.columns, attachments: [],
      processes: d.rows.map((r) => ({
        ...r, state: 'running', isForeground: r.id === d.fg, placement: r.placement ? { ...r.placement } : undefined
      }))
    }));
  }

  /** Another window or a CLI changed `id`: announced to this one, which did not ask for it. */
  async byAnotherClient(id: string, kind: Place): Promise<void> {
    this.setPlacement(id, kind);
    await this.announce('setPlacement', this.ownerOf(id).id, id);
  }

  async announce(op: string, desktopId: string, processId: string): Promise<void> {
    const change = {
      host: null, daemonInstanceId: 'daemon-A', rev: ++this.rev, op, origin: { clientId: 'other', requestId: null }, self: false,
      desktopId, processId, desktops: this.wire().filter((d) => d.id === desktopId)
    };
    // Behind what was announced before it: the feed is one queue, in revision order (DesktopChangeFeed).
    queueMicrotask(() => emit('desktop:changed', change));
    await settle();
  }
}

let daemon: Daemon;
let stopSync: () => void = () => {};

const shell = (id: string): Row => ({ id, type: 'powershell', name: id, command: 'pwsh' });
/** A terminal tile as its record has it: its own session, its program running. */
const terminal = (id: string): Row => ({
  id, type: 'pty', name: id, command: 'htop', args: [], sessionKey: id, daemonProcessId: `run-${id}`, daemonInstanceId: 'daemon-A'
});
const chat = (id: string): Row => ({ id, type: 'agent', name: id, command: 'acp', sessionKey: `chat-${id}` });
const page = (id: string): Row => ({ id, type: 'browser', name: id, command: 'http://127.0.0.1/' });

/** Ctrl+Shift+D with the keyboard on no terminal and no card: the process in front. */
const chord = () => desktopStore.sendToDock({ cardProcessId: null, executionId: null });
const win = (d = 'd1') => desktopStore.desktops.find((x) => x.id === d)!;
const front = (d = 'd1') => win(d).foregroundProcessId;
const panesOf = (d = 'd1') => leaves(desktopStore.visiblePaneLayout(d)?.root);

/** Opens the window on `rows`, as a reload does. */
async function open(desktops: Array<{ id: string; rows: Row[]; fg?: string }>): Promise<void> {
  daemon.desktops = desktops.map((d) => ({ id: d.id, name: d.id, fg: d.fg ?? d.rows[0]?.id ?? null, detachedAt: null, rows: [...d.rows] }));
  emit('desktop:restored', { desktops: daemon.wire() });
  await settle();
}

/** A terminal tile running a program. `key` = the shell whose session it runs in (it can go back there), else its own. */
function tile(id: string, d = 'd1', key = id): string {
  const before = front(d);
  desktopStore.createPtyProcess(d, 'htop', [], `sm-${key}`, undefined, id, key);
  const block = desktopStore.executionsForDesktop(d).find((e) => e.outputs.some((o) => o.type === 'pty'))!;
  processStore.adoptProcess(`run-${id}`, `sm-${key}`, 'htop');
  desktopStore.recordInlinePtySession(block.id, `run-${id}`);
  if (before) desktopStore.foregroundProcess(d, before);
  return id;
}

/** A terminal typed at the prompt in front: a block, not a process. */
function inline(d = 'd1'): string {
  const owner = front(d)!;
  const id = desktopStore.createPtyExecution('htop', { args: [] })!;
  processStore.adoptProcess(`run-${id}`, `sm-${owner}`, 'htop');
  desktopStore.recordInlinePtySession(id, `run-${id}`);
  return id;
}

/** DockSidebar reconciles the dock it shows after each render; here there is no component to do it. */
function reconcile() {
  for (const d of desktopStore.desktops) dockStore.reconcile(d.id, d.processes.map((p) => p.id));
}

const placesInWindow = () => Object.fromEntries(desktopStore.desktops.flatMap((d) =>
  d.processes.map((p) => [p.id, `${d.id}:${dockStore.isDocked(d.id, p.id) ? 'drawer' : 'pane'}`])));
const placesInDaemon = () => Object.fromEntries(daemon.desktops.filter((d) => !d.detachedAt).flatMap((d) =>
  d.rows.map((r) => [r.id, `${d.id}:${r.placement?.kind ?? 'pane'}`])));

/** What must hold whatever was done. `why` names the act (a walk's seed and steps). */
function invariants(why: string): void {
  reconcile();
  expect(placesInWindow(), `${why}: the window and the daemon place every process the same`).toEqual(placesInDaemon());
  for (const d of desktopStore.desktops) {
    const held = daemon.desktops.find((x) => x.id === d.id)!;
    expect(d.processes.map((p) => p.id), `${why}: ${d.id}'s list order`).toEqual(held.rows.map((r) => r.id));
    // A row moved off a desktop by a re-add leaves that desktop's recorded front naming it; nobody reads it.
    const heldFront = held.rows.some((r) => r.id === held.fg) ? held.fg : null;
    expect(d.foregroundProcessId, `${why}: ${d.id}'s front, window and daemon`).toBe(heldFront);
    const docked = dockStore.dockedFor(d.id);
    expect(new Set(docked).size, `${why}: a card twice`).toBe(docked.length);
    // Each docked process is drawn once, or is in a column the user closed (what the status bar counts).
    const drawn = dockStore.drawnFor(d.id);
    const cards = drawn.flatMap((c) => dockStore.dockedInDrawn(d.id, c));
    expect(new Set(cards).size, `${why}: a card drawn twice`).toBe(cards.length);
    const closed = docked.filter((id) => !cards.includes(id));
    if (dockStore.view !== 'both' && drawn.length > 0) expect(closed, `${why}: a view of one kind leaves nothing out`).toEqual([]);
    const shown = new Set(drawn.flatMap((c) => c.from));
    expect(closed.filter((id) => shown.has(dockStore.columnOf(d.id, id))), `${why}: in a drawn column, and not drawn`).toEqual([]);
    expect(panesOf(d.id).filter((id) => docked.includes(id)), `${why}: a docked process drawn as a pane`).toEqual([]);
    if (d.processes.length === 0) continue;
    expect(d.processes.map((p) => p.id), `${why}: ${d.id} has something in front`).toContain(d.foregroundProcessId);
    const free = d.processes.filter((p) => !docked.includes(p.id) && p.state !== 'exited').map((p) => p.id);
    if (free.length > 0) expect(free, `${why}: ${d.id} shows a docked process in front of an undocked one`).toContain(d.foregroundProcessId);
  }
}

/** Does `fn`, then checks that exactly `moved` changed place (`gone`: no longer a process) and every invariant. */
async function act(why: string, fn: () => unknown, moved: Record<string, string | 'gone'>): Promise<void> {
  const before = placesInWindow();
  mockSend.mockClear();
  await fn();
  await settle();
  invariants(why);
  const expected: Record<string, string> = { ...before };
  for (const [id, to] of Object.entries(moved)) {
    if (to === 'gone') delete expected[id];
    else expected[id] = to;
  }
  expect(placesInWindow(), `${why}: exactly the named processes changed place`).toEqual(expected);
  const ended = mockSend.mock.calls.map(([t]) => t).filter((t) => t === 'process:kill' || t === 'process:spawn' || t === 'sm:disconnect');
  expect(ended, `${why}: placing a process never ends or starts one`).toEqual([]);
}

/** Docked by the user's own act here: its card is one that is drawn, whatever was closed. */
function expectDrawn(why: string, id: string, d = 'd1'): void {
  expect(dockStore.drawnFor(d).flatMap((c) => dockStore.dockedInDrawn(d, c)), `${why}: its card is drawn`).toContain(id);
}

/** A reload: the page forgets everything, and the daemon's record is all there is. */
async function reload(): Promise<void> {
  stopSync();
  dockStore.cleanup();
  desktopStore.cleanup();
  desktopStore.initialize();
  stopSync = startDesktopSync();
  emit('desktop:restored', { desktops: daemon.wire() });
  await settle();
}

beforeEach(() => {
  vi.useFakeTimers();
  handlers.clear();
  mockSend.mockReset();
  dockStore.cleanup();
  desktopStore.cleanup();
  daemon = new Daemon();
  desktopStore.initialize();
  stopSync = startDesktopSync();
  emit('desktop:subscribed', { host: null, daemonInstanceId: 'daemon-A', rev: 0 });
});

afterEach(() => {
  stopSync();
  desktopStore.cleanup();
  dockStore.cleanup();
  vi.clearAllTimers();
  vi.useRealTimers();
});

/** One desktop with every kind of process on it, and a second one beside it. */
async function everyKind(): Promise<void> {
  await open([
    { id: 'd1', rows: [shell('S1'), terminal('S2'), chat('A1'), page('B1')] },
    { id: 'd2', rows: [shell('S3')] }
  ]);
  tile('T1');            // a session of its own: it comes off the dock as a tile
  tile('M1', 'd1', 'S1'); // runs in S1's session: it goes back into S1's transcript
  invariants('the starting desktop');
}

const KINDS: Array<[string, string]> = [
  ['PowerShell tab', 'S1'], ['terminal tile', 'T1'], ['terminal of a shell', 'M1'], ['agent chat', 'A1'], ['browser panel', 'B1']
];

describe('docking: every way in, every kind, with others already docked', () => {
  const WAYS: Array<[string, (id: string) => unknown]> = [
    ['dockProcess (Ctrl+Shift+D)', (id) => desktopStore.dockProcess('d1', id)],
    ['a header\'s Dock', (id) => paneActions.toggleDock('d1', id)],
    ['dockStore directly (a window call, a column move)', (id) => dockStore.moveToColumn('d1', id, dockStore.columnsFor('d1')[0].id)],
    ['another window or bctl', (id) => daemon.byAnotherClient(id, 'drawer')]
  ];

  for (const [way, dock] of WAYS) {
    it.each(KINDS)(`${way}: %s, in front and behind, with 0, 1 and 3 docked`, async (_kind, id) => {
      for (const already of [0, 1, 3]) {
        for (const inFront of [true, false]) {
          await everyKind();
          const others = KINDS.map(([, k]) => k).filter((k) => k !== id);
          for (const o of others.slice(0, already)) desktopStore.dockProcess('d1', o);
          await settle();
          const other = others.at(-1)!;
          desktopStore.foregroundProcess('d1', inFront ? id : other);
          const why = `${way} ${id}, ${already} docked, ${inFront ? 'in front' : 'behind'}`;
          invariants(`before ${why}`);

          await act(why, () => dock(id), { [id]: 'd1:drawer' });

          if (!inFront) expect(front(), `${why}: the front is not the docked process's to change`).toBe(other);
          else expect(front(), `${why}: it left the front`).not.toBe(id);
          await reset();
        }
      }
    });
  }

  it('the last one standing: everything docked keeps a front, and the next undock takes it', async () => {
    await everyKind();
    for (const [, id] of KINDS) await act(`dock ${id}`, () => desktopStore.dockProcess('d1', id), { [id]: 'd1:drawer' });
    await act('dock the last, S2', () => desktopStore.dockProcess('d1', 'S2'), { S2: 'd1:drawer' });
    expect(dockStore.dockedFor('d1')).toHaveLength(6);
    expect(front()).not.toBeNull();

    // By another client: nothing here asked for it, and a docked process must still not stay in front of it.
    await act('another window undocks T1', () => daemon.byAnotherClient('T1', 'pane'), { T1: 'd1:pane' });
    expect(front()).toBe('T1');
  });

  it('a desktop\'s only process docks, stays typeable, and comes back', async () => {
    await open([{ id: 'd1', rows: [shell('S1')] }]);
    await act('dock the only process', () => desktopStore.dockProcess('d1', 'S1'), { S1: 'd1:drawer' });
    expect(front()).toBe('S1');
    expect(chord(), 'already docked: the chord has nothing to do').toMatchObject({ docked: false });
    await act('its card', () => desktopStore.foregroundProcess('d1', 'S1'), { S1: 'd1:pane' });
  });
});

describe('undocking: only the one asked for leaves the dock', () => {
  const WAYS: Array<[string, (id: string) => unknown]> = [
    ['a card (bring to front)', (id) => desktopStore.foregroundProcess('d1', id)],
    ['a header\'s Undock', (id) => paneActions.toggleDock('d1', id)],
    ['Show beside (a pane)', (id) => desktopStore.tileProcess('d1', id)],
    ['another window or bctl', (id) => daemon.byAnotherClient(id, 'pane')]
  ];

  for (const [way, undock] of WAYS) {
    it.each(KINDS.filter(([, id]) => id !== 'M1'))(`${way}: %s, from a full and a nearly full dock`, async (_kind, id) => {
      for (const free of [[], ['S2'], ['S2', 'M1']]) {
        await everyKind();
        for (const p of [...win().processes].filter((x) => !free.includes(x.id))) desktopStore.dockProcess('d1', p.id);
        await settle();
        const why = `${way} ${id}, free: ${free.join() || 'nothing'}`;
        const order = win().processes.map((p) => p.id);
        await act(why, () => undock(id), { [id]: 'd1:pane' });
        expect(win().processes.map((p) => p.id), `${why}: every process keeps its place`).toEqual(order);
        if (!way.startsWith('another')) expect([front(), ...panesOf()], `${why}: on screen`).toContain(id);
        await reset();
      }
    });
  }

  it('a terminal whose shell is on the desktop goes back into that shell, and nothing else moves', async () => {
    await everyKind();
    for (const id of ['S2', 'A1', 'M1', 'T1']) desktopStore.dockProcess('d1', id);
    await settle();
    await act('M1 back into S1', () => paneActions.toggleDock('d1', 'M1'), { M1: 'gone' });
    expect(front()).toBe('S1');
    expect(desktopStore.executionsForDesktop('d1').flatMap((e) => e.outputs).filter((o) => o.type === 'pty'))
      .toEqual([expect.objectContaining({ attachSessionId: 'run-M1' })]);
  });

  it('a terminal whose shell is itself docked comes out as a tile: undocking one never undocks the other', async () => {
    await everyKind();
    for (const id of ['S1', 'M1', 'T1']) desktopStore.dockProcess('d1', id);
    await settle();
    await act('M1 off the dock', () => paneActions.toggleDock('d1', 'M1'), { M1: 'd1:pane' });
    expect(front()).toBe('M1');
    expect(dockStore.dockedFor('d1')).toEqual(['S1', 'T1']);
  });
});

describe('docking a terminal typed at a prompt', () => {
  it('docks that terminal only, and the prompt stays in front; undocked, it is a block there again', async () => {
    await everyKind();
    for (const id of ['S2', 'T1', 'A1']) desktopStore.dockProcess('d1', id);
    desktopStore.foregroundProcess('d1', 'S1');
    const block = inline();
    const kept = inline();
    const places = placesInWindow();

    const docked = desktopStore.dockTerminal(block);
    expect(docked.ok).toBe(true);
    const id = (docked as { processId: string }).processId;
    await settle();
    invariants('dock the block');
    expect(placesInWindow()).toEqual({ ...places, [id]: 'd1:drawer' });
    expect(front()).toBe('S1');
    expect(win().processes.find((p) => p.id === id)).toMatchObject({ daemonProcessId: `run-${block}` });
    expect(desktopStore.getLiveInlinePtySession(kept), 'the other terminal keeps its process').toBe(`run-${kept}`);

    await act('its card', () => desktopStore.mergeTerminal('d1', id), { [id]: 'gone' });
    expect(front()).toBe('S1');
    expect(placesInWindow()).toEqual(places);
  });
});

describe('splits', () => {
  it.each(['S1', 'S2', 'A1'])('docking %s out of three panes leaves the other two on screen', async (id) => {
    await everyKind();
    desktopStore.dockProcess('d1', 'T1');
    desktopStore.foregroundProcess('d1', 'S1');
    desktopStore.tileProcess('d1', 'S2');
    desktopStore.tileProcess('d1', 'A1');
    expect(panesOf().sort()).toEqual(['A1', 'S1', 'S2']);
    desktopStore.focusSplitPane('d1', id);
    const others = ['A1', 'S1', 'S2'].filter((x) => x !== id);

    await act(`dock pane ${id}`, () => chord(), { [id]: 'd1:drawer' });

    expect(panesOf().sort()).toEqual(others);
    expect(others).toContain(front());
  });

  it('docking one of two panes leaves the other alone in front', async () => {
    await everyKind();
    desktopStore.tileProcess('d1', 'A1');
    await act('dock S1', () => chord(), { S1: 'd1:drawer' });
    expect(front()).toBe('A1');
    expect(panesOf()).toEqual([]);
  });

  it('docking a process shown alone over a split brings the split back, on its shell', async () => {
    await everyKind();
    desktopStore.tileProcess('d1', 'A1');
    desktopStore.foregroundProcess('d1', 'T1');
    expect(panesOf()).toEqual([]);
    await act('dock T1', () => desktopStore.dockProcess('d1', 'T1'), { T1: 'd1:drawer' });
    expect(panesOf().sort()).toEqual(['A1', 'S1']);
    expect(front()).toBe('S1');
  });

  it('a docked card dropped on a pane splits it, and only it leaves the dock', async () => {
    await everyKind();
    for (const id of ['T1', 'A1', 'B1']) desktopStore.dockProcess('d1', id);
    await act('T1 dropped on S1', () => desktopStore.dropProcessOnPane('d1', 'T1', 'd1', 'S1', { dir: 'h' }), { T1: 'd1:pane' });
    expect(panesOf().sort()).toEqual(['S1', 'T1']);
  });
});

describe('what the dock draws: minis and icons, one kind, a closed column', () => {
  /** T1 in the first column (minis), M1 in an icon column, S1 in front, the rest free. */
  async function twoColumns(): Promise<string> {
    await everyKind();
    const icons = dockStore.addColumn('d1', 'compact')!;
    desktopStore.dockProcess('d1', 'T1');
    dockStore.moveToColumn('d1', 'M1', icons);
    await settle();
    invariants('two columns');
    return icons;
  }
  const inColumn = (id: string) => dockStore.columnOf('d1', id);

  it('choosing a view moves nothing, and minis and icons puts each back in its own column', async () => {
    const icons = await twoColumns();
    for (const view of ['icons', 'minis', 'both', 'icons', 'both'] as const) await act(`view ${view}`, () => dockStore.setView(view), {});
    expect([inColumn('T1'), inColumn('M1')]).toEqual(['main', icons]);
  });

  it.each(['icons', 'minis'] as const)('docking and undocking in a view of %s only is the same one process', async (view) => {
    const icons = await twoColumns();
    dockStore.setView(view);
    await act('dock A1', () => desktopStore.dockProcess('d1', 'A1'), { A1: 'd1:drawer' });
    expectDrawn('dock A1', 'A1');
    await act('T1 off the dock', () => paneActions.toggleDock('d1', 'T1'), { T1: 'd1:pane' });
    await act('B1 dropped on the one column', () => dockStore.moveToColumn('d1', 'B1', `view:${view}`, 'M1'), { B1: 'd1:drawer' });
    expect(dockStore.dockedFor('d1')).toEqual(['B1', 'M1', 'A1']);
    await act('both again', () => dockStore.setView('both'), {});
    expect(inColumn('M1')).toBe(icons);
  });

  it('closing a column undocks nothing; what is in it can still leave the dock, and a new dock lands where it is seen', async () => {
    const icons = await twoColumns();
    await act('close the minis', () => dockStore.hideColumn('d1', 'main'), {});
    await act('dock A1', () => desktopStore.dockProcess('d1', 'A1'), { A1: 'd1:drawer' });
    expectDrawn('dock A1', 'A1');
    expect(inColumn('A1')).toBe(icons);
    await act('another window takes T1, in the closed column, off the dock', () => daemon.byAnotherClient('T1', 'pane'), { T1: 'd1:pane' });
    await act('another window docks it again', () => daemon.byAnotherClient('T1', 'drawer'), { T1: 'd1:drawer' });
    expect(dockStore.drawnFor('d1').map((c) => c.column.id), 'nobody here asked to see it').toEqual([icons]);
    await act('everything shown', () => dockStore.showHidden('d1'), {});
    expectDrawn('everything shown', 'T1');
  });

  it('with every column closed, the user\'s own dock opens the one it is in, and no other', async () => {
    await twoColumns();
    for (const c of [...dockStore.drawnFor('d1')]) dockStore.hideColumn('d1', c.column.id);
    await act('dock A1', () => desktopStore.dockProcess('d1', 'A1'), { A1: 'd1:drawer' });
    expectDrawn('dock A1', 'A1');
    expect(dockStore.drawnFor('d1')).toHaveLength(1);
  });

  it('a column closed on one desktop is open on the other', async () => {
    await twoColumns();
    desktopStore.dockProcess('d2', 'S3');
    await act('close d1\'s minis', () => dockStore.hideColumn('d1', 'main'), {});
    expectDrawn('d2', 'S3', 'd2');
  });
});

describe('two desktops', () => {
  it('docking on one leaves the other\'s dock and front alone', async () => {
    await everyKind();
    tile('T3', 'd2');
    await act('dock T3 on d2', () => desktopStore.dockProcess('d2', 'T3'), { T3: 'd2:drawer' });
    await act('dock S1 on d1', () => desktopStore.dockProcess('d1', 'S1'), { S1: 'd1:drawer' });
    expect(dockStore.dockedFor('d2')).toEqual(['T3']);
    expect(front('d2')).toBe('S3');
  });

  it('a pane moved to another desktop leaves that desktop\'s front where it was, after a reload too', async () => {
    await everyKind();
    await act('move T1', () => desktopStore.moveProcess('T1', 'd2'), { T1: 'd2:pane' });
    expect(front('d2')).toBe('S3');
    await reload();
    expect(front('d2')).toBe('S3');
  });

  it('a docked process moved to another desktop is docked there, as the daemon records it', async () => {
    await everyKind();
    for (const id of ['S1', 'T1', 'A1']) desktopStore.dockProcess('d1', id);
    await act('move docked T1', () => desktopStore.moveProcess('T1', 'd2'), { T1: 'd2:drawer' });
    expect(front('d2')).toBe('S3');
  });

  it('a docked process dropped on another desktop\'s pane is a pane there, after a reload too', async () => {
    await everyKind();
    for (const id of ['S1', 'T1']) desktopStore.dockProcess('d1', id);
    await act('T1 dropped on S3', () => desktopStore.dropProcessOnPane('d1', 'T1', 'd2', 'S3', { dir: 'h' }), { T1: 'd2:pane' });
    await reload();
    expect(dockStore.dockedFor('d2')).toEqual([]);
    expect(dockStore.dockedFor('d1')).toEqual(['S1']);
  });

  it('moving the front hands it to an undocked process, never to a card', async () => {
    await everyKind();
    for (const id of ['S1', 'T1', 'M1']) desktopStore.dockProcess('d1', id);
    desktopStore.foregroundProcess('d1', 'S2');
    await act('move S2', () => desktopStore.moveProcess('S2', 'd2'), { S2: 'd2:pane' });
    expect(['A1', 'B1']).toContain(front());
  });

  it('the console stays on its desktop, whichever way it is moved', async () => {
    await everyKind();
    await act('move S1', () => desktopStore.moveProcess('S1', 'd2'), {});
    await act('S1 dropped on S3', () => desktopStore.dropProcessOnPane('d1', 'S1', 'd2', 'S3', { dir: 'h' }), {});
    desktopStore.dockProcess('d1', 'S1');
    await act('docked S1 dropped on S3', () => desktopStore.dropProcessOnPane('d1', 'S1', 'd2', 'S3', { dir: 'h' }), {});
  });

  it('closed and reattached, a desktop has the dock and the front it had', async () => {
    await everyKind();
    tile('T3', 'd2');
    desktopStore.dockProcess('d2', 'T3');
    desktopStore.dockProcess('d1', 'S1');
    desktopStore.closeDesktop('d2');
    await settle();
    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d1']);
    desktopStore.reattachDesktop('d2');
    await settle();
    invariants('after the reattach');
    expect(dockStore.dockedFor('d2')).toEqual(['T3']);
    expect(dockStore.dockedFor('d1')).toEqual(['S1']);
    expect(front('d2')).toBe('S3');
  });
});

describe('a docked process that ends', () => {
  it('keeps its card when its program exits, and the front and the other cards stay put', async () => {
    await everyKind();
    for (const id of ['S2', 'T1', 'A1']) desktopStore.dockProcess('d1', id);
    await act('T1\'s program exits', () => emit('process:exited', { processId: 'run-T1', exitCode: 0, sessionManagerId: 'sm-T1' }), {});
    expect(win().processes.find((p) => p.id === 'T1')!.state).toBe('exited');
    expect(front()).toBe('S1');
  });

  // A docked terminal that had failed was opened from its card, and its desktop said "running" from then on.
  it('stays ended when it is brought to the front, and when it is docked again', async () => {
    await everyKind();
    desktopStore.dockProcess('d1', 'T1');
    emit('process:exited', { processId: 'run-T1', exitCode: 1, sessionManagerId: 'sm-T1' });
    await settle();
    const ended = () => win().processes.find((p) => p.id === 'T1')!;
    desktopStore.foregroundProcess('d1', 'T1');
    expect(front()).toBe('T1');
    expect(ended()).toMatchObject({ state: 'exited', exitCode: 1 });
    desktopStore.dockProcess('d1', 'T1');
    expect(ended()).toMatchObject({ state: 'exited', exitCode: 1 });
  });

  it('a tile that exits in front hands the front to an undocked process, never to a card', async () => {
    await everyKind();
    for (const id of ['S1', 'S2', 'M1']) desktopStore.dockProcess('d1', id);
    desktopStore.foregroundProcess('d1', 'T1');
    await act('T1 exits in front', () => emit('process:exited', { processId: 'run-T1', exitCode: 0, sessionManagerId: 'sm-T1' }), {});
    expect(['A1', 'B1']).toContain(front());
  });

  it('closing the one in front hands the front to an undocked process, never to a card', async () => {
    await everyKind();
    for (const id of ['S1', 'S2', 'M1']) desktopStore.dockProcess('d1', id);
    desktopStore.foregroundProcess('d1', 'T1');
    desktopStore.killProcess('d1', 'T1');
    await settle();
    invariants('close T1');
    expect(['A1', 'B1']).toContain(front());
    expect([...dockStore.dockedFor('d1')].sort()).toEqual(['M1', 'S1', 'S2']);
  });
});

describe('a reload', () => {
  it('a front docked while no window was open gives way to an undocked process', async () => {
    await everyKind();
    expect(front()).toBe('S1');
    daemon.setPlacement('S1', 'drawer'); // `bctl desktop dock`, with nobody to hand the front on
    await reload();
    reconcile();
    expect(dockStore.dockedFor('d1')).toEqual(['S1']);
    expect(front()).toBe('S2');
  });

  it.each([
    ['nothing', []], ['one', ['T1']], ['the shell that was first', ['S1']], ['all but the chat', ['S1', 'S2', 'T1', 'M1', 'B1']],
    ['everything', ['S1', 'S2', 'T1', 'M1', 'B1', 'A1']]
  ] as Array<[string, string[]]>)('brings back the same dock, order and columns: %s docked', async (_name, ids) => {
    await everyKind();
    const column = dockStore.addColumn('d1', 'compact')!;
    for (const id of ids) desktopStore.dockProcess('d1', id);
    if (ids[0]) dockStore.moveToColumn('d1', ids[0], column);
    await settle();
    const places = placesInWindow();
    const order = win().processes.map((p) => p.id);

    await reload();

    reconcile();
    expect(placesInWindow()).toEqual(places);
    expect(win().processes.map((p) => p.id)).toEqual(order);
    if (ids[0]) expect(dockStore.columnOf('d1', ids[0])).toBe(column);
    // A chat or a page takes the front itself once it is up again (desktop-restore noteRestoredFront).
    const free = order.filter((id) => !ids.includes(id) && id !== 'A1' && id !== 'B1');
    if (free.length > 0) expect(free, 'an undocked process is in front').toContain(front());
  });
});

/**
 * A seeded walk over every act, in any order: the fault that shipped needed three docked terminals and an agent in
 * front, which no one had written down. A failure prints its seed and the steps that led there.
 */
describe('a random walk over dock, undock, focus, split, move, close', () => {
  /** mulberry32: the same seed, the same walk. */
  function rng(seed: number): () => number {
    return () => {
      seed = (seed + 0x6d2b79f5) | 0;
      let t = Math.imul(seed ^ (seed >>> 15), 1 | seed);
      t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
      return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
  }

  it.each(Array.from({ length: 25 }, (_, i) => i + 1))('seed %i', async (seed) => {
    const random = rng(seed);
    const pick = <T>(xs: readonly T[]): T => xs[Math.floor(random() * xs.length)];
    await everyKind();
    tile('T3', 'd2');
    const steps: string[] = [];
    let made = 0;

    for (let i = 0; i < 40; i++) {
      const d = pick(['d1', 'd2']);
      const all = win(d).processes;
      const other = d === 'd1' ? 'd2' : 'd1';
      if (all.length === 0) { tile(`N${++made}`, d); continue; }
      const p = pick(all);
      const docked = dockStore.isDocked(d, p.id);
      const stays = p.type === 'powershell'; // a console does not leave its desktop
      const move = pick(['dock', 'header', 'foreground', 'chord', 'tile', 'unsplit', 'elsewhere', 'move', 'drop', 'column', 'columns', 'view', 'hide', 'show', 'close', 'new']);
      const why = () => `seed ${seed}: ${steps.join(' > ')}`;
      const to = (place: Place, on = d) => ({ [p.id]: `${on}:${place}` });
      steps.push(`${move} ${p.id}@${d}${docked ? '(docked)' : ''}`);

      switch (move) {
        case 'dock':
          await act(why(), () => desktopStore.dockProcess(d, p.id), to('drawer'));
          expectDrawn(why(), p.id, d);
          break;
        case 'view': await act(why(), () => dockStore.setView(pick(['both', 'icons', 'minis'])), {}); break;
        case 'hide': {
          const shown = dockStore.drawnFor(d);
          if (shown.length > 0) await act(why(), () => dockStore.hideColumn(d, pick(shown).column.id), {});
          break;
        }
        case 'show': await act(why(), () => dockStore.showHidden(d), {}); break;
        case 'header':
          await act(why(), () => paneActions.toggleDock(d, p.id),
            !docked ? to('drawer') : desktopStore.canMergeTerminal(d, p.id) ? { [p.id]: 'gone' } : to('pane'));
          break;
        case 'foreground':
          await act(why(), () => desktopStore.foregroundProcess(d, p.id), to('pane'));
          expect(front(d), why()).toBe(p.id);
          break;
        case 'chord': {
          desktopStore.setActiveDesktop(d);
          const f = front(d)!;
          await act(why(), () => chord(), { [f]: `${d}:drawer` });
          break;
        }
        case 'tile': await act(why(), () => desktopStore.tileProcess(d, p.id), to('pane')); break;
        case 'unsplit': await act(why(), () => desktopStore.closeSplit(d), {}); break;
        case 'elsewhere': await act(why(), () => daemon.byAnotherClient(p.id, docked ? 'pane' : 'drawer'), to(docked ? 'pane' : 'drawer')); break;
        case 'move': await act(why(), () => desktopStore.moveProcess(p.id, other), stays ? {} : to(docked ? 'drawer' : 'pane', other)); break;
        case 'drop': {
          const onto = front(other);
          if (!onto || dockStore.isDocked(other, onto)) break;
          await act(why(), () => desktopStore.dropProcessOnPane(d, p.id, other, onto, { dir: 'v' }), stays ? {} : to('pane', other));
          break;
        }
        case 'column': await act(why(), () => dockStore.moveToColumn(d, p.id, pick(dockStore.columnsFor(d)).id), to('drawer')); break;
        case 'columns': await act(why(), () => dockStore.columnsFor(d).length > 1
          ? dockStore.removeColumn(d, dockStore.columnsFor(d)[0].id) : dockStore.addColumn(d, 'compact'), {}); break;
        case 'close':
          if (p.type === 'agent' || all.length < 3) break; // a chat ends through its overlay
          desktopStore.killProcess(d, p.id);
          await settle();
          invariants(why());
          break;
        case 'new': if (all.length < 8) tile(`N${++made}`, d); invariants(why()); break;
      }
    }

    const places = placesInWindow();
    await reload();
    reconcile();
    expect(placesInWindow(), `seed ${seed}: after a reload, from ${steps.join(' > ')}`).toEqual(places);
  });
});

/** Back to an empty window inside one test. */
async function reset(): Promise<void> {
  stopSync();
  dockStore.cleanup();
  desktopStore.cleanup();
  desktopStore.initialize();
  stopSync = startDesktopSync();
  daemon.rev = 0;
  emit('desktop:subscribed', { host: null, daemonInstanceId: 'daemon-A', rev: 0 });
}
