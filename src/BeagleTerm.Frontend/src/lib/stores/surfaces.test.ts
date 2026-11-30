import { describe, it, expect, beforeEach, vi } from 'vitest';

const mockTryRequest = vi.hoisted(() => vi.fn());
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));

import { surfaces, parseSurface, MAX_SURFACES } from './surfaces.svelte';

const wire = (id: string, extra: Record<string, unknown> = {}) => ({
  id,
  ownerProcessId: 'p1',
  kind: 'markdown',
  placement: 'pinned',
  data: { markdown: 'hi' },
  actions: [{ id: 'approve', label: 'Approve', key: 'a', style: 'primary', effect: { type: 'event' } }],
  state: 'fresh',
  seq: 1,
  ...extra
});

describe('surfaces', () => {
  beforeEach(() => surfaces.reset());

  it('holds what a host posted, per process, stamped with the host', () => {
    surfaces.changed({ sessionId: 'sm1', surface: wire('note') });
    const [s] = surfaces.forProcess('p1');
    expect(s).toMatchObject({ id: 'note', sessionManagerId: 'sm1', placement: 'pinned' });
    expect(surfaces.forProcess('p2')).toEqual([]);
    expect(surfaces.forProcess('p1', 'panel')).toEqual([]);
  });

  it("finds a tile's surfaces by the daemon's id when the tile's own id differs", () => {
    // The owner is BEAGLE_PROCESS_ID (the daemon's id); a desktop tile is keyed by its layout id.
    surfaces.changed({ sessionId: 'sm1', surface: wire('q', { ownerProcessId: 'daemon-1', placement: 'panel' }) });
    expect(surfaces.forProcess('tile-1', 'panel')).toEqual([]);
    expect(surfaces.forProcess('tile-1', 'panel', 'daemon-1').map((s) => s.id)).toEqual(['q']);
    expect(surfaces.forProcess(null, 'panel', 'daemon-1')).toHaveLength(1);
    expect(surfaces.forProcess('tile-1', 'panel', 'daemon-2')).toEqual([]);
    // A console tile: its own id plus the live terminals running inside it.
    expect(surfaces.forProcess('console-1', 'panel', [undefined, 'pty-9', 'daemon-1']).map((s) => s.id)).toEqual(['q']);
    expect(surfaces.forProcess('console-1', 'panel', [])).toEqual([]);
  });

  it('never lets a late frame undo a newer one', () => {
    surfaces.changed({ sessionId: 'sm1', surface: wire('note', { seq: 5, title: 'new' }) });
    surfaces.changed({ sessionId: 'sm1', surface: wire('note', { seq: 3, title: 'old' }) });
    expect(surfaces.get('sm1', 'p1', 'note')?.title).toBe('new');
  });

  it("keeps each session manager's copy, and shows a surface once", () => {
    // The backend fans a host's frame out to every manager on it: two tabs, two copies.
    surfaces.changed({ sessionId: 'sm1', surface: wire('note', { seq: 1 }) });
    surfaces.changed({ sessionId: 'sm2', surface: wire('note', { seq: 1 }) });
    expect(surfaces.get('sm1', 'p1', 'note')).toBeDefined();
    expect(surfaces.get('sm2', 'p1', 'note')).toBeDefined();
    expect(surfaces.forProcess('p1')).toHaveLength(1);
    expect(surfaces.all).toHaveLength(1);
    // One tab going takes its copy only; the surface is still shown through the other.
    surfaces.removed({ sessionId: 'sm1', ownerProcessId: 'p1', id: 'note', reason: 'closed' });
    expect(surfaces.forProcess('p1').map((s) => s.sessionManagerId)).toEqual(['sm2']);
  });

  it('ignores a frame with no host, an unknown kind or no id', () => {
    surfaces.changed({ surface: wire('a') });
    surfaces.changed({ sessionId: 'sm1', surface: wire('b', { kind: 'script' }) });
    surfaces.changed({ sessionId: 'sm1', surface: { ...wire('c'), id: 7 } });
    expect(surfaces.all).toEqual([]);
  });

  it('is bounded', () => {
    for (let i = 0; i < MAX_SURFACES + 10; i++) surfaces.changed({ sessionId: 'sm1', surface: wire('s' + i) });
    expect(surfaces.all).toHaveLength(MAX_SURFACES);
  });
});

