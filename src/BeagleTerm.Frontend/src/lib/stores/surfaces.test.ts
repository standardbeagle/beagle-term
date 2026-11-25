import { describe, it, expect, beforeEach } from 'vitest';
import { surfaces, parseSurface, MAX_SURFACES } from './surfaces.svelte';

const wire = (id: string, extra: Record<string, unknown> = {}) => ({
  id,
  ownerProcessId: 'p1',
  kind: 'markdown',
  placement: 'pinned',
  data: { markdown: 'hi' },
  actions: [{ id: 'approve', label: 'Approve', key: 'a', style: 'primary', effect: { type: 'event' } }],
  state: 'fresh',
  seq: 1,
  ...extra
});

describe('surfaces', () => {
  beforeEach(() => surfaces.reset());

  it('holds what a host posted, per process, stamped with the host', () => {
    surfaces.changed({ sessionId: 'sm1', surface: wire('note') });
    const [s] = surfaces.forProcess('p1');
    expect(s).toMatchObject({ id: 'note', sessionManagerId: 'sm1', placement: 'pinned' });
    expect(surfaces.forProcess('p2')).toEqual([]);
    expect(surfaces.forProcess('p1', 'panel')).toEqual([]);
  });

  it('never lets a late frame undo a newer one', () => {
    surfaces.changed({ sessionId: 'sm1', surface: wire('note', { seq: 5, title: 'new' }) });
    surfaces.changed({ sessionId: 'sm1', surface: wire('note', { seq: 3, title: 'old' }) });
    expect(surfaces.get('sm1', 'p1', 'note')?.title).toBe('new');
  });

  it('keeps two hosts apart even when their process ids match', () => {
    surfaces.changed({ sessionId: 'sm1', surface: wire('note') });
    surfaces.changed({ sessionId: 'sm2', surface: wire('note') });
    expect(surfaces.forProcess('p1')).toHaveLength(2);
    surfaces.removed({ sessionId: 'sm1', ownerProcessId: 'p1', id: 'note', reason: 'closed' });
    expect(surfaces.forProcess('p1').map((s) => s.sessionManagerId)).toEqual(['sm2']);
  });

  it('ignores a frame with no host, an unknown kind or no id', () => {
    surfaces.changed({ surface: wire('a') });
    surfaces.changed({ sessionId: 'sm1', surface: wire('b', { kind: 'script' }) });
    surfaces.changed({ sessionId: 'sm1', surface: { ...wire('c'), id: 7 } });
    expect(surfaces.all).toEqual([]);
  });

  it('is bounded', () => {
    for (let i = 0; i < MAX_SURFACES + 10; i++) surfaces.changed({ sessionId: 'sm1', surface: wire('s' + i) });
    expect(surfaces.all).toHaveLength(MAX_SURFACES);
  });
});

describe('parseSurface', () => {
  it('reads an unknown effect as an event and an unknown placement as a panel', () => {
    const s = parseSurface(wire('x', { placement: 'everywhere', actions: [{ id: 'a', label: 'A', effect: { type: 'run' } }] }), 'sm1');
    expect(s?.placement).toBe('panel');
    expect(s?.actions[0].effect.type).toBe('event');
  });

  it('drops actions that are not actions', () => {
    const s = parseSurface(wire('x', { actions: [null, { id: 'a' }, { id: 'b', label: 'B' }] }), 'sm1');
    expect(s?.actions.map((a) => a.id)).toEqual(['b']);
  });
});
