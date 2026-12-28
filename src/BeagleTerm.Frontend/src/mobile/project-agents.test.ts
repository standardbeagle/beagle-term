import { describe, it, expect } from 'vitest';
import type { RpcOutcome } from '$lib/stores/rpc';
import { RpcError } from '$lib/stores/rpc';
import type { MobileTransport } from './transport';
import {
  createProjectAgents,
  PRIORITY_FOR,
  shownItems,
  startedText,
  START_AGENTS_OFF,
  type AgentProject
} from './project-agents.svelte';
import { devGrantedScopes } from './dev-transport';
import { parseBacklogItem, type BacklogItem } from '$lib/utils/backlog';

type Handler = (payload: Record<string, unknown>) => RpcOutcome<unknown> | Promise<RpcOutcome<unknown>>;

function fakeTransport(handlers: Record<string, Handler>) {
  const subs = new Map<string, Set<(p: unknown) => void>>();
  const sent: Array<{ method: string; payload: Record<string, unknown> }> = [];
  let link: Parameters<MobileTransport['onLink']>[0] = () => {};
  const transport: Pick<MobileTransport, 'request' | 'on' | 'onLink'> = {
    onLink: (h) => {
      link = h;
      return () => (link = () => {});
    },
    request: async <T,>(method: string, payload: Record<string, unknown> = {}) => {
      sent.push({ method, payload });
      const h = handlers[method];
      if (!h) return { ok: false, error: new RpcError('backend', method, 'c', `no handler for ${method}`) } as RpcOutcome<T>;
      return (await h(payload)) as RpcOutcome<T>;
    },
    on: <T,>(type: string, handler: (p: T) => void) => {
      const set = subs.get(type) ?? new Set();
      set.add(handler as (p: unknown) => void);
      subs.set(type, set);
      return () => set.delete(handler as (p: unknown) => void);
    }
  };
  return {
    transport,
    sent,
    link: ((status, reconnected) => link(status, reconnected)) as typeof link,
    emit: (type: string, payload: unknown) => subs.get(type)?.forEach((h) => h(payload)),
    subscribers: (type: string) => subs.get(type)?.size ?? 0
  };
}

const ok = <T,>(value: T): RpcOutcome<T> => ({ ok: true, value });
const refused = (method: string, message: string, code: string): RpcOutcome<never> => ({
  ok: false,
  error: new RpcError('backend', method, 'c', message, { code })
});
const settle = () => new Promise((r) => setTimeout(r, 0));

const WEB: AgentProject = { key: 'repo:/w/web', name: 'web', hostKey: 'me@box:22', via: 'host:me@box:22' };
const LOCAL: AgentProject = { key: 'repo:/w/web', name: 'web', hostKey: 'local', via: null };

const raw = (over: Record<string, unknown> = {}) => ({
  id: 'bl_1',
  project: 'repo:/w/web',
  projectName: 'web',
  agent: 'claude',
  prompt: 'fix the build',
  title: 'fix the build',
  priority: 'urgent',
  state: 'queued',
  waitingText: '2 of 2 backlog agents running',
  createdAt: '2026-12-10T10:00:00Z',
  ...over
});
const item = (over: Record<string, unknown> = {}): BacklogItem => parseBacklogItem(raw(over))!;

