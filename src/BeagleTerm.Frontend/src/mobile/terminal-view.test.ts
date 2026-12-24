import { describe, it, expect } from 'vitest';
import { RpcError, type RpcOutcome } from '$lib/stores/rpc';
import type { LinkStatus, MobileTransport } from './transport';
import { createTerminalView, type TerminalTarget } from './terminal-view.svelte';

type Handler = (payload: Record<string, unknown>) => RpcOutcome<unknown> | Promise<RpcOutcome<unknown>>;

function fakeTransport(handlers: Record<string, Handler>) {
  const subs = new Map<string, Set<(p: unknown) => void>>();
  const linkSubs = new Set<(s: LinkStatus, r: boolean) => void>();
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
    linkStatus: () => 'connected'
  };
  return {
    transport,
    sent,
    push: (type: string, payload: unknown) => subs.get(type)?.forEach((h) => h(payload)),
    link: (s: LinkStatus, reconnected: boolean) => linkSubs.forEach((h) => h(s, reconnected))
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
    expect(t.sent.at(-1)).toEqual({ method: 'screen:input', payload: { processId: 'p1', data: 'MQ==', sessionManagerId: 'sm-host' } });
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
});
