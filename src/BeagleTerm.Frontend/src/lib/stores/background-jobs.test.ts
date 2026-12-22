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

import { backgroundJobs } from './background-jobs.svelte';

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}
const listJobsCalls = () => mockSend.mock.calls.filter(([type]) => type === 'listJobs');
const job = (instanceId: string, sessionManagerId: string, state = 'Running') =>
  ({ id: 1, instanceId, name: instanceId, state, hasMoreData: false, command: 'x', sessionManagerId });

let stop: () => void;
beforeEach(() => {
  handlers.clear();
  mockSend.mockClear();
  backgroundJobs.reset();
  stop = backgroundJobs.start();
});
afterEach(() => stop());

describe('background jobs', () => {
  it('asks for nothing before a manager connects', () => {
    expect(listJobsCalls()).toEqual([]);
  });

  it("lists a manager's jobs when it connects, and only that manager's", () => {
    deliver('sm:connected', { sessionManagerId: 'sm-1' });
    deliver('sm:connected', { sessionManagerId: 'sm-2' });
    expect(listJobsCalls()).toEqual([
      ['listJobs', { sessionManagerId: 'sm-1' }],
      ['listJobs', { sessionManagerId: 'sm-2' }]
    ]);
  });

  it("replaces one manager's jobs without touching another's", () => {
    deliver('job:list', { sessionManagerId: 'sm-1', jobs: [job('a', 'sm-1')] });
    deliver('job:list', { sessionManagerId: 'sm-2', jobs: [job('b', 'sm-2'), job('c', 'sm-2')] });
    deliver('job:list', { sessionManagerId: 'sm-2', jobs: [job('c', 'sm-2', 'Completed')] });
    expect(backgroundJobs.jobs.map((j) => [j.instanceId, j.state])).toEqual([['a', 'Running'], ['c', 'Completed']]);
  });

  it('seen is kept with the job by its manager, and shown at once', () => {
    deliver('job:list', { sessionManagerId: 'sm-1', jobs: [job('a', 'sm-1', 'Failed'), job('b', 'sm-1', 'Failed')] });
    backgroundJobs.markSeen('a');
    expect(mockSend).toHaveBeenCalledWith('job:markSeen', { instanceId: 'a', sessionManagerId: 'sm-1' });
    expect(backgroundJobs.jobs.map((j) => !!j.seen)).toEqual([true, false]);
    // Another window saw the other one.
    deliver('job:seen', { instanceId: 'b' });
    expect(backgroundJobs.jobs.map((j) => !!j.seen)).toEqual([true, true]);
  });

  it('two holders subscribe once, and the first to leave does not silence the other', () => {
    const second = backgroundJobs.start();
    second();
    deliver('job:list', { sessionManagerId: 'sm-1', jobs: [job('a', 'sm-1')] });
    expect(backgroundJobs.jobs).toHaveLength(1);
  });
});