describe('project agents (Start agent on the phone)', () => {
  it('asks the project’s own host: its route id on every request, the key and nothing that names a place', async () => {
    const t = fakeTransport({
      'backlog:list': () => ok({ items: [] }),
      'backlog:add': () => ok({ item: raw() })
    });
    const agents = createProjectAgents(t.transport, WEB);
    agents.start();
    await settle();

    const r = await agents.startAgent({ agent: 'agy', prompt: '  fix the build \n', when: 'now' });

    expect(r).toEqual({ ok: true, text: 'Queued — 2 of 2 backlog agents running.', id: 'bl_1' });
    expect(t.sent.map((s) => s.method)).toEqual(['backlog:list', 'backlog:add']);
    expect(t.sent[0].payload).toEqual({ project: 'repo:/w/web', sessionManagerId: 'host:me@box:22' });
    expect(t.sent[1].payload).toEqual({
      project: 'repo:/w/web',
      agent: 'agy',
      priority: 'urgent',
      prompt: 'fix the build',
      sessionManagerId: 'host:me@box:22'
    });
    expect(agents.items.map((i) => i.id)).toEqual(['bl_1']);
    agents.stop();
  });

  it('names no host for this computer, sends no prompt when there is no task, and queues at the back', async () => {
    const t = fakeTransport({ 'backlog:list': () => ok({ items: [] }), 'backlog:add': () => ok({ item: raw({ state: 'starting', prompt: '' }) }) });
    const agents = createProjectAgents(t.transport, LOCAL);
    agents.start();
    await settle();

    const r = await agents.startAgent({ agent: 'claude', prompt: '   ', when: 'queue' });

    expect(r.ok && r.text).toBe('Starting now.');
    expect(t.sent[1].payload).toEqual({ project: 'repo:/w/web', agent: 'claude', priority: 'normal' });
    expect(PRIORITY_FOR).toEqual({ now: 'urgent', queue: 'normal' });
  });

  it('follows its item from queued to running through the host’s pushes, and only its own host’s and project’s', async () => {
    const t = fakeTransport({ 'backlog:list': () => ok({ items: [raw({ id: 'bl_old', state: 'finished' })] }) });
    const agents = createProjectAgents(t.transport, WEB);
    agents.start();
    await settle();
    expect(t.subscribers('backlog:changed')).toBe(1);
    // A finished item is the window's to show.
    expect(agents.items).toEqual([]);

    t.emit('backlog:changed', { sessionId: 'host:me@box:22', item: raw() });
    expect(agents.items.map((i) => i.state)).toEqual(['queued']);

    t.emit('backlog:changed', { sessionId: 'host:me@box:22', item: raw({ state: 'running', processId: 'p-77', activity: 'working' }) });
    expect(agents.item('bl_1')?.processId).toBe('p-77');

    // Another host's push, this computer's, and another project's are not this sheet's.
    t.emit('backlog:changed', { sessionId: 'host:other:22', item: raw({ id: 'bl_2' }) });
    t.emit('backlog:changed', { item: raw({ id: 'bl_3' }) });
    t.emit('backlog:changed', { sessionId: 'host:me@box:22', item: raw({ id: 'bl_4', project: 'repo:/w/api' }) });
    expect(agents.items.map((i) => i.id)).toEqual(['bl_1']);

    t.emit('backlog:removed', { sessionId: 'host:local', id: 'bl_1' });
    t.emit('backlog:removed', { sessionId: 'host:me@box:22', id: 'bl_1' });
    expect(agents.items).toEqual([]);

    agents.stop();
    expect(t.subscribers('backlog:changed')).toBe(0);
  });

  it('lists again when the link is back: what was started, removed and added meanwhile was announced to nobody', async () => {
    let queue = [raw(), raw({ id: 'bl_2' })];
    const t = fakeTransport({ 'backlog:list': () => ok({ items: queue }) });
    const agents = createProjectAgents(t.transport, WEB);
    agents.start();
    await settle();
    expect(agents.items.map((i) => i.id).sort()).toEqual(['bl_1', 'bl_2']);

    t.link('disconnected', false);
    queue = [raw({ state: 'running', processId: 'p-9' }), raw({ id: 'bl_3' })];
    t.link('connected', true);
    await settle();

    expect(agents.item('bl_1')?.state).toBe('running');
    expect(agents.items.map((i) => i.id).sort()).toEqual(['bl_1', 'bl_3']);
    agents.stop();
    t.link('connected', true);
    expect(t.sent).toHaveLength(2);
  });

  it('keeps what the host announced while its list was on the way, and the newest list asked for', async () => {
    const answers: Array<(v: RpcOutcome<unknown>) => void> = [];
    const t = fakeTransport({ 'backlog:list': () => new Promise<RpcOutcome<unknown>>((r) => answers.push(r)) });
    const agents = createProjectAgents(t.transport, WEB);
    agents.start();
    t.emit('backlog:changed', { sessionId: 'host:me@box:22', item: raw({ state: 'running', processId: 'p-1' }) });
    t.emit('backlog:removed', { sessionId: 'host:me@box:22', id: 'bl_2' });
    answers[0](ok({ items: [raw(), raw({ id: 'bl_2' }), raw({ id: 'bl_3' })] }));
    await settle();
    expect(agents.item('bl_1')?.state).toBe('running');
    expect(agents.items.map((i) => i.id).sort()).toEqual(['bl_1', 'bl_3']);

    t.link('connected', true);
    t.link('connected', true);
    answers[2](ok({ items: [raw({ id: 'bl_5' })] }));
    await settle();
    answers[1](ok({ items: [raw()] }));
    await settle();
    expect(agents.items.map((i) => i.id)).toEqual(['bl_5']);
    agents.stop();
  });

  it('lists again when the project’s own host is back, though this page never lost its link', async () => {
    let items = [raw()];
    const t = fakeTransport({ 'backlog:list': () => ok({ items }) });
    const agents = createProjectAgents(t.transport, WEB);
    agents.start();
    await settle();
    const hosts = (state: string) => t.emit('hosts:changed', { hosts: [{ sessionManagerId: 'host:me@box:22', state }] });
    hosts('online');
    hosts('offline');
    items = [raw({ state: 'running' })];
    hosts('connecting');
    hosts('online');
    await settle();
    expect(t.sent.filter((s) => s.method === 'backlog:list')).toHaveLength(2);
    expect(agents.items[0].state).toBe('running');
    agents.stop();
  });

  it('shows a list that arrives after a newer question failed', async () => {
    const give: Array<(r: RpcOutcome<unknown>) => void> = [];
    const t = fakeTransport({ 'backlog:list': () => new Promise<RpcOutcome<unknown>>((r) => give.push(r)) });
    const agents = createProjectAgents(t.transport, WEB);
    agents.start();
    t.link('connected', true);
    give[1](refused('backlog:list', 'no answer', 'timeout'));
    await settle();
    expect(agents.listError).toBe('no answer');
    give[0](ok({ items: [raw()] }));
    await settle();
    expect(agents.listError).toBeNull();
    expect(agents.items.map((i) => i.id)).toEqual(['bl_1']);
    agents.stop();
  });

  it('keeps a start the host already reported as running when the add’s own reply lands later', async () => {
    let answer: (v: RpcOutcome<unknown>) => void = () => {};
    const t = fakeTransport({
      'backlog:list': () => ok({ items: [] }),
      'backlog:add': () => new Promise<RpcOutcome<unknown>>((r) => (answer = r))
    });
    const agents = createProjectAgents(t.transport, WEB);
    agents.start();
    await settle();
    const pending = agents.startAgent({ agent: 'claude', when: 'now' });
    expect(agents.busy).toBe(true);
    t.emit('backlog:changed', { sessionId: 'host:me@box:22', item: raw({ state: 'running', processId: 'p-1' }) });
    answer(ok({ item: raw() }));
    const r = await pending;
    expect(r.ok && r.text).toBe('Starting now.');
    expect(agents.item('bl_1')?.state).toBe('running');
    expect(agents.busy).toBe(false);
  });

  it('says how to turn Start agents on when the web host refuses the phone, and the host’s own refusals in words', async () => {
    const answers: RpcOutcome<unknown>[] = [
      refused('backlog:add', 'Not allowed', 'forbidden'),
      refused('backlog:add', 'This host does not keep a backlog yet', 'unsupported'),
      refused('backlog:add', 'No such project on this host', 'unknown-project')
    ];
    const t = fakeTransport({ 'backlog:list': () => ok({ items: [] }), 'backlog:add': () => answers.shift()! });
    const agents = createProjectAgents(t.transport, WEB);
    agents.start();
    await settle();

    expect(await agents.startAgent({ agent: 'claude', when: 'now' })).toEqual({ ok: false, text: START_AGENTS_OFF });
    expect((await agents.startAgent({ agent: 'claude', when: 'now' })).text).toMatch(/too old to keep a backlog/);
    expect((await agents.startAgent({ agent: 'claude', when: 'now' })).text).toMatch(/no longer knows this project/);
    expect(agents.items).toEqual([]);
  });

  it('refuses a task over the backlog’s bound before asking', async () => {
    const t = fakeTransport({ 'backlog:list': () => ok({ items: [] }) });
    const agents = createProjectAgents(t.transport, WEB);
    const r = await agents.startAgent({ agent: 'claude', prompt: 'x'.repeat(16_001), when: 'now' });
    expect(r.ok).toBe(false);
    expect(t.sent).toEqual([]);
  });

  it('orders live work first, then the queue, then failures', () => {
    const rows = shownItems([
      item({ id: 'q', state: 'queued', priority: 'normal' }),
      item({ id: 'f', state: 'failed' }),
      item({ id: 'r', state: 'running' }),
      item({ id: 'done', state: 'finished' })
    ]);
    expect(rows.map((i) => i.id)).toEqual(['r', 'q', 'f']);
    expect(startedText({ state: 'queued', waitingText: null })).toMatch(/starts when the host has room/);
  });

  it('the dev page grants only scopes a user can grant', () => {
    expect(devGrantedScopes('?scopes=agents,terminal,bogus,observe')).toEqual(['agents', 'terminal']);
    expect(devGrantedScopes('')).toEqual([]);
  });
});
