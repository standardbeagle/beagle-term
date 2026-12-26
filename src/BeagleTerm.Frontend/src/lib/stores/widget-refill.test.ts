import { describe, it, expect } from 'vitest';
import { panelArgs, refillRequest, normalizeRefill, isRefillableKind } from './widget-refill';

describe('panelArgs', () => {
  it('reads the DAG count, falling back to how many nodes it drew', () => {
    expect(panelArgs('gitDag', { Count: 20, All: true, Nodes: [] })).toEqual({ count: 20, all: true });
    expect(panelArgs('gitDag', { Nodes: [{}, {}, {}] })).toEqual({ count: 3, all: false });
    expect(panelArgs('gitDag', {})).toBeNull();
  });

  it('reads the blame file and a sane line range', () => {
    expect(panelArgs('gitBlame', { Path: 'a.ts' })).toEqual({ path: 'a.ts' });
    expect(panelArgs('gitBlame', { Path: 'a.ts', StartLine: 3, EndLine: 9 })).toEqual({ path: 'a.ts', startLine: 3, endLine: 9 });
    // An inverted or junk range is dropped, never sent (the daemon refuses it).
    expect(panelArgs('gitBlame', { Path: 'a.ts', StartLine: 9, EndLine: 3 })).toEqual({ path: 'a.ts', startLine: 9 });
    expect(panelArgs('gitBlame', { Path: 'a.ts', StartLine: -1, EndLine: 'x' })).toEqual({ path: 'a.ts' });
    expect(panelArgs('gitBlame', {})).toBeNull();
  });

  it('is null for the kinds that need no arguments', () => {
    expect(panelArgs('gitStatus', { Branch: 'main' })).toBeNull();
  });
});

describe('refillRequest', () => {
  it('needs only the binding for status, bisect and conflicts', () => {
    expect(refillRequest('gitStatus', null)).toEqual({ method: 'git:statusRefresh', params: {} });
    expect(refillRequest('gitBisect', null)?.method).toBe('git:bisect:status');
    expect(refillRequest('gitConflict', null)?.method).toBe('git:mergeState');
  });

  it('caps the DAG count at what the daemon accepts', () => {
    expect(refillRequest('gitDag', { count: 5000 })).toEqual({ method: 'git:dag', params: { count: 1000, all: false } });
    expect(refillRequest('gitDag', null)).toEqual({ method: 'git:dag', params: { count: 50, all: false } });
  });

  it('cannot refill a blame with no file', () => {
    expect(refillRequest('gitBlame', null)).toBeNull();
    expect(refillRequest('gitBlame', { path: 'a.ts', endLine: 4 })).toEqual({ method: 'git:blame', params: { path: 'a.ts', endLine: 4 } });
  });

  it('knows which kinds can ever refill', () => {
    expect(isRefillableKind('gitBlame')).toBe(true);
    expect(isRefillableKind('progress' as never)).toBe(false);
  });
});

describe('gitHistory', () => {
  it('keeps the base it was asked for, and leaves an unasked one to the host', () => {
    expect(refillRequest('gitHistory', null)).toEqual({ method: 'git:historyPreview', params: { remembers: true } });
    expect(refillRequest('gitHistory', { onto: 'dev' })?.params).toEqual({ remembers: true, onto: 'dev' });
    expect(panelArgs('gitHistory', normalizeRefill('gitHistory', { onto: 'dev' }, { onto: 'dev' }))).toEqual({ onto: 'dev' });
    expect(panelArgs('gitHistory', normalizeRefill('gitHistory', { onto: 'main' }, null))).toBeNull();
  });

  it('keeps a proposal on screen through a refresh, and only while it is on screen', () => {
    const args = panelArgs('gitHistory', { requestedOnto: 'dev', proposal: { shown: true, summary: { id: 'p1' } } });
    expect(refillRequest('gitHistory', args)?.params).toEqual({ remembers: true, onto: 'dev', proposal: 'p1' });
    expect(panelArgs('gitHistory', { proposal: { shown: false, summary: { id: 'p1' } } })).toBeNull();
  });
});

describe('normalizeRefill', () => {
  it('passes the bisect and conflict replies through', () => {
    const v = { active: true };
    expect(normalizeRefill('gitBisect', v)).toBe(v);
  });

  it('tolerates a reply missing its arrays', () => {
    expect(normalizeRefill('gitDag', {}, { count: 10 })).toEqual({ Nodes: [], Edges: [], MaxColumns: 1, Count: 10, All: false });
  });
});
