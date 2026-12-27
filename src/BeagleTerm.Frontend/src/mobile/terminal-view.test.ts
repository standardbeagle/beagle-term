import { describe, it, expect, vi } from 'vitest';
import { RpcError, type RpcOutcome } from '$lib/stores/rpc';
import type { LinkStatus, MobileTransport } from './transport';
import { createTerminalView, type TerminalTarget } from './terminal-view.svelte';
import { updateHolds } from './update-holds';

type Handler = (payload: Record<string, unknown>) => RpcOutcome<unknown> | Promise<RpcOutcome<unknown>>;

function fakeTransport(handlers: Record<string, Handler>) {
  const subs = new Map<string, Set<(p: unknown) => void>>();
  const linkSubs = new Set<(s: LinkStatus, r: boolean) => void>();
  let status: LinkStatus = 'connected';
  const sent: Array<{ method: string; payload: Record<string, unknown> }> = [];
  const transport: MobileTransport = {
    name: 'dev',
    start: async () => ({ kind: 'ready' }),
    saveFile: async () => ({ name: '', size: 0 }),
    scopes: async () => ['observe', 'respond'],
    request: async <T,>(method: string, payload: Record<string, unknown> = {}) => {
      sent.push({ method, payload });
      const h = handlers[method];
      if (!h) return { ok: true, value: {} } as RpcOutcome<T>;
      return (await h(payload)) as RpcOutcome<T>;
    },
    on: <T,>(type: string, handler: (p: T) => void) => {
      const set = subs.get(type) ?? new Set();
      set.add(handler as (p: unknown) => void);
      subs.set(type, set);
      return () => set.delete(handler as (p: unknown) => void);
    },
    onLink: (h) => {
      linkSubs.add(h);
      return () => linkSubs.delete(h);
    },
    linkStatus: () => status
  };
  return {
    transport,
    sent,
    push: (type: string, payload: unknown) => subs.get(type)?.forEach((h) => h(payload)),
    link: (s: LinkStatus, reconnected: boolean) => {
      status = s;
      linkSubs.forEach((h) => h(s, reconnected));
    }
  };
}

const flush = () => new Promise((r) => setTimeout(r, 0));
const refusal = (method: string, code: string, extra: Record<string, unknown> = {}) =>
  ({ ok: false, error: new RpcError('backend', method, 'c1', 'refused', { code, ...extra }) }) as RpcOutcome<unknown>;

const agent: TerminalTarget = { processId: 'p1', sessionManagerId: 'sm-host', agent: 'claude' };
const shell: TerminalTarget = { processId: 'p2', sessionManagerId: null, agent: null };
const snapshot = { type: 'snapshot', seq: 1, cols: 20, rows: 2, cursor: { row: 1, col: 0 }, lines: ['❯ 1. Yes', '  2. No'] };

