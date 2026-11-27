import { describe, it, expect, vi } from 'vitest';

vi.mock('$lib/stores/messages', () => ({
  send: () => {},
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import {
  codeModulesArgs, codeModulesRefill, codeSummaryArgs, codeSummaryRefill, normalizeCodeModulesData,
  isTransientReason, normalizeCodeSummaryData, parseKinds, readModulesData, readSummaryData, unavailableMessage
} from './code-panels';
import { panelKinds } from '$lib/stores/widget-panel-kinds.svelte';

describe('code summary panel', () => {
  it('refills the whole project or its persisted module scope', () => {
    expect(codeSummaryRefill(null)).toEqual({ method: 'code:summary', params: {} });
    expect(codeSummaryRefill({ path: 'src/lib' })).toEqual({ method: 'code:summary', params: { path: 'src/lib' } });
    // lci's root module is ".", which is the whole project, not a scope.
    expect(codeSummaryRefill({ path: '.' })).toEqual({ method: 'code:summary', params: {} });
  });

  it('persists the scope as its args, and data round-trips through normalize', () => {
    expect(codeSummaryArgs({})).toBeNull();
    const data = normalizeCodeSummaryData({ available: true, files: 3, languages: [{ name: 'ts', files: 3, loc: 30 }] }, { path: 'src' });
    expect(codeSummaryArgs(data)).toEqual({ path: 'src' });
    expect(readSummaryData(data)).toMatchObject({ available: true, files: 3, path: 'src' });
  });

  it('empty data (a restored panel before its refill) reads as not loaded', () => {
    expect(readSummaryData({})).toBeNull();
  });
});

describe('module map panel', () => {
  it('sends depth and path but never the kinds display filter', () => {
    expect(codeModulesRefill({ depth: 2, path: 'src', kinds: 'import' })).toEqual({ method: 'code:modules', params: { depth: 2, path: 'src' } });
    expect(codeModulesRefill(null)).toEqual({ method: 'code:modules', params: {} });
  });

  it('persists depth, path and the kinds filter', () => {
    expect(codeModulesArgs({})).toBeNull();
    expect(codeModulesArgs({ depth: 3, path: 'src', kinds: 'call' })).toEqual({ depth: 3, path: 'src', kinds: 'call' });
    const data = normalizeCodeModulesData({ available: true, nodes: [], edges: [] }, { kinds: 'call', depth: 1 });
    expect(data).toMatchObject({ kinds: 'call', depth: 1 });
    expect(readModulesData(data)).toMatchObject({ available: true, depth: 1, path: null });
  });

  it('parseKinds falls back to all kinds for nothing or nonsense', () => {
    expect(parseKinds(undefined)).toEqual(['import', 'call']);
    expect(parseKinds('bogus')).toEqual(['import', 'call']);
    expect(parseKinds('call,import')).toEqual(['import', 'call']);
    expect(parseKinds(['call'])).toEqual(['call']);
  });
});

describe('unavailableMessage', () => {
  it('turns a reason code into a sentence and keeps the hint beneath it', () => {
    expect(unavailableMessage({ reason: 'noProvider', hint: 'Install lci.' }, 'box'))
      .toEqual({ title: 'No code intelligence provider is installed on box.', hint: 'Install lci.' });
    expect(unavailableMessage({ reason: 'indexing' }).title).toBe('This project is still being indexed.');
    expect(isTransientReason('indexing')).toBe(true);
    expect(isTransientReason('noProvider')).toBe(false);
  });
  it('shows a provider sentence as is, never a bare unknown code', () => {
    expect(unavailableMessage({ reason: "no indexed files under 'x'" }).title).toBe("no indexed files under 'x'");
    expect(unavailableMessage({ reason: 'someNewCode', hint: 'Do the thing.' })).toEqual({ title: 'Do the thing.', hint: null });
    expect(unavailableMessage({ reason: 'someNewCode' }).title).toBe('Code intelligence is not available.');
  });
  it('names the host when it has to make up its own line', () => {
    expect(unavailableMessage({}, 'box')).toEqual({ title: 'Code intelligence is not available on box.', hint: null });
    expect(unavailableMessage(null).title).toBe('Code intelligence is not available.');
  });
});

describe('panel kind registry', () => {
  it('has the git and code kinds built in, persistable where they can refill', () => {
    for (const k of ['gitStatus', 'gitDag', 'codeSummary', 'codeModules']) expect(panelKinds.has(k)).toBe(true);
    expect(panelKinds.isPersistable('codeSummary')).toBe(true);
    expect(panelKinds.isPersistable('codeModules')).toBe(true);
    expect(panelKinds.titleOf('codeModules')).toBe('module map');
    expect(panelKinds.refillRequest('codeModules', { depth: 2 })).toEqual({ method: 'code:modules', params: { depth: 2 } });
  });

  it('a code kind gets a code client bound to (session, root)', () => {
    const client = panelKinds.createClient('codeSummary', { sessionManagerId: 'sm-1', repoPath: '/r' }) as unknown as { target: unknown; dispose(): void };
    expect(client.target).toEqual({ sessionManagerId: 'sm-1', root: '/r' });
    client.dispose();
  });

  it('refuses to replace a built-in, and a plugin kind unregisters cleanly', async () => {
    const base = { title: 't', owner: 'plug', createClient: () => ({}) as never, load: async () => ({ default: (() => null) as never }) };
    expect(() => panelKinds.register({ ...base, kind: 'gitStatus' })).toThrow();
    const def = { ...base, kind: 'plugKind', refill: () => ({ method: 'code:custom', params: {} }) };
    const off = panelKinds.register(def);
    expect(panelKinds.has('plugKind')).toBe(true);
    expect(panelKinds.isPersistable('plugKind')).toBe(true);
    expect(await panelKinds.loadComponent('plugKind')).toBeTypeOf('function');
    off();
    expect(panelKinds.has('plugKind')).toBe(false);
    expect(panelKinds.loadComponent('plugKind')).toBeNull();
  });

  it('normalize and args default to pass-through and none', () => {
    const off = panelKinds.register({ kind: 'bare', title: 'b', owner: 'p', createClient: () => ({}) as never, load: async () => ({ default: (() => null) as never }) });
    expect(panelKinds.normalize('bare', { a: 1 }, null)).toEqual({ a: 1 });
    expect(panelKinds.argsOf('bare', { a: 1 })).toBeNull();
    expect(panelKinds.isPersistable('bare')).toBe(false);
    off();
  });
});
