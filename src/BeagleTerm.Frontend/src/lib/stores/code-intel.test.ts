import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

import {
  codeIntelStore, createCodeIntelClient, normalizeLocations, normalizeModules, normalizeSearch, normalizeStatus,
  normalizeSummary, normalizeSymbols, projectPath, relativeToProject, scopeOf
} from './code-intel.svelte';
import { repoLocationFrom } from './git';

const target = { sessionManagerId: 'sm-1', root: '/work/app' };

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}
const sentOf = (type: string) =>
  mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1] as Record<string, any>);
const reply = (type: string, request: Record<string, any>, body: Record<string, unknown>) =>
  deliver(`${type}:result`, { ...body, correlationId: request.correlationId });
const flush = () => new Promise((r) => setTimeout(r, 0));

beforeEach(() => {
  handlers.clear();
  mockSend.mockReset();
  codeIntelStore.reset();
  codeIntelStore.setClockForTests(null);
});
afterEach(() => { codeIntelStore.setClockForTests(null); });

describe('createCodeIntelClient', () => {
  it('carries the binding on every call, last, so params cannot re-point it', async () => {
    const client = createCodeIntelClient(target);
    const p = client.call('code:custom', { root: '/elsewhere', sessionManagerId: 'other', x: 1 });
    const [sent] = sentOf('code:custom');
    expect(sent).toMatchObject({ root: '/work/app', sessionManagerId: 'sm-1', x: 1 });
    reply('code:custom', sent, { ok: 1 });
    expect((await p).ok).toBe(true);
  });

  it('a new search in the same lane aborts the one before it, and sends rpc:cancel', async () => {
    const client = createCodeIntelClient(target);
    const first = client.search('foo');
    const second = client.search('food');
    const a = await first;
    expect(a.ok).toBe(false);
    if (!a.ok) expect(a.error.code).toBe('aborted');
    const [s1, s2] = sentOf('code:search');
    expect(sentOf('rpc:cancel').map((c) => c.correlationId)).toContain(s1.correlationId);
    reply('code:search', s2, { available: true, results: [{ path: 'a.ts', line: 3, preview: 'food()' }] });
    const b = await second;
    expect(b.ok && b.value.results[0]).toMatchObject({ path: 'a.ts', line: 3 });
  });

  it('different lanes do not supersede each other', async () => {
    const client = createCodeIntelClient(target);
    const s = client.search('foo');
    const y = client.symbols({ query: 'foo' });
    reply('code:symbols', sentOf('code:symbols')[0], { available: true, symbols: [] });
    reply('code:search', sentOf('code:search')[0], { available: true, results: [] });
    expect((await s).ok).toBe(true);
    expect((await y).ok).toBe(true);
  });

  it('a caller signal aborts its call', async () => {
    const client = createCodeIntelClient(target);
    const ctl = new AbortController();
    const p = client.summary({}, { signal: ctl.signal });
    ctl.abort();
    expect((await p).ok).toBe(false);
  });

  it('disconnect aborts in-flight calls and short-circuits new ones; connect resumes', async () => {
    const client = createCodeIntelClient(target);
    const p = client.modules();
    client.disconnect();
    expect((await p).ok).toBe(false);
    expect((await client.status()).ok).toBe(false);
    expect(sentOf('code:status')).toHaveLength(0);
    client.connect();
    const r = client.status();
    reply('code:status', sentOf('code:status')[0], { available: true, operations: ['search'] });
    expect((await r).ok).toBe(true);
  });

  it('a backend error reply is a failure, not a value', async () => {
    const client = createCodeIntelClient(target);
    const p = client.outline('a.ts');
    deliver('code:outline:error', { correlationId: sentOf('code:outline')[0].correlationId, error: 'boom' });
    const out = await p;
    expect(out.ok).toBe(false);
    if (!out.ok) expect(out.error.code).toBe('backend');
  });

  it('modules sends depth and path, and summary sends its path', async () => {
    const client = createCodeIntelClient(target);
    void client.modules({ depth: 2, path: 'src' });
    void client.summary({ path: 'src/lib' });
    void client.summary({ path: '.' }, { lane: 'root' });
    expect(sentOf('code:modules')[0]).toMatchObject({ depth: 2, path: 'src' });
    expect(sentOf('code:summary')[0]).toMatchObject({ path: 'src/lib' });
    expect(sentOf('code:summary')[1]).not.toHaveProperty('path');
    client.dispose();
  });
});

