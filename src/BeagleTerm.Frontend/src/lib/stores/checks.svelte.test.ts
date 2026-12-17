import { describe, it, expect, vi, beforeEach } from 'vitest';

const { handlers } = vi.hoisted(() => ({ handlers: new Map<string, (p: unknown) => void>() }));
vi.mock('./messages', () => ({
  send: vi.fn(),
  on: (type: string, h: (p: unknown) => void) => { handlers.set(type, h); return () => handlers.delete(type); },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
const tryRequest = vi.fn();
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => tryRequest(...a) }));
const attention = vi.fn();
vi.mock('./attention.svelte', () => ({ attentionStore: { request: (...a: unknown[]) => attention(...a) } }));
vi.mock('./session-manager-gone', () => ({ onSessionManagerGone: () => () => {} }));

import { checksStore } from './checks.svelte';

function wire(over: Record<string, unknown> = {}) {
  return {
    id: 'c1', kind: 'build', tool: 'dotnet', state: 'running', startedAt: '2026-12-01T10:00:00Z',
    repoRoot: '/repo', cwd: '/repo', processId: 'p1', sessionManagerId: 'sm-d',
    counts: { errors: 0, warnings: 0, passed: 0, failed: 0, skipped: 0 }, diagnostics: [], failedTests: [], ...over
  };
}

beforeEach(() => {
  checksStore.stop();
  checksStore.start();
  checksStore.reset();
  attention.mockReset();
  tryRequest.mockReset();
  checksStore.setDesktopResolver({ desktopFor: () => ({ desktopId: 'd1', desktopName: 'Work' }) });
});

describe('checks store', () => {
  it('mirrors check:changed, keyed by run, under the host it first came by', () => {
    handlers.get('check:changed')!({ sessionManagerId: 'sm-a', phase: 'started', run: wire() });
    handlers.get('check:changed')!({ sessionManagerId: 'sm-b', phase: 'updated', run: wire({ counts: { errors: 1 } }) });
    expect(checksStore.all).toHaveLength(1);
    expect(checksStore.get('c1')?.hostSessionManagerId).toBe('sm-a');
    expect(checksStore.get('c1')?.counts.errors).toBe(1);
    expect(checksStore.forRepo('sm-a', '/repo/')).toHaveLength(1);
    expect(checksStore.forRepo('sm-a', '/other')).toHaveLength(0);
  });

  it('a run that ends failed raises attention once; a pass or a recovered failure does not', () => {
    const changed = handlers.get('check:changed')!;
    changed({ sessionManagerId: 'sm-a', run: wire() });
    changed({ sessionManagerId: 'sm-a', run: wire({ state: 'failed', counts: { errors: 2 } }) });
    changed({ sessionManagerId: 'sm-a', run: wire({ state: 'failed', counts: { errors: 2 } }) });
    expect(attention).toHaveBeenCalledTimes(1);
    expect(attention.mock.calls[0][0]).toBe('d1');
    expect(attention.mock.calls[0][2]).toContain('Build failed (dotnet)');
    expect(attention.mock.calls[0][3]).toMatchObject({ durable: false, kind: 'finished', desktopName: 'Work' });

    changed({ sessionManagerId: 'sm-a', run: wire({ id: 'c2', state: 'passed' }) });
    changed({ sessionManagerId: 'sm-a', run: wire({ id: 'c3', state: 'failed', recovered: true }) });
    expect(attention).toHaveBeenCalledTimes(1);
  });

  it('lists a host on connect and replaces only that host', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: { runs: [wire({ id: 'x', state: 'passed' })] } });
    handlers.get('check:changed')!({ sessionManagerId: 'sm-other', run: wire({ id: 'keep' }) });
    await checksStore.refresh('sm-a');
    expect(tryRequest).toHaveBeenCalledWith('check:list', { sessionManagerId: 'sm-a' });
    expect(checksStore.get('x')?.hostSessionManagerId).toBe('sm-a');
    expect(checksStore.get('keep')).toBeDefined();
  });

  it('an older daemon without checks is simply empty', async () => {
    tryRequest.mockResolvedValue({ ok: false, error: new Error('unsupported') });
    await checksStore.refresh('sm-a');
    expect(checksStore.all).toHaveLength(0);
  });

  it('finds the run behind a block after its terminal exited', () => {
    handlers.get('check:changed')!({ sessionManagerId: 'sm-a', run: wire({ state: 'passed' }) });
    expect(checksStore.forBlock('exec-1', 'p1')?.id).toBe('c1');
    expect(checksStore.forBlock('exec-1', undefined)?.id).toBe('c1');
    expect(checksStore.forBlock('exec-2', undefined)).toBeUndefined();
  });

  it('summarises a tab by its session manager or the processes it shows', () => {
    const changed = handlers.get('check:changed')!;
    changed({ sessionManagerId: 'sm-a', run: wire({ state: 'passed' }) });
    changed({ sessionManagerId: 'sm-a', run: wire({ id: 't', kind: 'test', tool: 'vitest', processId: 'p9', sessionManagerId: 'other',
      state: 'failed', counts: { failed: 2 } }) });
    expect(checksStore.summaryFor(['sm-d'])).toBe('build ✓');
    expect(checksStore.summaryFor(['sm-d'], ['p9'])).toBe('build ✓ · test 2 failed');
    expect(checksStore.summaryFor([])).toBe('');
  });
});