describe('ended surfaces', () => {
  beforeEach(() => {
    surfaces.reset();
    mockTryRequest.mockReset();
  });

  it('lists only what a gone terminal left, newest first', () => {
    surfaces.changed({ sessionId: 'sm1', surface: wire('live', { seq: 1 }) });
    surfaces.changed({ sessionId: 'sm1', surface: wire('old', { seq: 2, state: 'closed' }) });
    surfaces.changed({ sessionId: 'sm1', surface: wire('new', { seq: 3, state: 'closed', ownerProcessId: 'p2' }) });
    expect(surfaces.ended.map((s) => s.id)).toEqual(['new', 'old']);
  });

  it('asks the daemon to close each one and forgets those it closed', async () => {
    surfaces.changed({ sessionId: 'sm1', surface: wire('a', { seq: 1, state: 'closed' }) });
    surfaces.changed({ sessionId: 'sm1', surface: wire('b', { seq: 2, state: 'closed' }) });
    mockTryRequest.mockResolvedValue({ ok: true, value: {} });

    expect(await surfaces.dismissAll(surfaces.ended)).toBeNull();

    expect(mockTryRequest).toHaveBeenCalledTimes(2);
    for (const [method, args] of mockTryRequest.mock.calls) {
      expect(method).toBe('surface:dismiss');
      expect(args).toMatchObject({ sessionManagerId: 'sm1', ownerProcessId: 'p1' });
    }
    expect(surfaces.ended).toEqual([]);
  });

  it('keeps what the daemon refused, and says why', async () => {
    surfaces.changed({ sessionId: 'sm1', surface: wire('a', { seq: 1, state: 'closed' }) });
    surfaces.changed({ sessionId: 'sm1', surface: wire('b', { seq: 2, state: 'closed' }) });
    mockTryRequest.mockImplementation(async (_m: string, args: { id: string }) =>
      args.id === 'a'
        ? { ok: false, error: { message: 'Refused', payload: { code: 'not-yours' } } }
        : { ok: true, value: {} });

    expect(await surfaces.dismissAll(surfaces.ended)).toBe('Refused');
    expect(surfaces.ended.map((s) => s.id)).toEqual(['a']);
  });

  it("shows the daemon's consent question on the held terminal, and answers it as the user", async () => {
    // UserConsent posts this when another client asks to act on a terminal this window holds.
    surfaces.changed({
      sessionId: 'sm1',
      surface: wire('beagle-consent-1', {
        ownerProcessId: 'held', carrier: 'daemon', placement: 'panel',
        emitter: { processId: 'held', name: 'BeagleTerm' },
        title: 'Allow another client to kill this terminal?',
        actions: [
          { id: 'allow', label: 'Allow', style: 'danger', effect: { type: 'event' } },
          { id: 'deny', label: 'Deny', style: 'primary', effect: { type: 'event' } }
        ]
      })
    });
    const [q] = surfaces.forProcess('held', 'panel');
    expect(q.actions.map((a) => [a.id, a.effect.type])).toEqual([['allow', 'event'], ['deny', 'event']]);

    mockTryRequest.mockResolvedValue({ ok: true, value: { delivered: true } });
    expect(await surfaces.act(q, 'allow')).toBeNull();
    expect(mockTryRequest).toHaveBeenCalledWith('surface:action',
      { sessionManagerId: 'sm1', ownerProcessId: 'held', id: 'beagle-consent-1', actionId: 'allow' });
  });

  it('forgets one the daemon no longer has', async () => {
    surfaces.changed({ sessionId: 'sm1', surface: wire('a', { state: 'closed' }) });
    mockTryRequest.mockResolvedValue({ ok: false, error: { message: 'gone', payload: { code: 'no-surface' } } });
    await surfaces.dismiss(surfaces.ended[0]);
    expect(surfaces.ended).toEqual([]);
  });
});

describe('parseSurface', () => {
  it('reads an unknown effect as an event and an unknown placement as a panel', () => {
    const s = parseSurface(wire('x', { placement: 'everywhere', actions: [{ id: 'a', label: 'A', effect: { type: 'run' } }] }), 'sm1');
    expect(s?.placement).toBe('panel');
    expect(s?.actions[0].effect.type).toBe('event');
  });

  it('drops actions that are not actions', () => {
    const s = parseSurface(wire('x', { actions: [null, { id: 'a' }, { id: 'b', label: 'B' }] }), 'sm1');
    expect(s?.actions.map((a) => a.id)).toEqual(['b']);
  });
});
