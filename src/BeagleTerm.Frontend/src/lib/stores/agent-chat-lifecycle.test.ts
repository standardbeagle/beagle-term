import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers, connectionListeners, mockReport } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  connectionListeners: new Set<(change: { status: string }) => void>(),
  mockReport: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn((listener: (change: { status: string }) => void) => {
    connectionListeners.add(listener);
    return () => connectionListeners.delete(listener);
  })
}));

vi.mock('./agent-close', () => ({ reportUnconfirmedStartClose: (...a: unknown[]) => mockReport(...a) }));

import {
  createAgentChatLifecycle, heldSessionCounts, HELD_SESSION_FULL_MS, MAX_AGED_HELD_EVENTS, watchCreateOn,
  type AgentChatAdapter, type PendingStart
} from './agent-chat-lifecycle';
import { interruptions } from './interruptions.svelte';

/** A protocol double: every send is recorded; abandoned creates are answered by `answerCreate`. */
function harness(opts: { renew?: boolean; recordUnmounted?: boolean } = {}) {
  let n = 0;
  let sessionCorrelation = 'c-0';
  const creates: string[] = [];
  const attaches: { sessionId: string; correlationId: string; takeover?: string }[] = [];
  const closed: string[] = [];
  const forgotten: string[] = [];
  const recorded: string[] = [];
  const watchers = new Map<string, { created(id: string, resumeRefused?: boolean): void; refused(): void }>();
  const silent: { kind: string; retry: () => void }[] = [];
  const slot = { pendingStart: null as PendingStart | null, replacedAttempts: new Set<string>() };

  const adapter: AgentChatAdapter = {
    label: 'the agent',
    what: '/acp agent chat',
    sessionManagerId: 'sm-1',
    createSilenceMs: 1000,
    attachSilenceMs: 500,
    sendCreate: () => {
      const id = opts.renew ? sessionCorrelation : `c-${++n}`;
      creates.push(id);
      return id;
    },
    sendAttach: (sessionId, takeover) => {
      const correlationId = opts.renew ? sessionCorrelation : `c-${++n}`;
      attaches.push({ sessionId, correlationId, ...(takeover ? { takeover } : {}) });
      return correlationId;
    },
    close: (id) => { closed.push(id); },
    forgetRecord: (id) => { forgotten.push(id); },
    watchCreate: (correlationId, outcome) => {
      watchers.set(correlationId, outcome);
      return () => watchers.delete(correlationId);
    },
    ...(opts.recordUnmounted ? { recordUnmountedBinding: (id: string) => { recorded.push(id); } } : {})
  };

  const lifecycle = createAgentChatLifecycle(adapter, {
    onSilent: (kind, retry) => { silent.push({ kind, retry }); },
    renewCorrelationId: opts.renew ? () => { sessionCorrelation = `c-${++n}`; } : undefined
  }, slot);

  return {
    lifecycle, adapter, slot, creates, attaches, closed, forgotten, recorded, watchers, silent,
    answerCreate: (correlationId: string, sessionId: string, resumeRefused?: boolean) =>
      watchers.get(correlationId)?.created(sessionId, resumeRefused)
  };
}

beforeEach(() => {
  vi.useFakeTimers();
  handlers.clear();
  connectionListeners.clear();
  mockReport.mockClear();
  interruptions.reset();
});

afterEach(() => {
  vi.useRealTimers();
});

