import { describe, it, expect, vi, beforeEach } from 'vitest';

// The one shared driver for every working ring: the daemon's process:flow changes, its listing, and the facts that end a
// flow whatever was missed (an exit, a terminal no longer working). No timer anywhere.
const handlers = new Map<string, Set<(p: unknown) => void>>();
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

const { activityFlow } = await import('./activity-flow.svelte');

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

describe('activityFlow', () => {
  beforeEach(() => activityFlow.reset());

  it('says nothing flows until a daemon speaks, and then follows its changes', () => {
    expect(activityFlow.heard).toBe(false);
    expect(activityFlow.has('p1')).toBe(false);
    emit('process:flow', { flowing: ['p1', 'p2'], stopped: [] });
    expect(activityFlow.heard).toBe(true);
    expect(activityFlow.has('p1')).toBe(true);
    expect(activityFlow.has('p2')).toBe(true);
    emit('process:flow', { flowing: [], stopped: ['p1'] });
    expect(activityFlow.has('p1')).toBe(false);
    expect(activityFlow.has('p2')).toBe(true);
  });

  it('hears an empty first frame as a daemon that speaks of flow, with nothing flowing', () => {
    emit('process:flow', { flowing: [], stopped: [] });
    expect(activityFlow.heard).toBe(true);
    expect(activityFlow.has('p1')).toBe(false);
  });

  it('ignores what is not an id list', () => {
    emit('process:flow', { flowing: 'p1', stopped: [null, 7, ''] });
    expect(activityFlow.has('p1')).toBe(false);
    emit('process:flow', { flowing: ['x'.repeat(129), 'ok'] });
    expect(activityFlow.has('ok')).toBe(true);
    expect(activityFlow.has('x'.repeat(129))).toBe(false);
  });

  it('takes a listing row as the newest word, either way', () => {
    activityFlow.listed('p1', true);
    expect(activityFlow.has('p1')).toBe(true);
    activityFlow.listed('p1', undefined);
    expect(activityFlow.has('p1')).toBe(false);
  });

  it('ends a flow on exit, and on any activity that is not working (a missed stop cannot leave a ring turning)', () => {
    emit('process:flow', { flowing: ['p1', 'p2', 'p3'] });
    emit('process:exited', { processId: 'p1' });
    emit('process:activity', { processId: 'p2', state: 'idle' });
    emit('process:activity', { processId: 'p3', state: 'working' });
    expect(activityFlow.has('p1')).toBe(false);
    expect(activityFlow.has('p2')).toBe(false);
    expect(activityFlow.has('p3')).toBe(true);
    emit('process:activity', { processId: 'p3', state: 'unknown', gone: true });
    expect(activityFlow.has('p3')).toBe(false);
  });
});