describe('normalizers', () => {
  it('status is available only when it says so', () => {
    expect(normalizeStatus({}).available).toBe(false);
    expect(normalizeStatus({ available: 'yes' }).available).toBe(false);
    const s = normalizeStatus({ available: true, provider: { id: 'lci' }, operations: ['search', 3] });
    expect(s).toMatchObject({ available: true, provider: { id: 'lci', displayName: 'lci' }, operations: ['search'] });
  });

  it('keeps reason and hint of an unavailable reply', () => {
    expect(normalizeStatus({ available: false, reason: 'No provider', hint: 'install lci' }))
      .toMatchObject({ available: false, reason: 'No provider', hint: 'install lci' });
  });

  it('drops nameless symbols and bounds outline depth', () => {
    let deep: any = { name: 'leaf', kind: 'function', path: 'a', line: 1 };
    for (let i = 0; i < 40; i++) deep = { name: `n${i}`, kind: 'class', path: 'a', line: 1, children: [deep] };
    const out = normalizeSymbols({ available: true, symbols: [{ kind: 'x' }, deep] });
    expect(out.symbols).toHaveLength(1);
    let d = 0;
    let s: any = out.symbols[0];
    while (s.children?.length) { s = s.children[0]; d++; }
    expect(d).toBeLessThanOrEqual(16);
  });

  it('modules drop edges to unknown nodes and self edges', () => {
    const g = normalizeModules({
      available: true,
      nodes: [{ id: 'a', path: '/a', name: 'a' }, { id: 'b', path: '/b', name: 'b' }],
      edges: [
        { from: 'a', to: 'b', kind: 'import', weight: 2 },
        { from: 'a', to: 'z', kind: 'import' },
        { from: 'a', to: 'a', kind: 'call' }
      ]
    });
    expect(g.nodes).toHaveLength(2);
    expect(g.edges).toEqual([expect.objectContaining({ from: 'a', to: 'b', kind: 'import', weight: 2 })]);
  });

  it('reads the backend status shape: provider id with its display name, ready, indexing', () => {
    const s = normalizeStatus({
      available: true, provider: 'lci', providerDisplayName: 'Lightning Code Index', ready: false,
      indexing: { phase: 'scanning', percent: 40, filesScanned: 4, filesTotal: 10 },
      operations: ['search', 'symbols'], searchModes: ['literal', 'regex']
    });
    expect(s).toMatchObject({
      available: true, ready: false, provider: { id: 'lci', displayName: 'Lightning Code Index' },
      indexing: { phase: 'scanning', percent: 40 }, searchModes: ['literal', 'regex']
    });
    expect(normalizeStatus({ available: false, reason: 'indexing' }).ready).toBe(false);
    expect(normalizeStatus({ available: true }).ready).toBe(true);
  });

  it('reads search hits as the backend sends them (hits, match, context)', () => {
    const r = normalizeSearch({
      available: true,
      hits: [{ path: 'src/a.cpp', line: 12, column: 0, match: '  run();', score: 0.4, context: { blockName: 'Server::run', blockType: 'method', startLine: 10, endLine: 20, lines: [] } }]
    });
    expect(r.results).toEqual([{ path: 'src/a.cpp', line: 12, preview: '  run();', score: 0.4, symbol: 'Server::run', kind: 'method' }]);
  });

  it('reads definitions and references into locations', () => {
    expect(normalizeLocations({ definitions: [{ name: 'run', kind: 'method', path: 'a.cpp', line: 3, signature: 'void run()' }] }).locations)
      .toEqual([{ path: 'a.cpp', line: 3, preview: 'void run()' }]);
    expect(normalizeLocations({ references: [{ path: 'b.cpp', line: 7, column: 4, context: 'run();' }] }).locations)
      .toEqual([{ path: 'b.cpp', line: 7, column: 4, preview: 'run();' }]);
  });

  it('reads the lci summary contract: module name/language, entry-point kind, confidence, "." as the root', () => {
    const s = normalizeSummary({
      available: true, root: '/abs/root', path: '.', files: 42, symbols: 913, loc: 12034,
      languages: [{ name: 'cpp', files: 40, loc: 11800 }],
      entryPointConfidence: 'heuristic',
      entryPoints: [{ name: 'IndexServer', path: 'src/server/server.cpp', line: 120, kind: 'api' }],
      modules: [
        { path: 'src/server', name: 'server', language: 'cpp', files: 9, symbols: 210, loc: 4100, summary: '9 cpp files' },
        { path: '.', files: 1, symbols: 1, loc: 5 }
      ],
      text: 'lci-cpp: 42 files'
    }, '/abs/root');
    expect(s.path).toBeNull();
    expect(s.entryPointConfidence).toBe('heuristic');
    expect(s.entryPoints[0]).toEqual({ name: 'IndexServer', path: 'src/server/server.cpp', line: 120, kind: 'api' });
    expect(s.modules[0]).toMatchObject({ name: 'server', language: 'cpp' });
    expect(s.modules[1]).toMatchObject({ path: '.', name: '(root)', language: '' });
  });

  it('a module graph keeps the root module "." and names it', () => {
    const g = normalizeModules({ nodes: [{ id: '.', path: '.', language: null, files: 1, symbols: 1, loc: 1 }, { id: 'src', path: 'src', name: 'src' }], edges: [{ from: 'src', to: '.', kind: 'call', weight: 2.5 }] });
    expect(g.nodes[0]).toMatchObject({ id: '.', name: '(root)', language: '' });
    expect(g.edges).toEqual([{ from: 'src', to: '.', kind: 'call', weight: 2.5 }]);
  });

  it('the backend contract: the root module is path "" named "(root)", kept with its edges', () => {
    const s = normalizeSummary({
      available: true, provider: 'lci', root: '/abs/root', path: null, files: 3, symbols: 4, loc: 50,
      moduleCount: 7,
      modules: [{ path: '', name: '(root)', files: 1, symbols: 1, loc: 5 }, { path: 'src', files: 2, symbols: 3, loc: 45 }, { files: 9 }]
    }, '/abs/root');
    expect(s.path).toBeNull();
    expect(s.modules.map((m) => m.path)).toEqual(['', 'src']);
    expect(s.modules[0].name).toBe('(root)');
    expect(s.moduleCount).toBe(7);
    expect(normalizeSummary({ modules: [{ path: 'a' }] }).moduleCount).toBe(1);

    const g = normalizeModules({
      nodes: [{ id: '', path: '', name: '(root)', files: 1 }, { id: 'src', path: 'src' }, { files: 2 }],
      edges: [{ from: 'src', to: '', kind: 'import', weight: 3 }, { from: 'src', to: 'gone' }]
    });
    expect(g.nodes.map((n) => [n.id, n.name])).toEqual([['', '(root)'], ['src', 'src']]);
    expect(g.edges).toEqual([{ from: 'src', to: '', kind: 'import', weight: 3 }]);
  });

  it('summary tolerates a sparse reply', () => {
    const s = normalizeSummary({ available: true }, '/r');
    expect(s.available).toBe(true);
    expect(s.languages).toEqual([]);
    expect(s.modules).toEqual([]);
  });
});