describe('binding', () => {
  it('binds only on the answer to the attempt in flight, and only once', () => {
    const h = harness();
    h.lifecycle.create();
    const [id] = h.creates;

    expect(h.lifecycle.bind('someone-else', 's-x')).toBe(false);
    expect(h.lifecycle.bind(undefined, 's-x')).toBe(false);
    expect(h.lifecycle.bind(id, 's-1')).toBe(true);
    expect(h.lifecycle.bind(id, 's-2')).toBe(false);
    expect(h.lifecycle.boundSessionId).toBe('s-1');
    expect(h.slot.pendingStart).toBeNull();
  });

  it('a retried attach binds on ITS id; the abandoned attempt\'s created is ignored', () => {
    const h = harness();
    h.lifecycle.attach('s-old');
    const first = h.attaches[0].correlationId;
    vi.advanceTimersByTime(500);
    expect(h.silent.map((s) => s.kind)).toEqual(['attach']);

    h.silent[0].retry();
    const second = h.attaches[1].correlationId;
    expect(second).not.toBe(first);

    // The host answers both attempts, each under its own id: only the current one binds.
    expect(h.lifecycle.bind(first, 's-old')).toBe(false);
    expect(h.lifecycle.bind(second, 's-old')).toBe(true);
  });

  it('a create answered late, after its silence but before any retry, still binds', () => {
    const h = harness();
    h.lifecycle.create();
    vi.advanceTimersByTime(1000);
    expect(h.silent).toHaveLength(1);
    expect(h.lifecycle.bind(h.creates[0], 's-late')).toBe(true);
  });

  it('a retried create closes the agent the abandoned create turns into', () => {
    const h = harness({ renew: true });
    h.lifecycle.create();
    const abandoned = h.creates[0];
    vi.advanceTimersByTime(1000);
    h.silent[0].retry();
    expect(h.creates).toHaveLength(2);
    expect(h.creates[1]).not.toBe(abandoned);

    h.answerCreate(abandoned, 's-orphan');
    expect(h.closed).toEqual(['s-orphan']);
    expect(h.lifecycle.bind(abandoned, 's-orphan')).toBe(false);
    expect(h.lifecycle.bind(h.creates[1], 's-new')).toBe(true);
  });

  it('a remount resumes the start in flight instead of sending it again', () => {
    const h = harness();
    h.lifecycle.create();
    h.lifecycle.teardown(false);

    // The remounted chat shares the session (and so its slot), not the component's state.
    const remount = createAgentChatLifecycle(h.adapter, { onSilent: () => {} }, h.slot);
    expect(remount.resumePending()).toBe(true);
    expect(h.creates).toHaveLength(1);
    expect(remount.bind(h.creates[0], 's-1')).toBe(true);
  });
});

describe('a refused attach', () => {
  it('forgets the record only on the host\'s proof the session is gone', () => {
    const h = harness();
    h.lifecycle.attach('s-1');
    expect(h.lifecycle.refuseAttach({ code: 'session-gone', error: 'gone' })).toBeNull();
    expect(h.forgotten).toEqual(['s-1']);
    expect(h.lifecycle.replaying).toBe(false);
  });

  it('held by another window: offers a takeover naming the holder, under a fresh attempt', () => {
    const h = harness();
    h.lifecycle.attach('s-1');
    const offer = h.lifecycle.refuseAttach({ code: 'held-elsewhere', holderClientId: 'client-2', error: 'held' })!;
    expect(offer.actionLabel).toBe('Take over');
    expect(h.forgotten).toEqual([]);

    offer.onRetry();
    expect(h.attaches[1]).toMatchObject({ sessionId: 's-1', takeover: 'client-2' });
    expect(h.attaches[1].correlationId).not.toBe(h.attaches[0].correlationId);
  });

  it('anything else is unverified: the record stays, the loss is reported with a retry', () => {
    const h = harness();
    h.lifecycle.attach('s-1');
    const offer = h.lifecycle.refuseAttach({ error: 'bridge not registered' })!;
    expect(offer.message).toBe('bridge not registered');
    expect(h.forgotten).toEqual([]);
    expect(interruptions.reasonFor('s-1')).toBe('unverified');
    offer.onRetry();
    expect(h.attaches).toHaveLength(2);
  });
});

