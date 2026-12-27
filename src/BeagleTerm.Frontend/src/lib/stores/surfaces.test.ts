import { describe, it, expect, beforeEach, vi } from 'vitest';

const mockTryRequest = vi.hoisted(() => vi.fn());
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));

import { fileQuestionOfSurface, surfaces, parseSurface, MAX_SURFACES } from './surfaces.svelte';
import { questionFiles } from './question-files';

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

describe('the files on a form', () => {
  beforeEach(() => {
    surfaces.reset();
    questionFiles.reset();
    surfaces.useAsked(() => false);
    const replies: Record<string, unknown> = {
      'files:uploadBegin': { uploadId: 'u1', forAnswer: true },
      'files:uploadEnd': { path: '/h/x/a.txt', insert: '', name: 'a.txt', bytes: 2 },
      'surface:list': { surfaces: [] }
    };
    mockTryRequest.mockReset().mockImplementation(async (method: string) => ({ ok: true, value: replies[method] ?? {} }));
  });

  async function attached(extra: Record<string, unknown> = {}) {
    surfaces.changed({ sessionId: 'sm1', surface: wire('f', { kind: 'form', data: {}, ...extra }) });
    const files = questionFiles.of(fileQuestionOfSurface(surfaces.get('sm1', 'p1', 'f')!));
    files.add([new File(['ab'], 'a.txt')]);
    await vi.waitFor(() => expect(files.items[0].state).toBe('complete'));
    return files;
  }
  const exited = () => surfaces.removed({ sessionId: 'sm1', ownerProcessId: 'p1', id: 'f', reason: 'owner-exited' });

  it('are given up when its terminal ends, unless its question stays open', async () => {
    const asked = await attached();
    surfaces.useAsked(() => true);
    exited();
    expect(asked.items).toHaveLength(1);
    surfaces.useAsked(() => false);
    await surfaces.refresh('sm1');
    expect(asked.items).toHaveLength(1); // It is not shown any more: the question's post has them.
    questionFiles.reset();

    const alone = await attached();
    exited();
    expect(alone.items).toEqual([]);
    expect(mockTryRequest).toHaveBeenCalledWith('files:uploadAbort', expect.objectContaining({ uploadId: 'u1' }));
  });

  it('are given up when it stays to be read after its terminal ended, or is not listed any more', async () => {
    const pinned = await attached();
    surfaces.changed({ sessionId: 'sm1', surface: wire('f', { kind: 'form', data: {}, state: 'closed', seq: 2 }) });
    expect(pinned.items).toEqual([]);

    surfaces.reset();
    questionFiles.reset();
    const unlisted = await attached();
    await surfaces.refresh('sm1');
    expect(unlisted.items).toEqual([]);
  });

  it('stay when it is listed again', async () => {
    const files = await attached();
    mockTryRequest.mockImplementation(async () => ({ ok: true, value: { surfaces: [wire('f', { kind: 'form', data: {} })] } }));
    await surfaces.refresh('sm1');
    expect(files.items).toHaveLength(1);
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

describe('surfaces: reviews', () => {
  beforeEach(() => {
    surfaces.reset();
    mockTryRequest.mockReset();
  });

  it('reads the review mark the daemon set', () => {
    const s = parseSurface(wire('q', {
      review: { state: 'pending', since: '2026-12-01T10:00:00Z', cwd: '/src/app' }
    }), 'sm1');
    expect(s?.review).toMatchObject({ state: 'pending', since: '2026-12-01T10:00:00Z', cwd: '/src/app' });
    expect(parseSurface(wire('q', { review: { state: 'bogus', since: 'x' } }), 'sm1')?.review).toBeUndefined();
  });

  it('takes an answered review off the strip, and keeps a pending one on it', () => {
    surfaces.changed({ sessionId: 'sm1', surface: wire('a', { placement: 'panel', review: { state: 'pending', since: 't' } }) });
    surfaces.changed({ sessionId: 'sm1', surface: wire('b', { placement: 'panel', review: { state: 'submitted', since: 't' } }) });
    expect(surfaces.forProcess('p1', 'panel').map((s) => s.id)).toEqual(['a']);
    // Still held: answered is archived, not deleted.
    expect(surfaces.all.map((s) => s.id).sort()).toEqual(['a', 'b']);
  });

  it('sends a part of an answer as partial, and a whole one without', async () => {
    mockTryRequest.mockResolvedValue({ ok: true, value: {} });
    surfaces.changed({ sessionId: 'sm1', surface: wire('q') });
    await surfaces.act(surfaces.get('sm1', 'p1', 'q')!, 'upload', { part: 1 }, { partial: true });
    expect(mockTryRequest).toHaveBeenLastCalledWith('surface:action', expect.objectContaining({ actionId: 'upload', partial: true }));
    await surfaces.act(surfaces.get('sm1', 'p1', 'q')!, 'approve');
    expect(mockTryRequest.mock.lastCall?.[1]).not.toHaveProperty('partial');
  });

  it('shows a question that another window answered first as answered, with no error', async () => {
    surfaces.changed({ sessionId: 'sm1', surface: wire('q', { placement: 'panel', seq: 4, review: { state: 'pending', since: 't' } }) });
    mockTryRequest.mockResolvedValue({ ok: false, error: { message: 'Already answered on the desktop', payload: { code: 'answered' } } });
    expect(await surfaces.act(surfaces.get('sm1', 'p1', 'q')!, 'reject')).toBeNull();
    expect(surfaces.get('sm1', 'p1', 'q')?.review?.state).toBe('submitted');
    expect(surfaces.forProcess('p1', 'panel')).toEqual([]);
  });

  it('calls nothing unsent that got no reply: only a part of an answer, whose answer did not go', async () => {
    surfaces.changed({ sessionId: 'sm1', surface: wire('q', { seq: 4, review: { state: 'pending', since: 't' } }) });
    mockTryRequest.mockResolvedValue({ ok: false, error: { code: 'timeout', message: 'timed out', payload: undefined } });
    const q = surfaces.get('sm1', 'p1', 'q')!;
    expect(await surfaces.act(q, 'reject')).toBe('Its computer has not confirmed it, so it may or may not have arrived');
    expect(await surfaces.act(q, 'upload', { part: 1 }, { partial: true })).toBe('Not sent: its computer did not reply. Send it again');
    mockTryRequest.mockResolvedValue({ ok: false, error: { code: 'disconnected', message: 'the connection dropped', payload: undefined } });
    expect(await surfaces.act(q, 'reject')).toBe('Its computer has not confirmed it, so it may or may not have arrived');
    mockTryRequest.mockResolvedValue({ ok: false, error: { code: 'disconnected', message: 'the link is down', payload: { code: 'link-down' } } });
    expect(await surfaces.act(q, 'reject')).toBe('the link is down');
  });

  it('says of ticked rows what is known: not confirmed without a reply, not sent while the host is away', async () => {
    const waiting = { pick: { id: 'k1', state: 'waiting' } };
    surfaces.changed({ sessionId: 'sm1', surface: wire('tbl', waiting) });
    mockTryRequest.mockResolvedValue({ ok: false, error: { code: 'timeout', message: 'timed out', payload: undefined } });
    expect(await surfaces.usePick(surfaces.get('sm1', 'p1', 'tbl')!, ['1'])).toBe('Its computer has not confirmed it, so it may or may not have arrived');
    mockTryRequest.mockResolvedValue({ ok: false, error: { code: 'backend', message: 'The command is no longer waiting for rows', payload: { code: 'pick-ended' } } });
    expect(await surfaces.usePick(surfaces.get('sm1', 'p1', 'tbl')!, ['1'])).toBe('The command is no longer waiting for rows');
    mockTryRequest.mockClear();
    surfaces.changed({ sessionId: 'host:u@away:22', surface: wire('tbl', waiting) });
    expect(await surfaces.usePick(surfaces.get('host:u@away:22', 'p1', 'tbl')!, ['1'])).toBe('Not sent: its computer is away. Send it again when it is connected');
    expect(mockTryRequest).not.toHaveBeenCalled();
  });

  it('keeps a question that was asked again while its late answer was refused', async () => {
    surfaces.changed({ sessionId: 'sm1', surface: wire('q', { seq: 4, review: { state: 'pending', since: 't' } }) });
    mockTryRequest.mockImplementation(async () => {
      surfaces.changed({ sessionId: 'sm1', surface: wire('q', { seq: 6, review: { state: 'pending', since: 'u' } }) });
      return { ok: false, error: { message: 'Already answered', payload: { code: 'answered' } } };
    });
    expect(await surfaces.act(surfaces.get('sm1', 'p1', 'q')!, 'reject')).toBeNull();
    expect(surfaces.get('sm1', 'p1', 'q')?.review?.state).toBe('pending');
  });
});

describe('parseSurface', () => {
  it('puts what asks for the old overlay in the panel', () => {
    expect(parseSurface(wire('x', { placement: 'overlay' }), 'sm1')?.placement).toBe('panel');
  });

  it('reads an unknown effect as an event and an unknown placement as a panel', () => {
    const s = parseSurface(wire('x', { placement: 'everywhere', actions: [{ id: 'a', label: 'A', effect: { type: 'run' } }] }), 'sm1');
    expect(s?.placement).toBe('panel');
    expect(s?.actions[0].effect.type).toBe('event');
  });

  it('drops actions that are not actions', () => {
    const s = parseSurface(wire('x', { actions: [null, { id: 'a' }, { id: 'b', label: 'B' }] }), 'sm1');
    expect(s?.actions.map((a) => a.id)).toEqual(['b']);
  });

  it('what is posted or closed while a host is being listed stands: the listing may be from before it', async () => {
    surfaces.changed({ sessionId: 'sm1', surface: wire('closed-meanwhile') });
    let answer!: (v: unknown) => void;
    mockTryRequest.mockReturnValueOnce(new Promise((r) => { answer = r; }));
    const listing = surfaces.refresh('sm1');
    surfaces.changed({ sessionId: 'sm1', surface: wire('posted-meanwhile', { seq: 2 }) });
    surfaces.removed({ sessionId: 'sm1', ownerProcessId: 'p1', id: 'closed-meanwhile' });
    surfaces.removed({ sessionId: 'sm1', ownerProcessId: 'p1', id: 'never-seen-here' });
    answer({ ok: true, value: { surfaces: [wire('closed-meanwhile'), wire('never-seen-here'), wire('listed')] } });
    await listing;
    expect(surfaces.forProcess('p1').map((s) => s.id).sort()).toEqual(['listed', 'posted-meanwhile']);

    // And only while it was out: the next listing is the host's word again.
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: { surfaces: [wire('listed')] } });
    await surfaces.refresh('sm1');
    expect(surfaces.forProcess('p1').map((s) => s.id)).toEqual(['listed']);
  });
});
