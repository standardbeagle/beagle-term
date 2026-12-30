import { describe, it, expect, vi, beforeEach } from 'vitest';

// Each host's backlog: listed when the window is connected to it, merged from the relay's pushes,
// dropped with the host, and acted on through rpc with the routing sessionManagerId.
const handlers = new Map<string, Set<(p: unknown) => void>>();
const asked: Array<{ type: string; payload: Record<string, unknown>; opts: unknown }> = [];
let answers: Record<string, (payload: Record<string, unknown>) => Promise<unknown>> = {};

vi.mock('./messages', () => ({
  on: (type: string, h: (p: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(h);
    return () => handlers.get(type)?.delete(h);
  },
  send: vi.fn(),
  onConnectionChange: () => () => {},
  discardQueued: vi.fn()
}));
vi.mock('./rpc', () => ({
  tryRequest: (type: string, payload: Record<string, unknown>, opts: unknown) => {
    asked.push({ type, payload, opts });
    return (answers[type] ?? (async () => ({ ok: true, value: {} })))(payload);
  }
}));

interface FakeManager { id: string; connectionKind: string; connectionKey?: string; connectionUri: string | null; state: string }
const managers = new Map<string, FakeManager>();
vi.mock('./session-manager.svelte', () => ({
  sessionManagerStore: {
    getSessionManager: (id: string) => managers.get(id),
    managersOn: (key: string) => [...managers.values()].filter((m) => (m.connectionKind === 'local' ? 'local' : m.connectionKey) === key)
  }
}));

const { backlogStore } = await import('./backlog.svelte');
const { hostLinks } = await import('./host-links.svelte');
hostLinks.start();

let epoch = 0;
const link = (connectionKey: string) => emit('host:linked', { sessionManagerId: `host:${connectionKey}`, connectionKey, epoch: ++epoch });

const settle = () => new Promise((r) => setTimeout(r, 0));

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function manager(id: string, host?: string) {
  managers.set(id, host
    ? { id, connectionKind: 'ssh', connectionKey: host, connectionUri: `workspace://${host}`, state: 'connected' }
    : { id, connectionKind: 'local', connectionUri: null, state: 'connected' });
}

function wire(id: string, over: Record<string, unknown> = {}) {
  return {
    id, project: 'origin:github.com/acme/app', projectName: 'app', agent: 'claude', prompt: 'p', title: id,
    priority: 'normal', rank: 1024, state: 'queued', attempts: 0, createdAt: '2026-12-08T10:00:00Z', ...over
  };
}

function listing(items: unknown[], over: Record<string, unknown> = {}) {
  return async () => ({
    ok: true,
    value: {
      items, paused: { global: false, projects: [] }, maxRunning: 2, running: 0,
      capacity: { provider: 'local', state: 'ok', text: '6 cores free' }, daemonInstanceId: 'inst-1', persistent: true, ...over
    }
  });
}

describe('backlogStore', () => {
  beforeEach(() => {
    asked.length = 0;
    answers = {};
    managers.clear();
    hostLinks.reset();
    backlogStore.reset();
  });

  it('lists a host this window is connected to, with no tab on it, and once however many tabs it gets', async () => {
    answers['backlog:list'] = listing([wire('bl_a'), wire('bl_b')]);
    link('buildhost2');
    await settle();
    manager('sm1', 'buildhost2');
    emit('sm:connected', { sessionManagerId: 'sm1', connectionKey: 'buildhost2' });
    await settle();

    const lists = asked.filter((a) => a.type === 'backlog:list');
    expect(lists).toHaveLength(1);
    expect(lists[0].payload).toEqual({ sessionManagerId: 'host:buildhost2' });
    expect((lists[0].opts as { timeoutMs?: number }).timeoutMs).toBeGreaterThan(0);
    const h = backlogStore.host('buildhost2')!;
    expect(Object.keys(h.items).sort()).toEqual(['bl_a', 'bl_b']);
    expect(h).toMatchObject({ maxRunning: 2, running: 0, daemonInstanceId: 'inst-1', capacity: { text: '6 cores free' } });
  });

  it('reads every connected host again when asked to, also one whose first list failed, and none that is gone', async () => {
    answers['backlog:list'] = async () => ({ ok: false, error: { message: 'No answer' } });
    link('buildhost2');
    link('buildhost3');
    await settle();
    emit('host:unlinked', { sessionManagerId: 'host:buildhost3', connectionKey: 'buildhost3' });
    await settle();
    expect(backlogStore.hosts).toEqual([]);

    asked.length = 0;
    answers['backlog:list'] = listing([wire('bl_a')]);
    await backlogStore.refreshAll();
    expect(asked.filter((a) => a.type === 'backlog:list').map((a) => a.payload)).toEqual([{ sessionManagerId: 'host:buildhost2' }]);
    expect(backlogStore.itemsOn('buildhost2').map((i) => i.id)).toEqual(['bl_a']);
  });

  it('treats a host whose daemon refuses the list as having no backlog', async () => {
    manager('sm1');
    answers['backlog:list'] = async () => ({ ok: false, error: { message: 'Unknown method' } });
    await backlogStore.refresh('sm1');
    expect(backlogStore.hosts).toEqual([]);
  });

  it('merges backlog:changed / removed / state pushes by the stamped session manager', async () => {
    manager('sm1', 'buildhost2');
    answers['backlog:list'] = listing([wire('bl_a')]);
    await backlogStore.refresh('sm1', 'buildhost2');

    emit('backlog:changed', { sessionManagerId: 'sm1', item: wire('bl_a', { state: 'running', activity: 'working', processId: 'p9' }) });
    emit('backlog:changed', { sessionManagerId: 'sm1', item: wire('bl_new') });
    expect(backlogStore.host('buildhost2')!.items.bl_a).toMatchObject({ state: 'running', activity: 'working', processId: 'p9' });
    expect(backlogStore.itemsOn('buildhost2').map((i) => i.id).sort()).toEqual(['bl_a', 'bl_new']);

    emit('backlog:removed', { sessionManagerId: 'sm1', id: 'bl_new' });
    expect(backlogStore.itemsOn('buildhost2').map((i) => i.id)).toEqual(['bl_a']);

    emit('backlog:state', { sessionManagerId: 'sm1', paused: { global: true, projects: ['origin:github.com/acme/app'] }, maxRunning: 3, running: 1 });
    expect(backlogStore.host('buildhost2')).toMatchObject({ paused: { global: true, projects: ['origin:github.com/acme/app'] }, maxRunning: 3, running: 1, capacity: { text: '6 cores free' } });

    // A push from a manager this window cannot place is not guessed onto a host.
    emit('backlog:changed', { sessionManagerId: 'nobody', item: wire('bl_stray') });
    expect(backlogStore.count).toBe(1);
  });

  it('drops a host it is no longer connected to when its last session manager is gone, but not while another remains', async () => {
    manager('sm1', 'buildhost2');
    manager('sm2', 'buildhost2');
    answers['backlog:list'] = listing([wire('bl_a')]);
    link('buildhost2');
    await settle();
    emit('host:unlinked', { sessionManagerId: 'host:buildhost2', connectionKey: 'buildhost2' });

    managers.delete('sm1');
    emit('sm:disconnected', { sessionManagerId: 'sm1' });
    expect(backlogStore.host('buildhost2')).toBeDefined();

    // A retained manager is not gone.
    emit('sm:disconnected', { sessionManagerId: 'sm2', retained: true });
    expect(backlogStore.host('buildhost2')).toBeDefined();

    managers.delete('sm2');
    emit('sm:disconnected', { sessionManagerId: 'sm2' });
    expect(backlogStore.host('buildhost2')).toBeUndefined();
  });

  it('drops a host whose connection goes down, and lists it again on the next connect', async () => {
    manager('sm1', 'buildhost2');
    answers['backlog:list'] = listing([wire('bl_a')]);
    link('buildhost2');
    await settle();
    emit('connection:stateChanged', { connectionKey: 'buildhost2', state: 'reconnecting' });
    expect(backlogStore.host('buildhost2')).toBeDefined();
    emit('connection:stateChanged', { connectionKey: 'buildhost2', state: 'disconnected' });
    expect(backlogStore.host('buildhost2')).toBeUndefined();

    link('buildhost2');
    await settle();
    expect(asked.filter((a) => a.type === 'backlog:list')).toHaveLength(2);
    expect(backlogStore.host('buildhost2')).toBeDefined();
  });

  /** Holds every answer to `backlog:list` until the test gives it. */
  function heldLists(): Array<(items: unknown[]) => void> {
    const give: Array<(items: unknown[]) => void> = [];
    answers['backlog:list'] = () => new Promise((resolve) => give.push((items) => void listing(items)().then(resolve)));
    return give;
  }

  it('keeps what the host announced while its list was on the way, whatever that list says', async () => {
    manager('sm1', 'buildhost2');
    const give = heldLists();
    link('buildhost2');
    emit('backlog:changed', { sessionManagerId: 'sm1', item: wire('bl_new') });
    emit('backlog:changed', { sessionManagerId: 'sm1', item: wire('bl_a', { state: 'running' }) });
    emit('backlog:removed', { sessionManagerId: 'sm1', id: 'bl_gone' });
    emit('backlog:state', { sessionManagerId: 'sm1', paused: { global: true, projects: [] } });
    give[0]([wire('bl_a'), wire('bl_gone')]);
    await settle();
    expect(give).toHaveLength(1);
    const items = backlogStore.itemsOn('buildhost2');
    expect(items.map((i) => `${i.id} ${i.state}`).sort()).toEqual(['bl_a running', 'bl_new queued']);
    expect(backlogStore.host('buildhost2')!.paused.global).toBe(true);
  });

  it('keeps the sources announced while they were being listed', async () => {
    manager('sm1', 'buildhost2');
    const src = (id: string) => ({
      id, kind: 'worktrack', project: 'origin:github.com/acme/app', projectName: 'app', settings: { workspace: 'alpha' },
      agent: 'claude', createdAt: '2026-12-09T09:00:00Z', dismissed: 0, status: { ready: 1 }
    });
    answers['backlog:list'] = listing([wire('bl_a')]);
    let give!: (v: unknown) => void;
    answers['backlog:listSources'] = () => new Promise((resolve) => { give = resolve; });
    link('buildhost2');
    await settle();
    emit('backlog:sources', { sessionManagerId: 'sm1', sources: [src('src_new')] });
    give({ ok: true, value: { sources: [src('src_old')], kinds: [] } });
    await settle();
    expect(backlogStore.host('buildhost2')!.sources.map((s) => s.id)).toEqual(['src_new']);
  });

  it('leaves out an act\'s answer when the host has said more about the item since', async () => {
    manager('sm1');
    answers['backlog:list'] = listing([wire('bl_a'), wire('bl_b')]);
    await backlogStore.refresh('sm1');
    let give!: (v: unknown) => void;
    answers['backlog:update'] = () => new Promise((resolve) => { give = resolve; });

    let acting = backlogStore.setPriority('local', 'bl_a', 'high');
    emit('backlog:changed', { sessionManagerId: 'sm1', item: wire('bl_a', { priority: 'high', state: 'running' }) });
    give({ ok: true, value: { item: wire('bl_a', { priority: 'high' }) } });
    expect(await acting).toBeNull();
    expect(backlogStore.host('local')!.items.bl_a.state).toBe('running');

    acting = backlogStore.setPriority('local', 'bl_b', 'high');
    emit('backlog:removed', { sessionManagerId: 'sm1', id: 'bl_b' });
    give({ ok: true, value: { item: wire('bl_b', { priority: 'high' }) } });
    expect(await acting).toBeNull();
    expect(backlogStore.host('local')!.items.bl_b).toBeUndefined();
  });

  it('leaves out an answer from before the connection dropped', async () => {
    manager('sm1', 'buildhost2');
    const give = heldLists();
    link('buildhost2');
    emit('connection:stateChanged', { connectionKey: 'buildhost2', state: 'disconnected' });
    give[0]([wire('bl_old')]);
    await settle();
    expect(backlogStore.host('buildhost2')).toBeUndefined();

    link('buildhost2');
    give[1]([wire('bl_a')]);
    await settle();
    expect(backlogStore.itemsOn('buildhost2').map((i) => i.id)).toEqual(['bl_a']);
  });

  it('sends each act with the host\'s session manager and applies the answer', async () => {
    manager('sm1');
    answers['backlog:list'] = listing([wire('bl_a'), wire('bl_b', { rank: 2048 }), wire('bl_f', { state: 'failed', reason: 'no-folder' })]);
    await backlogStore.refresh('sm1');

    answers['backlog:add'] = async (p) => ({ ok: true, value: { item: wire('bl_new', { prompt: p.prompt, priority: p.priority }) } });
    expect(await backlogStore.add({ hostKey: 'local', project: 'origin:github.com/acme/app', prompt: 'Fix login', agent: 'agy', priority: 'high', title: '' })).toBeNull();
    expect(asked.find((a) => a.type === 'backlog:add')!.payload).toEqual({ sessionManagerId: 'sm1', project: 'origin:github.com/acme/app', prompt: 'Fix login', agent: 'agy', priority: 'high' });
    // This computer's daemon keeps which host was last added to.
    expect(asked.at(-1)!.type).toBe('backlog:choseHost');
    expect(backlogStore.host('local')!.items.bl_new.priority).toBe('high');

    answers['backlog:reorder'] = async () => ({ ok: true, value: { item: wire('bl_b', { rank: 512 }) } });
    expect(await backlogStore.reorder('local', 'bl_b', { beforeId: 'bl_a' })).toBeNull();
    expect(asked.at(-1)).toMatchObject({ type: 'backlog:reorder', payload: { sessionManagerId: 'sm1', id: 'bl_b', beforeId: 'bl_a' } });
    expect(backlogStore.host('local')!.items.bl_b.rank).toBe(512);

    await backlogStore.reorder('local', 'bl_a', { position: 'bottom' });
    expect(asked.at(-1)!.payload).toEqual({ sessionManagerId: 'sm1', id: 'bl_a', position: 'bottom' });

    answers['backlog:update'] = async () => ({ ok: true, value: { item: wire('bl_a', { priority: 'urgent' }) } });
    await backlogStore.setPriority('local', 'bl_a', 'urgent');
    expect(asked.at(-1)!.payload).toEqual({ sessionManagerId: 'sm1', id: 'bl_a', priority: 'urgent' });
    expect(backlogStore.host('local')!.items.bl_a.priority).toBe('urgent');

    answers['backlog:retry'] = async () => ({ ok: true, value: { item: wire('bl_f') } });
    await backlogStore.retry('local', 'bl_f');
    expect(asked.at(-1)).toMatchObject({ type: 'backlog:retry', payload: { id: 'bl_f' } });
    expect(backlogStore.host('local')!.items.bl_f.state).toBe('queued');

    answers['backlog:reopen'] = async () => ({ ok: true, value: { item: wire('bl_f', { state: 'running' }) } });
    await backlogStore.reopen('local', 'bl_f');
    expect(asked.at(-1)).toMatchObject({ type: 'backlog:reopen', payload: { id: 'bl_f' } });
    expect(backlogStore.host('local')!.items.bl_f.state).toBe('running');

    answers['backlog:remove'] = async () => ({ ok: true, value: { id: 'bl_a', removed: true } });
    expect(await backlogStore.remove('local', 'bl_a')).toBeNull();
    expect(backlogStore.host('local')!.items.bl_a).toBeUndefined();
  });

  it('"Clear finished" drops what the host says is gone, and keeps an item the host kept', async () => {
    manager('sm1');
    answers['backlog:list'] = listing([wire('bl_q'), wire('bl_done', { state: 'finished' }), wire('bl_bad', { state: 'failed' })]);
    await backlogStore.refresh('sm1');

    answers['backlog:clear'] = async () => ({ ok: true, value: { removed: 1 } });
    expect(await backlogStore.clearEnded('local')).toBeNull();
    expect(asked.at(-1)).toMatchObject({ type: 'backlog:clear', payload: { sessionManagerId: 'sm1' } });
    expect(Object.keys(backlogStore.host('local')!.items).sort()).toEqual(['bl_bad', 'bl_done', 'bl_q']);
    backlogStore.removed({ sessionManagerId: 'sm1', id: 'bl_bad' });
    expect(Object.keys(backlogStore.host('local')!.items).sort()).toEqual(['bl_done', 'bl_q']);
  });

  it('pauses and resumes globally or per project, applying the paused answer', async () => {
    manager('sm1');
    answers['backlog:list'] = listing([wire('bl_a')]);
    await backlogStore.refresh('sm1');

    answers['backlog:pause'] = async (p) => ({ ok: true, value: { paused: { global: !p.project, projects: p.project ? [p.project] : [] } } });
    await backlogStore.pause('local', 'origin:github.com/acme/app');
    expect(asked.at(-1)).toMatchObject({ type: 'backlog:pause', payload: { sessionManagerId: 'sm1', project: 'origin:github.com/acme/app' } });
    expect(backlogStore.host('local')!.paused).toEqual({ global: false, projects: ['origin:github.com/acme/app'] });

    await backlogStore.pause('local');
    expect(asked.at(-1)!.payload).toEqual({ sessionManagerId: 'sm1' });
    expect(backlogStore.host('local')!.paused.global).toBe(true);

    answers['backlog:resume'] = async () => ({ ok: true, value: { paused: { global: false, projects: [] } } });
    await backlogStore.resume('local');
    expect(asked.at(-1)!.type).toBe('backlog:resume');
    expect(backlogStore.host('local')!.paused).toEqual({ global: false, projects: [] });
  });

  it('hands back the daemon\'s refusal and changes nothing', async () => {
    manager('sm1');
    answers['backlog:list'] = listing([wire('bl_a', { state: 'starting' })]);
    await backlogStore.refresh('sm1');
    answers['backlog:remove'] = async () => ({ ok: false, error: { message: 'The item is starting' } });
    expect(await backlogStore.remove('local', 'bl_a')).toBe('The item is starting');
    expect(backlogStore.host('local')!.items.bl_a).toBeDefined();
  });

  it('lists a host\'s sources after its items, applies the sources push, and adds and removes them', async () => {
    manager('sm1', 'buildhost2');
    answers['backlog:list'] = listing([wire('bl_a', {
      source: { kind: 'worktrack', ref: '019b2c3d4e5f', url: 'https://track.example/ui/t/019b2c3d4e5f', sourceId: 'src_1' },
      lease: { state: 'held', expiresAt: '2026-12-09T15:00:00Z', note: null }
    })]);
    const src = (id: string, ready = 0) => ({
      id, kind: 'worktrack', project: 'origin:github.com/acme/app', projectName: 'app', settings: { workspace: 'alpha' },
      agent: 'claude', createdAt: '2026-12-09T09:00:00Z', dismissed: 0, status: { lastPullAt: '2026-12-09T09:01:00Z', ready }
    });
    answers['backlog:listSources'] = async () => ({
      ok: true, value: { sources: [src('src_1', 2)], kinds: [{ kind: 'worktrack', settings: [{ name: 'workspace', required: true, help: 'w' }] }] }
    });
    await backlogStore.refresh('sm1', 'buildhost2');
    await settle();

    const h = backlogStore.host('buildhost2')!;
    expect(h.items.bl_a.source).toEqual({ kind: 'worktrack', ref: '019b2c3d4e5f', url: 'https://track.example/ui/t/019b2c3d4e5f', sourceId: 'src_1' });
    expect(h.items.bl_a.lease).toMatchObject({ state: 'held' });
    expect(h.sources.map((x) => x.id)).toEqual(['src_1']);
    expect(h.sources[0].status.ready).toBe(2);
    expect(h.sourceKinds).toEqual([{ kind: 'worktrack', settings: [{ name: 'workspace', required: true, help: 'w' }] }]);

    emit('backlog:sources', { sessionManagerId: 'sm1', sources: [src('src_1', 5)] });
    expect(backlogStore.host('buildhost2')!.sources[0].status.ready).toBe(5);

    answers['backlog:addSource'] = async () => ({ ok: true, value: { source: src('src_2') } });
    expect(await backlogStore.addSource({ hostKey: 'buildhost2', project: 'app', kind: 'worktrack', settings: { workspace: 'beta' } })).toBeNull();
    expect(asked.at(-1)).toMatchObject({
      type: 'backlog:addSource', payload: { sessionManagerId: 'sm1', project: 'app', kind: 'worktrack', settings: { workspace: 'beta' } }
    });
    expect(backlogStore.host('buildhost2')!.sources.map((x) => x.id)).toEqual(['src_1', 'src_2']);

    const start = { agent: 'agy', model: 'gemini-helium-high', effort: null, rules: [], skipPermissions: false };
    answers['backlog:updateSource'] = async () => ({ ok: true, value: { source: { ...src('src_1'), ...start } } });
    expect(await backlogStore.updateSource('buildhost2', 'src_1', start)).toBeNull();
    expect(asked.at(-1)).toMatchObject({ type: 'backlog:updateSource', payload: { sessionManagerId: 'sm1', id: 'src_1', ...start } });
    expect(backlogStore.host('buildhost2')!.sources[0]).toMatchObject(start);

    answers['backlog:removeSource'] = async () => ({ ok: false, error: { message: 'An item of that source is running' } });
    expect(await backlogStore.removeSource('buildhost2', 'src_1')).toBe('An item of that source is running');
    answers['backlog:removeSource'] = async () => ({ ok: true, value: { id: 'src_1', removed: true } });
    expect(await backlogStore.removeSource('buildhost2', 'src_1')).toBeNull();
    expect(backlogStore.host('buildhost2')!.sources.map((x) => x.id)).toEqual(['src_2']);
  });

  it('refuses an act on a host no session manager reaches, without asking', async () => {
    expect(await backlogStore.retry('build9', 'bl_x')).toBe('That host is not connected');
    expect(asked).toHaveLength(0);
  });

  it('acts on a plan name the plan that was seen, and the answer is shown at once', async () => {
    answers['backlog:list'] = listing([wire('bl_a', { state: 'ready', planning: { revision: 3 } })]);
    answers['backlog:start'] = async () => ({ ok: true, value: { item: wire('bl_a', { state: 'starting', planning: { revision: 3 } }) } });
    answers['backlog:planSettings'] = async () => ({ ok: true, value: { plans: { onItsOwn: false, writer: true, shared: [{ path: 'go.sum', merge: 'tidy' }] } } });
    link('buildhost2');
    await settle();
    expect(await backlogStore.startNow('buildhost2', 'bl_a', 3)).toBeNull();
    expect(asked.find((a) => a.type === 'backlog:start')!.payload).toMatchObject({ id: 'bl_a', revision: 3 });
    expect(backlogStore.host('buildhost2')!.items.bl_a.state).toBe('starting');
    expect(await backlogStore.planSettings('buildhost2', { project: 'origin:github.com/acme/app' })).toEqual({ shared: [{ path: 'go.sum', merge: 'tidy' }] });
    expect(backlogStore.host('buildhost2')!.plans).toMatchObject({ onItsOwn: false, writer: true });
  });
});