describe('teardown', () => {
  it('an incidental unmount ends nothing', () => {
    const h = harness();
    h.lifecycle.create();
    h.lifecycle.bind(h.creates[0], 's-1');
    h.lifecycle.teardown(false);
    expect(h.closed).toEqual([]);
  });

  it('closing ends the bound session — unless it is gone, or closed to be restarted', () => {
    const bound = harness();
    bound.lifecycle.create();
    bound.lifecycle.bind(bound.creates[0], 's-1');
    bound.lifecycle.teardown(true);
    expect(bound.closed).toEqual(['s-1']);

    const gone = harness();
    gone.lifecycle.adopt('s-2');
    gone.lifecycle.markGone();
    gone.lifecycle.teardown(true);
    expect(gone.closed).toEqual([]);

    const restarting = harness();
    restarting.lifecycle.adopt('s-3');
    restarting.lifecycle.requestRestart();
    restarting.lifecycle.teardown(true);
    expect(restarting.closed).toEqual([]);
  });

  it('closing during an attach closes the session it named', () => {
    const h = harness();
    h.lifecycle.attach('s-1');
    h.lifecycle.teardown(true);
    expect(h.closed).toEqual(['s-1']);
  });

  it('closing before a create is answered closes what it turns into, or reports silence', () => {
    const answered = harness();
    answered.lifecycle.create();
    answered.lifecycle.teardown(true);
    answered.answerCreate(answered.creates[0], 's-late');
    expect(answered.closed).toEqual(['s-late']);

    const silent = harness();
    silent.lifecycle.create();
    silent.lifecycle.teardown(true);
    vi.advanceTimersByTime(1000);
    expect(mockReport).toHaveBeenCalledWith('the agent');
    // Reported once, and an agent that starts after all is still closed.
    vi.advanceTimersByTime(5000);
    expect(mockReport).toHaveBeenCalledTimes(1);
    silent.answerCreate(silent.creates[0], 's-later');
    expect(silent.closed).toEqual(['s-later']);
  });

  it('an agent the retried create started long after is still closed', () => {
    const h = harness();
    h.lifecycle.create();
    vi.advanceTimersByTime(1000);
    h.silent[0].retry();
    vi.advanceTimersByTime(5000);
    h.answerCreate(h.creates[0], 's-late');
    expect(h.closed).toEqual(['s-late']);
  });

  it('the recovered chat a restart replaced is closed once the new session exists, not before', () => {
    const h = harness();
    h.lifecycle.setSuperseded('s-recovered');
    h.lifecycle.create();
    expect(h.closed).toEqual([]);
    h.lifecycle.bind(h.creates[0], 's-new');
    expect(h.closed).toEqual(['s-recovered']);
  });

  it('a recovered chat the agent refused to resume is kept: it is the only copy of the conversation', () => {
    const h = harness();
    h.lifecycle.setSuperseded('s-recovered');
    h.lifecycle.create();
    expect(h.lifecycle.bind(h.creates[0], 's-fresh', true)).toBe(true);
    expect(h.closed).toEqual([]);
    // Closing the fresh chat ends the fresh session alone.
    h.lifecycle.teardown(true);
    expect(h.closed).toEqual(['s-fresh']);
  });
});