describe('paths', () => {
  it('joins relative provider paths to the root in its own separator', () => {
    expect(projectPath('/work/app', 'src/a.ts')).toBe('/work/app/src/a.ts');
    expect(projectPath('/work/app/', './src/a.ts')).toBe('/work/app/src/a.ts');
    expect(projectPath('C:\\work\\app', 'src/a.ts')).toBe('C:\\work\\app\\src\\a.ts');
    expect(projectPath('/work/app', '/etc/x')).toBe('/etc/x');
    expect(projectPath('/work/app', '.')).toBe('/work/app');
  });
  it('shows paths relative to the project', () => {
    expect(relativeToProject('/work/app', '/work/app/src/a.ts')).toBe('src/a.ts');
    expect(relativeToProject('/work/app', '/other/a.ts')).toBe('/other/a.ts');
    expect(relativeToProject('/work/app', '.')).toBe('');
    expect(relativeToProject('/work/app', 'src/a.ts')).toBe('src/a.ts');
  });
  it('a scope of "." is the whole project', () => {
    expect(scopeOf('.')).toBeNull();
    expect(scopeOf('')).toBeNull();
    expect(scopeOf('src')).toBe('src');
  });
});

describe('codeIntelStore', () => {
  it('asks status once and caches it within the TTL', async () => {
    let t = 1000;
    codeIntelStore.setClockForTests(() => t);
    const a = codeIntelStore.ensureStatus(target);
    const b = codeIntelStore.ensureStatus(target);
    expect(sentOf('code:status')).toHaveLength(1);
    reply('code:status', sentOf('code:status')[0], { available: true, operations: [] });
    expect((await a).available).toBe(true);
    expect((await b).available).toBe(true);
    await codeIntelStore.ensureStatus(target);
    expect(sentOf('code:status')).toHaveLength(1);
    expect(codeIntelStore.statusFor(target)?.available).toBe(true);
    t += 61_000;
    void codeIntelStore.ensureStatus(target);
    expect(sentOf('code:status')).toHaveLength(2);
  });

  it('a failed status is unavailable with a reason and is not cached', async () => {
    const p = codeIntelStore.ensureStatus(target);
    deliver('code:status:error', { correlationId: sentOf('code:status')[0].correlationId, error: 'no handler' });
    const s = await p;
    expect(s.available).toBe(false);
    expect(s.reason).toBeTruthy();
    void codeIntelStore.ensureStatus(target);
    expect(sentOf('code:status')).toHaveLength(2);
  });

  it("resolves a project from the host's worktree list, cached per (session, cwd)", async () => {
    const p = codeIntelStore.resolveProject('sm-1', '/work/app/src');
    await flush();
    const [req] = sentOf('git:worktree:list');
    expect(req).toMatchObject({ sessionId: 'sm-1', cwd: '/work/app/src' });
    for (const type of handlers.keys()) {
      if (type.startsWith('git:worktree:list') && !type.endsWith('error')) {
        deliver(type, { correlationId: req.correlationId, worktrees: [{ path: '/work/app', branch: 'main', isMain: true }] });
      }
    }
    expect(await p).toBe('/work/app');
    expect(await codeIntelStore.resolveProject('sm-1', '/work/app/src')).toBe('/work/app');
    expect(sentOf('git:worktree:list')).toHaveLength(1);
    expect(codeIntelStore.knownProject('sm-1', '/work/app/src')).toBe('/work/app');
  });
});

