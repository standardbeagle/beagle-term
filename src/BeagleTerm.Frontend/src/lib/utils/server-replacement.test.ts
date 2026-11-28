import { describe, it, expect } from 'vitest';
import {
  headerReplaceModel, onOlderServerAgain, onReplaceReply, onReplaceState, onReplaceTimeout, startReplace,
  type ReplaceItem
} from './server-replacement';

const item = (key: string, over: Partial<ReplaceItem> = {}) => ({ ...startReplace(key, 0), label: key, ...over });

describe('a replace, as its host reports it', () => {
  it('lands only after the host was seen down: the old connection is still connected until then', () => {
    let i = startReplace('k', 0);
    i = onReplaceState(i, 'connected');
    expect(i.phase).toBe('sent');
    i = onReplaceState(i, 'reconnecting');
    expect(i).toMatchObject({ phase: 'running', seenDown: true });
    i = onReplaceState(i, 'connected');
    expect(i.phase).toBe('done');
  });

  it('fails on a failed reconnect, an older server again, a refused request or no answer', () => {
    expect(onReplaceState(startReplace('k', 0), 'failed', 'auth').error).toBe('auth');
    expect(onOlderServerAgain(startReplace('k', 0), 'no room to stage').phase).toBe('failed');
    expect(onOlderServerAgain({ ...startReplace('k', 0), phase: 'done' }, null).error).toBe('It kept its older server.');
    expect(onReplaceReply(startReplace('k', 0), { ok: false, error: 'timeout' })?.phase).toBe('failed');
    expect(onReplaceTimeout(startReplace('k', 0)).phase).toBe('failed');
  });

  it('drops a replace the backend says had nothing to replace', () => {
    expect(onReplaceReply(startReplace('k', 0), { ok: true, started: false })).toBeNull();
    const started = startReplace('k', 0);
    expect(onReplaceReply(started, { ok: true, started: true })).toBe(started);
  });

  it('a settled item ignores later states', () => {
    const done: ReplaceItem = { ...startReplace('k', 0), phase: 'done' };
    expect(onReplaceState(done, 'failed')).toBe(done);
    expect(onReplaceTimeout(done)).toBe(done);
  });
});

describe('the header line', () => {
  const older = (...keys: string[]) => keys.map((key) => ({ key, label: key }));

  it('is absent when nothing is older, replacing or failed', () => {
    expect(headerReplaceModel([], [])).toBeNull();
    expect(headerReplaceModel([], [item('a', { phase: 'done' })])).toBeNull();
  });

  it('offers "Replace server" for one host and "Replace all (N)" for several, explaining the restart', () => {
    const one = headerReplaceModel(older('buildhost2'), [])!;
    expect(one.primary).toMatchObject({ kind: 'offer', label: 'Replace server', keys: ['buildhost2'] });
    expect(one.primary.title).toContain('Restarts the session server on buildhost2');
    const many = headerReplaceModel(older('a', 'b', 'c'), [])!;
    expect(many.primary).toMatchObject({ label: 'Replace all (3)', keys: ['a', 'b', 'c'] });
    expect(many.primary.title).toMatch(/^a, b and c are running an older session server/);
  });

  it('shows progress while replaces run, counting settled ones', () => {
    const m = headerReplaceModel([], [
      item('a', { phase: 'done' }), item('b', { phase: 'running' }), item('c'),
      item('d', { phase: 'failed', error: 'x' }), item('e', { phase: 'running' })
    ])!;
    expect(m.primary).toMatchObject({ kind: 'progress', label: 'Replacing 2/5…', keys: [] });
    expect(m.progress).toEqual({ settled: 2, total: 5 });
    expect(m.failed).toEqual([{ key: 'd', label: 'd', error: 'x' }]);
    expect(headerReplaceModel([], [item('a')])!.primary.label).toBe('Replacing server…');
  });

  it('keeps failures visible with a retry once nothing else is left', () => {
    const m = headerReplaceModel(older('a'), [item('a', { phase: 'failed', error: 'kept' })])!;
    // A host that failed and came back older is listed as the failure, not offered twice.
    expect(m.offer).toEqual([]);
    expect(m.primary).toMatchObject({ kind: 'retry', label: 'Retry replace', keys: ['a'] });
  });

  it('offers what is still older beside a failure', () => {
    const m = headerReplaceModel(older('a', 'b'), [item('a', { phase: 'failed' })])!;
    expect(m.primary).toMatchObject({ kind: 'offer', keys: ['b'] });
    expect(m.failed.map((f) => f.key)).toEqual(['a']);
  });
});