describe('a create answered while no chat is mounted', () => {
  /** The chat remounts: same session (and slot), a fresh lifecycle. */
  const remount = (h: ReturnType<typeof harness>) =>
    createAgentChatLifecycle(h.adapter, { onSilent: () => {} }, h.slot);

  it('is recorded at once, kept on the slot, and bound by the remount — never sent again', () => {
    const h = harness({ recordUnmounted: true });
    h.lifecycle.create();
    const [id] = h.creates;
    h.lifecycle.teardown(false);

    // The component is gone; the store still hears the answer to its create.
    h.answerCreate(id, 's-1');
    expect(h.recorded).toEqual(['s-1']);
    expect(h.slot.pendingStart).toEqual({ kind: 'answered', correlationId: id, sessionId: 's-1' });
    expect(h.watchers.size).toBe(0);
    expect(h.closed).toEqual([]);

    const next = remount(h);
    // Not resumed (its answer has already arrived) — taken, and bound.
    expect(next.resumePending()).toBe(false);
    expect(next.takeAnswered()).toBe('s-1');
    expect(next.boundSessionId).toBe('s-1');
    expect(h.slot.pendingStart).toBeNull();
    expect(h.creates).toHaveLength(1);
    // Bound once: the same answer cannot bind it again.
    expect(next.bind(id, 's-1')).toBe(false);
  });

  it.each([
    { resumeRefused: true, closed: [] as string[] },
    { resumeRefused: false, closed: ['s-recovered'] }
  ])('the remount learns whether the resume was refused ($resumeRefused)', ({ resumeRefused, closed }) => {
    const h = harness({ recordUnmounted: true });
    h.lifecycle.setSuperseded('s-recovered');
    h.lifecycle.create();
    h.lifecycle.teardown(false);
    h.answerCreate(h.creates[0], 's-1', resumeRefused);

    const next = remount(h);
    next.setSuperseded('s-recovered');
    expect(next.takeAnswered()).toBe('s-1');
    expect(h.closed).toEqual(closed);
  });

  it('a remount before the answer takes the start back from the store, and binds it itself', () => {
    const h = harness({ recordUnmounted: true });
    h.lifecycle.create();
    const [id] = h.creates;
    h.lifecycle.teardown(false);
    expect(h.watchers.has(id)).toBe(true);

    const next = remount(h);
    expect(next.takeAnswered()).toBeNull();
    expect(next.resumePending()).toBe(true);
    // The store's watcher is gone: the answer is the mounted chat's alone to bind.
    expect(h.watchers.has(id)).toBe(false);
    expect(next.bind(id, 's-1')).toBe(true);
    expect(h.recorded).toEqual([]);
  });

  it('closed or reopened while unmounted: the session it turns into is closed, not recorded', () => {
    const h = harness({ recordUnmounted: true });
    h.lifecycle.create();
    const [id] = h.creates;
    h.lifecycle.teardown(false);

    // AiChatSession.close() / open() reset the slot without any component to run a teardown.
    h.slot.pendingStart = null;
    h.answerCreate(id, 's-orphan');

    expect(h.closed).toEqual(['s-orphan']);
    expect(h.recorded).toEqual([]);
    expect(h.slot.pendingStart).toBeNull();
  });

  it('a create answered long after it went silent, still unmounted, is recorded all the same', () => {
    const h = harness({ recordUnmounted: true });
    h.lifecycle.create();
    h.lifecycle.teardown(false);
    vi.advanceTimersByTime(5000);
    h.answerCreate(h.creates[0], 's-late');
    expect(h.recorded).toEqual(['s-late']);
    expect(remount(h).takeAnswered()).toBe('s-late');
  });

  it('a refusal or silence while unmounted leaves the start for the remount to report', () => {
    const refused = harness({ recordUnmounted: true });
    refused.lifecycle.create();
    refused.lifecycle.teardown(false);
    refused.watchers.get(refused.creates[0])!.refused();
    expect(refused.slot.pendingStart).toEqual({ kind: 'create', correlationId: refused.creates[0] });
    expect(refused.watchers.size).toBe(0);

    const silent = harness({ recordUnmounted: true });
    silent.lifecycle.create();
    silent.lifecycle.teardown(false);
    vi.advanceTimersByTime(1000);
    expect(silent.watchers.size).toBe(1);
    expect(silent.slot.pendingStart).toEqual({ kind: 'create', correlationId: silent.creates[0] });
    expect(mockReport).not.toHaveBeenCalled();
  });

  it('an adapter that cannot record without its component keeps the old behaviour', () => {
    const h = harness();
    h.lifecycle.create();
    h.lifecycle.teardown(false);
    expect(h.watchers.size).toBe(0);
    expect(remount(h).resumePending()).toBe(true);
  });

  it('nothing is handed over for a chat that is bound, attaching, or was closed', () => {
    const bound = harness({ recordUnmounted: true });
    bound.lifecycle.create();
    bound.lifecycle.bind(bound.creates[0], 's-1');
    bound.lifecycle.teardown(false);

    const attaching = harness({ recordUnmounted: true });
    attaching.lifecycle.attach('s-2');
    attaching.lifecycle.teardown(false);

    const closed = harness({ recordUnmounted: true });
    closed.lifecycle.create();
    closed.lifecycle.teardown(true);
    // The close's own watcher (closeWhenCreated) — and it closes, it never records.
    closed.answerCreate(closed.creates[0], 's-3');

    expect(bound.watchers.size + attaching.watchers.size).toBe(0);
    expect(closed.recorded).toEqual([]);
    expect(closed.closed).toEqual(['s-3']);
  });
});