describe('terminal view', () => {
  it('watches the terminal on its own host, and shows only its own watch’s frames', async () => {
    let n = 0;
    const t = fakeTransport({ 'screen:watch': () => ({ ok: true, value: { watchId: `w${++n}` } }) });
    const view = createTerminalView(t.transport, agent);
    view.start();
    await flush();
    expect(t.sent[0]).toEqual({ method: 'screen:watch', payload: { processId: 'p1', sessionManagerId: 'sm-host' } });

    t.push('screen:event', { watchId: 'w-other', event: snapshot });
    expect(view.screen).toBeNull();
    t.push('screen:event', { watchId: 'w1', event: snapshot });
    expect(view.screen?.lines[0]).toBe('❯ 1. Yes');
    expect(view.answers.map((a) => a.keys)).toEqual(['1', '2']);

    // A reconnect drops the socket's watches: a new one is made.
    t.link('connected', true);
    await flush();
    expect(t.sent.filter((s) => s.method === 'screen:watch')).toHaveLength(2);
    t.push('screen:event', { watchId: 'w1', event: { type: 'state', state: 'idle' } });
    expect(view.screen?.state).toBeNull();

    view.stop();
    await flush();
    expect(t.sent.at(-1)).toEqual({ method: 'screen:unwatch', payload: { watchId: 'w2', sessionManagerId: 'sm-host' } });
  });

  it('shows the first screen and what follows it, also when they come before the watch’s reply', async () => {
    let answer!: (r: RpcOutcome<unknown>) => void;
    const t = fakeTransport({ 'screen:watch': () => new Promise<RpcOutcome<unknown>>((r) => { answer = r; }) });
    const view = createTerminalView(t.transport, agent);
    view.start();
    await flush();
    t.push('screen:event', { watchId: 'w-other', event: { ...snapshot, lines: ['someone else’s', ''] } });
    t.push('screen:event', { watchId: 'w1', event: snapshot });
    t.push('screen:event', { watchId: 'w1', event: { type: 'state', seq: 2, state: 'idle' } });
    expect(view.screen).toBeNull(); // whose they are is known only from the reply
    answer({ ok: true, value: { watchId: 'w1' } });
    await flush();
    expect(view.screen?.lines[0]).toBe('❯ 1. Yes');
    expect(view.screen?.state).toBe('idle');
    view.stop();
  });

  it('types into an agent with screen:input, base64, and a shell only with Full terminal', async () => {
    const t = fakeTransport({});
    const a = createTerminalView(t.transport, agent);
    await a.answer({ label: '1. Yes', keys: '1' });
    expect(t.sent.at(-1)).toEqual({ method: 'screen:input', payload: {
      processId: 'p1', data: 'MQ==', sessionManagerId: 'sm-host',
      typist: expect.stringMatching(/^phone-[0-9a-f]{32}$/), typed: { run: expect.any(Number), seq: 1 }
    } });
    expect(a.status?.kind).toBe('sent');

    const s = createTerminalView(t.transport, shell);
    expect(s.canType).toBe(false);
    expect(await s.compose('ls')).toBe(false);
    expect(s.status?.text).toMatch(/Full terminal/);

    const full = createTerminalView(t.transport, shell, { scopes: ['observe', 'respond', 'terminal'] });
    expect(full.canType).toBe(true);
    expect(await full.compose('ls')).toBe(true);
    expect(t.sent.at(-1)?.method).toBe('screen:inputAny');
    expect(atob(t.sent.at(-1)!.payload.data as string)).toBe('ls\r');
  });

  it('composes to an agent with msg:send, and says sent or not submitted', async () => {
    const replies = [
      { status: 'delivered', reason: null },
      { status: 'delivered', reason: 'not-submitted' }
    ];
    const t = fakeTransport({ 'msg:send': () => ({ ok: true, value: replies.shift() }) });
    const view = createTerminalView(t.transport, agent);
    expect(await view.compose('  run the tests  ')).toBe(true);
    expect(t.sent.at(-1)).toEqual({ method: 'msg:send', payload: { processId: 'p1', text: 'run the tests', sessionManagerId: 'sm-host' } });
    expect(view.status?.kind).toBe('sent');
    await view.compose('once more');
    expect(view.status?.kind).toBe('not-submitted');
  });

  it('a line for a busy agent’s terminal goes in at once: the phone never holds or queues it', async () => {
    // The agent is mid-turn; its TUI queues typed input itself. The phone sends one request and says "Sent".
    const t = fakeTransport({ 'msg:send': () => ({ ok: true, value: { status: 'delivered', submitted: true } }) });
    const view = createTerminalView(t.transport, agent);
    expect(await view.compose('and the docs')).toBe(true);
    expect(t.sent.filter((s) => s.method === 'msg:send')).toHaveLength(1);
    expect(view.status).toEqual({ kind: 'sent', text: 'Sent.' });
  });

  it('a shell line that went in is taken, though a drag was refused meanwhile', async () => {
    let answer!: (r: RpcOutcome<unknown>) => void;
    let calls = 0;
    const t = fakeTransport({
      'screen:inputAny': () => (++calls === 1 ? new Promise<RpcOutcome<unknown>>((r) => { answer = r; }) : refusal('screen:inputAny', 'held', { holderClientId: 'win-1' }))
    });
    const view = createTerminalView(t.transport, shell, { scopes: ['observe', 'respond', 'terminal'] });
    const typed = view.compose('make');
    answer({ ok: true, value: {} });
    void view.scroll('x');
    expect(await typed).toBe(true);
  });

  it('a refusal is said in the phone’s words; held offers Type anyway, which names the holder', async () => {
    let calls = 0;
    const t = fakeTransport({
      'screen:input': (p) => (++calls === 1 ? refusal('screen:input', 'held', { holderClientId: 'win-1' }) : p.force === 'win-1'
        ? { ok: true, value: {} } : refusal('screen:input', 'held'))
    });
    const view = createTerminalView(t.transport, agent);
    await view.keys('\r');
    expect(view.status?.kind).toBe('refused');
    expect(view.status?.held?.holderClientId).toBe('win-1');
    await view.typeAnyway();
    expect(t.sent.at(-1)?.payload.force).toBe('win-1');
    expect(view.status?.kind).toBe('sent');

    const secret = fakeTransport({ 'screen:input': () => refusal('screen:input', 'secret-prompt') });
    const s = createTerminalView(secret.transport, agent);
    await s.keys('x');
    expect(s.status?.text).toMatch(/password/);
    expect(s.status?.held).toBeNull();
  });

  it('a key, a line or a path refused for one question is not typed into the next, nor into a screen not seen since the link was lost', async () => {
    const held = (p: Record<string, unknown>) =>
      p.force ? { ok: true as const, value: { status: 'delivered' } } : refusal('x', 'held', { holderClientId: 'win-1' });
    let n = 0;
    const t = fakeTransport({ 'screen:watch': () => ({ ok: true, value: { watchId: `w${++n}` } }), 'screen:input': held, 'msg:send': held });
    const view = createTerminalView(t.transport, agent);
    view.start();
    await flush();
    const asks = (question: string) =>
      t.push('screen:event', { watchId: `w${n}`, event: { ...snapshot, cols: 60, rows: 3, cursor: { row: 2, col: 0 }, lines: [question, '❯ 1. Yes', '  2. No'] } });
    const forced = () => t.sent.filter((s) => s.payload.force).length;

    for (const send of [() => view.keys('\r'), () => view.compose('yes'), () => view.keys('/w/1.txt ', undefined, '/w/1.txt')]) {
      asks('Run the tests?');
      await send();
      asks('Delete the build folder?');
      await view.typeAnyway();
      expect(view.status?.text).toMatch(/asks something else/);
      expect(forced()).toBe(0);
    }

    asks('Run the tests?');
    await view.keys('\r');
    t.link('disconnected', false);
    t.link('connected', true);
    await flush();
    await view.typeAnyway();
    expect(view.status).toMatchObject({ kind: 'refused', text: expect.stringMatching(/not here yet/), held: { holderClientId: 'win-1' } });
    expect(forced()).toBe(0);
    asks('Run the tests?');
    await view.typeAnyway();
    expect(view.status?.kind).toBe('sent');
    expect(forced()).toBe(1);
    view.stop();
  });

  it('a drag refused after a line was does not take the line’s place: accepting types the line', async () => {
    const held = (method: string) => (p: Record<string, unknown>) =>
      p.force === 'win-1' ? { ok: true as const, value: { status: 'delivered' } } : refusal(method, 'held', { holderClientId: 'win-1' });
    const t = fakeTransport({ 'screen:input': held('screen:input'), 'msg:send': held('msg:send') });
    const view = createTerminalView(t.transport, agent);
    await view.compose('run the tests');
    await view.scroll('\x1b[A');
    await view.typeAnyway();
    expect(t.sent.at(-1)).toMatchObject({ method: 'msg:send', payload: { text: 'run the tests', force: 'win-1' } });

    // A drag on its own can be accepted too, and a line refused after it takes its place.
    await view.scroll('\x1b[A');
    expect(view.status?.held?.request.method).toBe('screen:input');
    await view.compose('and the docs');
    expect(view.status?.held?.request.words).toBe('and the docs');
  });

  it('drops what it said of a stopped program once that runs again, and nothing else', async () => {
    let resumed: RpcOutcome<unknown> = { ok: true, value: { suspended: true } };
    let duringResume = () => {};
    let code = 'program-stopped';
    const t = fakeTransport({
      'screen:watch': () => ({ ok: true, value: { watchId: 'w1' } }),
      'screen:input': () => refusal('screen:input', code),
      'screen:resume': () => { duringResume(); return resumed; }
    });
    const view = createTerminalView(t.transport, agent);
    view.start();
    await flush();
    const state = (s: string) => t.push('screen:event', { watchId: 'w1', event: { type: 'state', state: s } });
    t.push('screen:event', { watchId: 'w1', event: { ...snapshot, state: 'working' } });

    // The refusal came before the phone heard of the stop: hearing of it does not drop it, the resume does.
    await view.keys('\u0003');
    state('suspended');
    expect(view.status?.kind).toBe('refused');
    state('working');
    expect(view.status).toBeNull();

    // A Resume that did not take, by either answer.
    for (const answer of [resumed, refusal('screen:resume', 'forbidden')]) {
      resumed = answer;
      state('suspended');
      await view.resume();
      expect(view.status?.kind).toBe('refused');
      state('idle');
      expect(view.status).toBeNull();
    }

    // Resumed at the computer while the phone's own Resume was being answered.
    state('suspended');
    duringResume = () => state('working');
    await view.resume();
    expect(view.status).toBeNull();

    // A refusal that is not about the stop stands.
    code = 'secret-prompt';
    state('suspended');
    await view.keys('y');
    state('working');
    expect(view.status?.text).toContain('password');
  });

  it('a drag refused after a shell’s line takes neither its place nor its "Type anyway"', async () => {
    const got: string[] = [];
    const t = fakeTransport({
      'screen:inputAny': (p) => {
        if (p.force !== 'win-1') return refusal('screen:inputAny', 'held', { holderClientId: 'win-1' });
        got.push(atob(p.data as string));
        return { ok: true, value: { typed: p.typed ? { run: (p.typed as { run: number }).run, through: (p.typed as { seq: number }).seq, shows: 'shown', place: 'shell' } : null } };
      }
    });
    const view = createTerminalView(t.transport, shell, { scopes: ['observe', 'respond', 'terminal'] });
    expect(await view.compose('make')).toBe(false);
    await view.scroll('\u001b[A');
    await view.typeAnyway();
    expect(got).toEqual(['make\r']);
  });

  it('a line on its way when its program ends is not called sent, and stays in the box', async () => {
    const t = fakeTransport({
      'screen:watch': () => ({ ok: true, value: { watchId: 'w1' } }),
      'screen:inputAny': () => new Promise<RpcOutcome<unknown>>(() => {})
    });
    const view = createTerminalView(t.transport, shell, { scopes: ['observe', 'respond', 'terminal'] });
    view.start();
    await flush();
    t.push('screen:event', { watchId: 'w1', event: snapshot });
    let inBox = true;
    const line = view.compose('make', () => { inBox = false; });
    t.push('screen:event', { watchId: 'w1', event: { type: 'exit', seq: 2, exitCode: 0 } });
    expect(await line).toBe(false);
    expect(inBox).toBe(true);
    expect(view.status).toMatchObject({ kind: 'refused', text: 'This terminal has ended.' });
    view.stop();
  });

  describe('an update waits for what is kept here, but not for ever', () => {
    /** 'abc', kept in an open view because the link is away. */
    async function kept() {
      const others = updateHolds();
      const t = fakeTransport({ 'screen:watch': () => ({ ok: true, value: { watchId: 'w1' } }) });
      const open = () => createTerminalView(t.transport, shell, { scopes: ['observe', 'respond', 'terminal'] });
      const view = open();
      view.start();
      await vi.advanceTimersByTimeAsync(0);
      t.push('screen:event', { watchId: 'w1', event: snapshot });
      t.link('disconnected', false);
      await view.keys('abc');
      const held = () => updateHolds() - others;
      expect(held()).toBe(1);
      return { t, view, open, held };
    }
    const faked = (test: () => Promise<void>) => async () => {
      vi.useFakeTimers();
      try {
        await test();
      } finally {
        vi.useRealTimers();
      }
    };

    it('ten minutes after its terminal was left, for a terminal that may be gone', faked(async () => {
      const { view, held } = await kept();
      await vi.advanceTimersByTimeAsync(20 * 60_000);
      expect(held(), 'the note is on the screen').toBe(1);
      view.stop();
      await vi.advanceTimersByTimeAsync(9 * 60_000);
      expect(held()).toBe(1);
      await vi.advanceTimersByTimeAsync(61_000);
      expect(held()).toBe(0);
    }));

    it('text thrown away, only while its "Undo" is on the screen', faked(async () => {
      const { view, open, held } = await kept();
      view.typing.queue.discard();
      view.typing.changed();
      expect(held()).toBe(1);
      view.stop();
      expect(held()).toBe(0);
      const again = open();
      again.start();
      expect(again.typing.view).toMatchObject({ thrown: 3 });
      expect(held()).toBe(1);
      again.typing.queue.forgetThrown();
      again.typing.changed();
      expect(held()).toBe(0);
      again.stop();
    }));

    it('text whose program has ended, only until its view is closed', faked(async () => {
      const { t, view, held } = await kept();
      t.push('screen:event', { watchId: 'w1', event: { type: 'exit', seq: 2, exitCode: 0 } });
      expect(view.typing.view).toMatchObject({ why: 'ended' });
      expect(held()).toBe(1);
      view.stop();
      expect(held()).toBe(0);
    }));
  });

  it('a line that Ctrl+C threw away before it left is not called sent', async () => {
    const answers: Array<(r: RpcOutcome<unknown>) => void> = [];
    const got: string[] = [];
    const t = fakeTransport({
      'screen:inputAny': (p) => new Promise<RpcOutcome<unknown>>((r) => {
        got.push(atob(p.data as string));
        const { run, seq } = p.typed as { run: number; seq: number };
        answers.push(() => r({ ok: true, value: { typed: { run, through: seq, shows: 'shown', place: 'shell' } } }));
      })
    });
    const view = createTerminalView(t.transport, shell, { scopes: ['observe', 'respond', 'terminal'] });
    const all = [view.keys('a'), view.compose('make'), view.keys('\u0003')];
    for (let i = 0; i < 4; i++) {
      answers.shift()?.({ ok: true, value: {} });
      await flush();
    }
    await Promise.all(all);
    expect(got).toEqual(['a', '\u0003']);
    expect(view.status).toBeNull();
    expect(view.typing.view).toMatchObject({ thrown: 5 });

    // "Undo" still offers that one; the next line went in all the same.
    const next = view.compose('ls');
    for (let i = 0; i < 4; i++) {
      answers.shift()?.({ ok: true, value: {} });
      await flush();
    }
    expect(await next).toBe(true);
    expect(view.status).toMatchObject({ kind: 'sent' });
  });

  it('a line that went in after a refused one is called sent', async () => {
    let calls = 0;
    const t = fakeTransport({
      'screen:inputAny': (p) => {
        if (++calls === 1) return refusal('screen:inputAny', 'held', { holderClientId: 'win-1' });
        const { run, seq } = p.typed as { run: number; seq: number };
        return { ok: true, value: { typed: { run, through: seq, shows: 'shown', place: 'shell' } } };
      }
    });
    const view = createTerminalView(t.transport, shell, { scopes: ['observe', 'respond', 'terminal'] });
    expect(await view.compose('make')).toBe(false);
    expect(await view.compose('ls')).toBe(true);
    expect(view.status).toMatchObject({ kind: 'sent' });
  });

  it('a line behind a long text is kept with it, whole', async () => {
    vi.useFakeTimers();
    try {
      const t = fakeTransport({});
      t.link('disconnected', false);
      const view = createTerminalView(t.transport, shell, { scopes: ['observe', 'respond', 'terminal'] });
      expect(await view.keys('x'.repeat(16_000))).toBe(true);
      let inBox = true;
      expect(await view.compose('y'.repeat(1_000), () => { inBox = false; })).toBe(true);
      expect(inBox).toBe(false);
      // The note comes only once the keys have waited a moment.
      await vi.advanceTimersByTimeAsync(1_000);
      // The line, and the Enter that sends it.
      expect(view.typing.view).toMatchObject({ state: 'waiting', why: null, waiting: 17_001 });
    } finally {
      vi.useRealTimers();
    }
  });

  it('"Type anyway" repeats the refusal on show: a line refused after a drag, and not the drag', async () => {
    const got: string[] = [];
    let answer!: () => void;
    const t = fakeTransport({
      'screen:inputAny': async (p) => {
        if (p.force !== 'win-1') {
          if (p.typed) await new Promise<void>((r) => { answer = r; });
          return refusal('screen:inputAny', 'held', { holderClientId: 'win-1' });
        }
        got.push(atob(p.data as string));
        return { ok: true, value: { typed: { run: (p.typed as { run: number }).run, through: (p.typed as { seq: number }).seq, shows: 'shown', place: 'shell' } } };
      }
    });
    const view = createTerminalView(t.transport, shell, { scopes: ['observe', 'respond', 'terminal'] });
    const line = view.compose('make');
    await view.scroll('\u001b[A');
    answer();
    expect(await line).toBe(false);
    expect(view.status?.held?.request.words).toBe('make');
    await view.typeAnyway();
    expect(got).toEqual(['make\r']);
  });

  it('"Type anyway" under a refused message sends the message, not a key refused while it was under way', async () => {
    let answer!: () => void;
    const t = fakeTransport({
      'screen:input': () => refusal('screen:input', 'held', { holderClientId: 'win-1' }),
      'msg:send': async (p) => {
        if (p.force === 'win-1') return { ok: true, value: { status: 'delivered', reason: null } };
        await new Promise<void>((r) => { answer = r; });
        return refusal('msg:send', 'held', { holderClientId: 'win-1' });
      }
    });
    const view = createTerminalView(t.transport, agent);
    const message = view.compose('run the tests');
    expect(await view.keys('1')).toBe(false);
    answer();
    expect(await message).toBe(false);
    expect(view.status?.held?.request.words).toBe('run the tests');
    await view.typeAnyway();
    expect(t.sent.at(-1)).toMatchObject({ method: 'msg:send', payload: { text: 'run the tests', force: 'win-1' } });
  });

  it('a line and a key refused together: "Type anyway" sends both, and the box gives up the line', async () => {
    const got: string[] = [];
    let answer: (() => void) | null = null;
    const t = fakeTransport({
      'screen:inputAny': async (p) => {
        if (p.force !== 'win-1') {
          await new Promise<void>((r) => { answer = r; });
          return refusal('screen:inputAny', 'held', { holderClientId: 'win-1' });
        }
        got.push(atob(p.data as string));
        return { ok: true, value: { typed: { run: (p.typed as { run: number }).run, through: (p.typed as { seq: number }).seq, shows: 'shown', place: 'shell' } } };
      }
    });
    const view = createTerminalView(t.transport, shell, { scopes: ['observe', 'respond', 'terminal'] });
    const typed: string[] = [];
    const line = view.compose('make', () => typed.push('line'));
    const key = view.keys('x', () => typed.push('key'));
    answer!();
    expect(await Promise.all([line, key])).toEqual([false, false]);
    expect(view.status?.held?.request.words).toBe('make');
    expect(typed).toEqual([]);
    await view.typeAnyway();
    expect(got.join('')).toBe('make\rx');
    expect(typed).toEqual(['line', 'key']);
  });

  it('a refused line whose program has ended is not typed, and stays in the box', async () => {
    const t = fakeTransport({
      'screen:watch': () => ({ ok: true, value: { watchId: 'w1' } }),
      'screen:inputAny': () => refusal('screen:inputAny', 'held', { holderClientId: 'win-1' })
    });
    const view = createTerminalView(t.transport, shell, { scopes: ['observe', 'respond', 'terminal'] });
    view.start();
    await flush();
    t.push('screen:event', { watchId: 'w1', event: snapshot });
    let inBox = true;
    await view.compose('make', () => { inBox = false; });
    t.push('screen:event', { watchId: 'w1', event: { type: 'exit', seq: 2, exitCode: 0 } });
    await view.typeAnyway();
    expect(view.status).toMatchObject({ kind: 'refused', held: null });
    expect(inBox).toBe(true);
    expect(t.sent.filter((s) => s.method === 'screen:inputAny')).toHaveLength(1);
    view.stop();
  });

  describe('keys that have not arrived', () => {
    /** A terminal that writes each numbered key once and answers it, as the session server does. */
    function terminal() {
      let [run, through] = [0, 0];
      const written: string[] = [];
      let lose = false;
      let place = 'shell';
      const t = fakeTransport({
        'screen:watch': () => ({ ok: true, value: { watchId: 'w1' } }),
        'screen:input': (p) => {
          const typed = p.typed as { run: number; seq: number; place?: string };
          if (typed.run !== run) [run, through] = [typed.run, 0];
          if (typed.seq > through) {
            if (typed.place && typed.place !== place) return refusal('screen:input', 'typed-elsewhere', { typedThrough: through });
            written.push(atob(p.data as string));
            through = typed.seq;
          }
          if (lose) return { ok: false, error: new RpcError('disconnected', 'screen:input', 'c1', 'link lost') };
          return { ok: true, value: { typed: { run: typed.run, through, shows: 'shown', place } } };
        }
      });
      return { ...t, written, lose: (v: boolean) => { lose = v; }, front: (p: string) => { place = p; } };
    }

    it('waits while the link is away, shows what waits, and goes once and in order', async () => {
      const t = terminal();
      const view = createTerminalView(t.transport, agent);
      await view.keys('a');
      t.lose(true);
      expect(await view.keys('b')).toBe(true); // written, its answer lost
      t.link('disconnected', false);
      await view.keys('c');
      await view.keys('d');
      expect(view.busy).toBe(false);
      expect(view.typing.queue.view()).toMatchObject({ state: 'waiting', sent: 1, waiting: 2 });
      t.lose(false);
      t.link('connected', true);
      await flush();
      expect(t.written).toEqual(['a', 'b', 'cd']);
      expect(view.typing.queue.view().state).toBe('idle');
    });

    it('asks when another program came to the front, and keeps the text when the view is closed', async () => {
      const t = terminal();
      const view = createTerminalView(t.transport, agent);
      await view.keys('a');
      t.link('disconnected', false);
      await view.keys('rm x\r');
      view.stop();
      t.front('vim');
      t.link('connected', true);
      await flush();
      const again = createTerminalView(t.transport, agent);
      expect(again.typing.view).toMatchObject({ why: 'elsewhere', waiting: 5 });
      expect(t.written).toEqual(['a']);
      again.typing.queue.sendAnyway();
      await flush();
      expect(t.written).toEqual(['a', 'rm x\r']);
    });

    it('Ctrl+C that overtook a key on its way is given in its turn, and neither is lost', async () => {
      const got: string[] = [];
      let through = 0;
      let firstArrives: () => void = () => {};
      const first = new Promise<void>((r) => { firstArrives = r; });
      const t = fakeTransport({
        'screen:input': async (p) => {
          const typed = p.typed as { run: number; seq: number };
          if (typed.seq === 1) await first; // the slower of two requests
          if (typed.seq > through + 1) return refusal('screen:input', 'typed-gap', { typedThrough: through });
          got.push(atob(p.data as string));
          through = typed.seq;
          return { ok: true, value: { typed: { run: typed.run, through, shows: 'shown', place: 'shell' } } };
        }
      });
      const view = createTerminalView(t.transport, agent);
      const [a, c] = [view.keys('a'), view.keys('\u0003')];
      await flush();
      expect(got).toEqual([]);
      firstArrives();
      expect(await Promise.all([a, c])).toEqual([true, true]);
      expect(got).toEqual(['a', '\u0003']);
      expect(view.typing.queue.view().state).toBe('idle');
    });

    it('stops showing letters once the cursor goes to another line, and believes no answer about the old one', async () => {
      const t = terminal();
      const view = createTerminalView(t.transport, agent);
      view.start();
      await flush();
      const screen = (lines: string[]) => t.push('screen:event', { watchId: 'w1', event: {
        ...snapshot, lines: [...lines, ...Array(Math.max(0, snapshot.lines.length - lines.length)).fill('')], cursor: { row: lines.length - 1, col: Math.max(2, lines.at(-1)!.length), visible: true }
      } });
      const typeLate = async (keys: string) => {
        t.link('disconnected', false);
        void view.keys(keys);
        await flush();
        return view.typing.queue.view().pieces;
      };
      screen(['$']);
      await view.keys('l');
      screen(['$ l']);
      expect(await typeLate('s')).toEqual([{ text: 's' }]);
      t.link('connected', true);
      await flush();
      screen(['$ ls']);
      // Somebody at the computer presses Enter on a line of their own.
      screen(['$ ls', 'Password:']);
      expect(await typeLate('hunter2')).toEqual([{ hidden: 7 }]);
      view.stop();
    });

    it('a command typed by itself at the prompt ends the proof: a password typed ahead shows no letter', async () => {
      const t = fakeTransport({
        'screen:watch': () => ({ ok: true, value: { watchId: 'w1' } }),
        'screen:inputAny': (p) => {
          const typed = p.typed as { run: number; seq: number } | undefined;
          return { ok: true, value: { typed: typed ? { run: typed.run, through: typed.seq, shows: 'shown', place: 'shell' } : null } };
        }
      });
      const view = createTerminalView(t.transport, shell, { scopes: ['observe', 'respond', 'terminal'] });
      view.start();
      await flush();
      const screen = (line: string) => t.push('screen:event', { watchId: 'w1', event: {
        ...snapshot, lines: [line, ''], cursor: { row: 0, col: line.length, visible: true }
      } });
      screen('$ ');
      await view.keys('\u007f');
      expect(await view.typeAtPrompt('sudo make', () => {}, () => {})).toBe('done');
      screen('$ sudo make');
      t.link('disconnected', false);
      void view.keys('hunter2');
      await flush();
      expect(view.typing.queue.view().pieces).toEqual([{ hidden: 7 }]);
      view.stop();
    });

    it.each(['draft-present', 'held'])('keeps and explains what waited when it is refused later: %s', async (code) => {
      const got: string[] = [];
      let no = true;
      const t = fakeTransport({
        'screen:input': (p) => {
          const typed = p.typed as { run: number; seq: number };
          if (no && p.force !== 'win-1') return refusal('screen:input', code, { holderClientId: 'win-1' });
          got.push(atob(p.data as string));
          return { ok: true, value: { typed: { run: typed.run, through: typed.seq, shows: 'shown', place: 'shell' } } };
        }
      });
      const view = createTerminalView(t.transport, agent);
      no = false;
      await view.keys('a');
      no = true;
      t.link('disconnected', false);
      expect(await view.keys('ls')).toBe(true); // out of the box, and kept here
      t.link('connected', true);
      await flush();
      expect(view.typing.view).toMatchObject({ why: 'refused', waiting: 2 });
      expect(view.typing.refusal).toContain(code === 'held' ? 'has this terminal open' : 'unsent line');
      await view.keys('x'); // typing on throws nothing away
      expect(view.typing.view).toMatchObject({ why: 'refused', waiting: 3 });
      expect(got).toEqual(['a']);
      if (code !== 'held') no = false;
      view.typing.queue.sendAnyway();
      await flush();
      expect(got).toEqual(['a', 'lsx']);
      expect(view.typing.refusal).toBeNull();
    });

    it('keeps the line that waited when more is typed before its refusal comes', async () => {
      let answer: ((r: RpcOutcome<unknown>) => void) | null = null;
      let calls = 0;
      const t = fakeTransport({
        'screen:input': (p) => (++calls === 1
          ? { ok: true, value: { typed: { run: (p.typed as { run: number }).run, through: 1, shows: 'shown', place: 'shell' } } }
          : new Promise<RpcOutcome<unknown>>((r) => { answer = r; }))
      });
      const view = createTerminalView(t.transport, agent);
      await view.keys('a');
      t.link('disconnected', false);
      expect(await view.keys('make\r')).toBe(true);
      t.link('connected', true);
      await flush();
      const more = view.keys('x');
      answer!(refusal('screen:input', 'draft-present'));
      expect(await more).toBe(true);
      expect(view.typing.view).toMatchObject({ why: 'refused', waiting: 6 });
      expect(view.typing.refusal).toContain('unsent line');
    });

    it('keys refused at a password prompt are kept as a secret', async () => {
      const t = fakeTransport({ 'screen:input': (p) => ((p.typed as { seq: number }).seq === 1 && (p.data as string) === btoa('a')
        ? { ok: true, value: { typed: { run: (p.typed as { run: number }).run, through: 1, shows: 'shown', place: 'shell' } } }
        : refusal('screen:input', 'secret-prompt')) });
      const view = createTerminalView(t.transport, agent);
      await view.keys('a');
      t.link('disconnected', false);
      await view.keys('hunter2');
      t.link('connected', true);
      await flush();
      expect(view.typing.view).toMatchObject({ why: 'refused', waiting: 7, editable: false, revealable: false, pieces: [{ hidden: 7 }] });
      expect(view.typing.queue.edit()).toBeNull();
    });

    it('a refused key its sender hears of is dropped without a word that it arrived', async () => {
      const t = fakeTransport({ 'screen:input': () => refusal('screen:input', 'secret-prompt') });
      const view = createTerminalView(t.transport, agent);
      expect(await view.keys('y')).toBe(false);
      expect(view.typing.view).toBeNull();
      expect(view.typing.queue.view()).toMatchObject({ visible: false, state: 'idle' });
    });

    it('sends a key again that the session server refused because it was handing over', async () => {
      const got: string[] = [];
      let upgrading = false;
      const t = fakeTransport({
        'screen:input': (p) => {
          if (upgrading) return refusal('screen:input', 'upgrading');
          got.push(atob(p.data as string));
          return { ok: true, value: { typed: { run: (p.typed as { run: number }).run, through: (p.typed as { seq: number }).seq, shows: 'shown', place: 'shell' } } };
        }
      });
      const view = createTerminalView(t.transport, agent);
      upgrading = true;
      expect(await view.keys('y')).toBe(true);
      upgrading = false;
      t.link('connected', true);
      await flush();
      expect(got.concat(view.typing.queue.view().state)).toEqual(['y', 'idle']);
    });

    it('sends a long text in parts, in order', async () => {
      const t = terminal();
      const view = createTerminalView(t.transport, agent);
      const long = Array.from({ length: 1300 }, (_, i) => String.fromCharCode(97 + (i % 26))).join('');
      expect(await view.keys(long)).toBe(true);
      expect(t.written.map((w) => w.length)).toEqual([512, 512, 276]);
      expect(t.written.join('')).toBe(long);
    });
  });
});
