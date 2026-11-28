import { describe, it, expect, vi } from 'vitest';

vi.mock('$lib/stores/messages', () => ({
  send: () => {},
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import {
  applicableSources, matchesWords, mergeSections, registerSearchSource, runSearchSources, searchSources,
  type SearchHit, type SearchSource
} from './search-sources';
import { contentHit, createCodeCommandSource, scoreContent, scoreSymbol, symbolHit } from './code-search-source';

const hit = (key: string, score: number, activate = true): SearchHit => ({
  key, title: key, score, ...(activate ? { activate: { to: 'file', path: key } } : {})
});
const src = (id: string, maxHits?: number) => ({ id, label: id, maxHits });
const project = { desktopId: 'd1', sessionManagerId: 'sm-1', root: '/work/app', ownerProcessId: 'p1' };

describe('mergeSections', () => {
  it('caps each source and the total', () => {
    const many = Array.from({ length: 20 }, (_, i) => hit(`a${i}`, 0.9 - i * 0.01));
    const out = mergeSections([{ source: src('a'), hits: many }, { source: src('b'), hits: many.map((h) => ({ ...h, key: 'b' + h.key })) }], { perSource: 6, total: 10 });
    expect(out[0].hits).toHaveLength(6);
    expect(out[1].hits).toHaveLength(4);
  });

  it('honours a source\'s own maxHits over the default', () => {
    const out = mergeSections([{ source: src('a', 2), hits: [hit('x', 0.5), hit('y', 0.6), hit('z', 0.7)] }]);
    expect(out[0].hits.map((h) => h.key)).toEqual(['z', 'y']);
  });

  it('orders sections by their best hit, ties by registration order', () => {
    const out = mergeSections([
      { source: src('low'), hits: [hit('l', 0.4)] },
      { source: src('high'), hits: [hit('h', 0.9)] },
      { source: src('tie'), hits: [hit('t', 0.4)] }
    ]);
    expect(out.map((s) => s.sourceId)).toEqual(['high', 'low', 'tie']);
  });

  it('dedupes by key keeping the best score, and clamps scores', () => {
    const out = mergeSections([{ source: src('a'), hits: [hit('x', 0.3), hit('x', 5), hit('y', Number.NaN)] }]);
    expect(out[0].hits).toEqual([expect.objectContaining({ key: 'x', score: 1 }), expect.objectContaining({ key: 'y', score: 0 })]);
  });

  it('puts informational rows last and a section of only those last', () => {
    const out = mergeSections([
      { source: src('info'), hits: [hit('why', 0, false)] },
      { source: src('a'), hits: [hit('i', 0, false), hit('x', 0.2)] }
    ]);
    expect(out.map((s) => s.sourceId)).toEqual(['a', 'info']);
    expect(out[0].hits.map((h) => h.key)).toEqual(['x', 'i']);
  });

  it('drops empty sections', () => {
    expect(mergeSections([{ source: src('a'), hits: [] }])).toEqual([]);
  });
});

describe('applicableSources', () => {
  const sources: SearchSource[] = [
    { id: 'p', label: 'p', owner: 'x', requiresProject: true, search: () => [] },
    { id: 'long', label: 'l', owner: 'x', minQueryLength: 4, search: () => [] },
    { id: 'any', label: 'a', owner: 'x', search: () => [] }
  ];
  it('skips project sources without a project and honours min length', () => {
    expect(applicableSources(sources, { query: 'abc', project: null }).map((s) => s.id)).toEqual(['any']);
    expect(applicableSources(sources, { query: 'abcd', project }).map((s) => s.id)).toEqual(['p', 'long', 'any']);
    expect(applicableSources(sources, { query: ' a ', project })).toEqual([]);
  });
});

describe('runSearchSources', () => {
  it('reports each source as it settles, prefixes keys, and survives a throwing source', async () => {
    let release!: () => void;
    const slow: SearchSource = {
      id: 'slow', label: 'Slow', owner: 'x',
      search: () => new Promise<SearchHit[]>((r) => { release = () => r([hit('s', 0.5)]); })
    };
    const fast: SearchSource = { id: 'fast', label: 'Fast', owner: 'x', search: () => [hit('f', 0.9)] };
    const bad: SearchSource = { id: 'bad', label: 'Bad', owner: 'x', search: () => { throw new Error('no'); } };
    const updates: string[][] = [];
    const run = runSearchSources([slow, fast, bad], { query: 'qq', project: null, signal: new AbortController().signal },
      (sections) => updates.push(sections.flatMap((s) => s.hits.map((h) => h.key))));
    await new Promise((r) => setTimeout(r, 0));
    expect(updates.at(-1)).toEqual(['fast:f']);
    release();
    const final = await run;
    expect(final.flatMap((s) => s.hits.map((h) => h.key))).toEqual(['fast:f', 'slow:s']);
  });

  it('reports nothing after abort', async () => {
    const ctl = new AbortController();
    const onUpdate = vi.fn();
    const s: SearchSource = { id: 's', label: 's', owner: 'x', search: async () => { ctl.abort(); return [hit('a', 1)]; } };
    expect(await runSearchSources([s], { query: 'qq', project: null, signal: ctl.signal }, onUpdate)).toEqual([]);
    expect(onUpdate).not.toHaveBeenCalled();
  });
});

describe('registry', () => {
  it('registers, refuses duplicates, and unregisters exactly its own', () => {
    const s: SearchSource = { id: 'reg-test', label: 'r', owner: 'p', search: () => [] };
    const off = registerSearchSource(s);
    expect(searchSources().some((x) => x.id === 'reg-test')).toBe(true);
    expect(() => registerSearchSource({ ...s })).toThrow();
    off();
    off();
    expect(searchSources().some((x) => x.id === 'reg-test')).toBe(false);
  });
});

describe('code scoring', () => {
  it('exact > prefix > word boundary > substring > fuzzy', () => {
    const q = 'store';
    const scores = ['store', 'storeFor', 'createStore', 'restored', 'xyz'].map((n) => scoreSymbol(n, q));
    for (let i = 1; i < scores.length; i++) expect(scores[i]).toBeLessThan(scores[i - 1]);
  });

  it('a good symbol match outranks a plain content hit', () => {
    const content = scoreContent({ path: 'a', line: 1, preview: 'x' }, 0, 'widget');
    expect(scoreSymbol('widgetPanelStore', 'widget')).toBeGreaterThan(content);
  });

  it('builds file hits relative to the project', () => {
    const s = symbolHit('/work/app', { name: 'open', kind: 'function', path: '/work/app/src/a.ts', line: 9, container: 'store' }, 'open');
    expect(s).toMatchObject({ title: 'open', subtitle: 'src/a.ts:9', badge: 'function', activate: { to: 'file', path: '/work/app/src/a.ts', line: 9 } });
    const c = contentHit('/work/app', { path: 'src/b.ts', line: 3, column: 5, preview: '  foo()  ' }, 0, 'foo');
    expect(c).toMatchObject({ title: 'foo()', subtitle: 'src/b.ts:3', badge: 'text', activate: { to: 'file', line: 3, column: 5 } });
  });
});

describe('code command source', () => {
  it('matches the panel commands by word prefix', async () => {
    const s = createCodeCommandSource();
    const ctx = (query: string) => ({ query, project, signal: new AbortController().signal });
    expect((await s.search(ctx('module'))).map((h) => h.key)).toEqual(['codeModules']);
    expect((await s.search(ctx('code sum'))).map((h) => h.key)).toEqual(['codeSummary']);
    expect(await s.search(ctx('zzz'))).toEqual([]);
    expect((await s.search(ctx('map')))[0]).toMatchObject({ title: 'Module map: app', activate: { to: 'panel', kind: 'codeModules' } });
  });

  it('matchesWords needs every term', () => {
    expect(matchesWords('Code summary', 'co su')).toBe(true);
    expect(matchesWords('Code summary', 'co map')).toBe(false);
    expect(matchesWords('Code summary', '')).toBe(false);
  });
});