describe('session events while no chat is mounted', () => {
  function deliver(type: string, payload: unknown) {
    for (const h of [...(handlers.get(type) ?? [])]) h(payload);
  }

  /** A mount: a fresh lifecycle over the same session (slot), its handlers registered through it. */
  function mount(h: ReturnType<typeof harness>, onHeldDropped?: (count: number) => void) {
    const seen: { type: string; payload: unknown }[] = [];
    const lifecycle = createAgentChatLifecycle(h.adapter, { onSilent: () => {}, onHeldDropped }, h.slot);
    const unsubs = ['x:created', 'x:delta'].map((type) =>
      lifecycle.on<{ correlationId?: string; sessionId: string }>(type, (payload) => {
        if (type === 'x:created' && !lifecycle.bind(payload.correlationId, payload.sessionId)) return;
        seen.push({ type, payload });
      }));
    /** As a chat's teardown does it: its handlers go, then the lifecycle decides what to hold. */
    const unmount = (closing = false) => {
      for (const unsub of unsubs) unsub();
      lifecycle.teardown(closing);
    };
    return { lifecycle, seen, unmount };
  }

  it('a bound chat\'s are held and handed to the remount, in order, once', () => {
    const h = harness();
    const first = mount(h);
    first.lifecycle.adopt('held-1');
    first.unmount();

    deliver('x:delta', { sessionId: 'held-1', content: 'a' });
    deliver('x:delta', { sessionId: 'someone-else', content: 'x' });
    deliver('x:delta', { sessionId: 'held-1', content: 'b' });

    const next = mount(h);
    next.lifecycle.adopt('held-1');
    expect(next.seen).toEqual([]);
    next.lifecycle.deliverHeld();
    expect(next.seen.map((e) => (e.payload as { content: string }).content)).toEqual(['a', 'b']);

    // Released: live from here, through the mounted handler alone.
    deliver('x:delta', { sessionId: 'held-1', content: 'c' });
    next.lifecycle.deliverHeld();
    expect(next.seen.map((e) => (e.payload as { content: string }).content)).toEqual(['a', 'b', 'c']);
  });

  it('an attach answered and replayed while unmounted binds on the remount and replays as history', () => {
    const h = harness();
    const first = mount(h);
    first.lifecycle.attach('held-2');
    const { correlationId } = h.attaches[0];
    first.unmount();

    deliver('x:created', { sessionId: 'held-2', correlationId });
    deliver('x:delta', { sessionId: 'held-2', content: 'replayed' });

    const next = mount(h);
    expect(next.lifecycle.resumePending()).toBe(true);
    next.lifecycle.deliverHeld();
    expect(next.lifecycle.boundSessionId).toBe('held-2');
    expect(next.seen.map((e) => e.type)).toEqual(['x:created', 'x:delta']);
    // Still inside the replay: the host's closing statement says what is live.
    expect(next.lifecycle.replaying).toBe(true);
    expect(h.attaches).toHaveLength(1);
  });

  it('what a create answered while unmounted says next is the remount\'s too', () => {
    const h = harness({ recordUnmounted: true });
    const first = mount(h);
    first.lifecycle.create();
    first.unmount();

    h.answerCreate(h.creates[0], 'held-3');
    deliver('x:delta', { sessionId: 'held-3', content: 'answer to the initial prompt' });

    const next = mount(h);
    expect(next.lifecycle.takeAnswered()).toBe('held-3');
    next.lifecycle.deliverHeld();
    expect(next.seen.map((e) => (e.payload as { content: string }).content)).toEqual(['answer to the initial prompt']);
  });

  it('an overflowing hold keeps the newest and says how many it lost, before delivering', () => {
    const h = harness();
    const first = mount(h);
    first.lifecycle.adopt('held-4');
    first.unmount();
    for (let i = 0; i < 20_005; i++) deliver('x:delta', { sessionId: 'held-4', content: String(i) });

    const order: string[] = [];
    const next = mount(h, (count) => order.push(`dropped ${count}`));
    next.lifecycle.adopt('held-4');
    next.lifecycle.deliverHeld();
    order.push(`first ${(next.seen[0].payload as { content: string }).content}`);
    expect(order).toEqual(['dropped 5', 'first 5']);
    expect(next.seen).toHaveLength(20_000);
    expect((next.seen.at(-1)!.payload as { content: string }).content).toBe('20004');
  });

  it('nothing is held for a chat that was closed, or whose session is gone', () => {
    const closed = harness();
    const a = mount(closed);
    a.lifecycle.adopt('held-5');
    a.unmount(true);

    const gone = harness();
    const b = mount(gone);
    b.lifecycle.adopt('held-6');
    b.lifecycle.markGone();
    b.unmount();

    expect(handlers.get('x:delta')?.size ?? 0).toBe(0);
  });

  it('a hold no remount takes ages out to its newest events, and the remount says what it lost', () => {
    vi.useFakeTimers();
    try {
      const h = harness();
      const first = mount(h);
      first.lifecycle.adopt('held-7');
      first.unmount();
      for (let i = 0; i < 3_000; i++) deliver('x:delta', { sessionId: 'held-7', content: String(i) });
      const before = heldSessionCounts().events;

      vi.advanceTimersByTime(HELD_SESSION_FULL_MS);
      expect(heldSessionCounts().events).toBe(before - 3_000 + MAX_AGED_HELD_EVENTS);

      // Still listening: what the agent says last (its idle) is not missed.
      deliver('x:delta', { sessionId: 'held-7', content: 'idle' });

      const dropped: number[] = [];
      const next = mount(h, (count) => dropped.push(count));
      next.lifecycle.adopt('held-7');
      next.lifecycle.deliverHeld();
      expect(dropped).toEqual([3_000 - MAX_AGED_HELD_EVENTS + 1]);
      expect(next.seen).toHaveLength(MAX_AGED_HELD_EVENTS);
      expect((next.seen.at(-1)!.payload as { content: string }).content).toBe('idle');
    } finally {
      vi.useRealTimers();
    }
  });
});