describe('codeIntelStore: an index that is building', () => {
  it('is asked again after a few seconds, not a minute', async () => {
    let t = 1000;
    codeIntelStore.setClockForTests(() => t);
    const p = codeIntelStore.ensureStatus(target);
    reply('code:status', sentOf('code:status')[0], { available: false, reason: 'indexing', hint: 'Indexing.' });
    expect((await p).reason).toBe('indexing');
    t += 6_000;
    void codeIntelStore.ensureStatus(target);
    expect(sentOf('code:status')).toHaveLength(2);
  });
});

describe('repoLocationFrom', () => {
  const reply = {
    worktrees: [
      { path: '/r', branch: 'main', isMain: true },
      { path: '/r/.wt/feat', branch: 'feat' }
    ]
  };
  it('picks the deepest worktree that contains the cwd', () => {
    expect(repoLocationFrom(reply, '/r/.wt/feat/src')).toMatchObject({ root: '/r/.wt/feat', branch: 'feat', main: { path: '/r' } });
    expect(repoLocationFrom(reply, '/r/src')).toMatchObject({ root: '/r', branch: 'main' });
  });
  it('ignores case and separators', () => {
    expect(repoLocationFrom({ worktrees: [{ path: 'C:\\Work\\App', isMain: true }] }, 'c:/work/app/src')?.root).toBe('C:\\Work\\App');
  });
  it('falls back to the main checkout, and is null for an empty reply', () => {
    expect(repoLocationFrom(reply, '/elsewhere')?.root).toBe('/r');
    expect(repoLocationFrom({}, '/x')).toBeNull();
  });
});