// The three chats hand-wrote this with `payload.correlationId === correlationId`; the shared one
// applies the correlation rule (either id spelling, blank never matches) and never reports a
// created answer that names no session.
describe('watchCreateOn', () => {
  function fire(type: string, payload: unknown) {
    for (const h of [...(handlers.get(type) ?? [])]) h(payload);
  }

  it('binds the created session, refuses on any listed refusal, and only for its own id', () => {
    const created: string[] = [];
    let refused = 0;
    const watch = watchCreateOn({ created: 'x:created', idField: 'sessionId', refusedOn: ['x:error', 'x:exited'] });
    const off = watch('c-1', { created: (id) => created.push(id), refused: () => { refused++; } });

    fire('x:created', { correlationId: 'c-2', sessionId: 'other' });
    fire('x:created', { sessionId: 'no-id' });
    fire('x:created', { correlationId: 'c-1' });                 // names no session: not a bind
    fire('x:created', { correlationId: 'c-1', sessionId: '' });
    fire('x:created', { requestId: 'c-1', sessionId: 's-1' });   // the other id spelling
    fire('x:error', { correlationId: '' });
    fire('x:error', { correlationId: 'c-2' });
    fire('x:exited', { correlationId: 'c-1' });

    expect(created).toEqual(['s-1']);
    expect(refused).toBe(1);

    off();
    fire('x:created', { correlationId: 'c-1', sessionId: 's-2' });
    fire('x:error', { correlationId: 'c-1' });
    expect(created).toEqual(['s-1']);
    expect(refused).toBe(1);
    expect(handlers.get('x:created')?.size ?? 0).toBe(0);
  });

  it('reads the id field it is told to (a /claude spawn names a process)', () => {
    const created: string[] = [];
    const off = watchCreateOn({ created: 'process:spawned', idField: 'processId', refusedOn: ['process:error'] })(
      'c-9', { created: (id) => created.push(id), refused: () => {} });
    fire('process:spawned', { correlationId: 'c-9', sessionId: 'wrong', processId: 'p-1' });
    off();
    expect(created).toEqual(['p-1']);
  });
});
