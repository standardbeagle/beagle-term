import { describe, expect, it } from 'vitest';
import { createEarlyExecutionEvents } from './early-execution-events';

describe('early execution events', () => {
  it('replays what arrived before the execution was named, in order', () => {
    const early = createEarlyExecutionEvents();
    const seen: string[] = [];
    early.hold('exec-1', () => seen.push('object'));
    early.hold('exec-1', () => seen.push('complete'));
    expect(seen).toEqual([]);

    early.release('exec-1');
    expect(seen).toEqual(['object', 'complete']);
    expect(early.pending).toBe(0);
  });

  it('releases only the named execution', () => {
    const early = createEarlyExecutionEvents();
    const seen: string[] = [];
    early.hold('exec-1', () => seen.push('one'));
    early.hold('exec-2', () => seen.push('two'));

    early.release('exec-2');
    expect(seen).toEqual(['two']);
    expect(early.pending).toBe(1);
  });

  it('releasing an execution nothing was held for does nothing', () => {
    const early = createEarlyExecutionEvents();
    expect(() => early.release('never-seen')).not.toThrow();
  });

  it('never keys on a blank execution id', () => {
    const early = createEarlyExecutionEvents();
    early.hold('', () => { throw new Error('must not be held'); });
    early.hold(undefined, () => { throw new Error('must not be held'); });
    early.hold(null, () => { throw new Error('must not be held'); });
    expect(early.pending).toBe(0);
    early.release('');
  });

  it('forgets an execution nobody names — another window\'s — and stops holding for it', () => {
    let clock = 0;
    const early = createEarlyExecutionEvents({ now: () => clock, maxAgeMs: 1000 });
    const seen: string[] = [];
    early.hold('theirs', () => seen.push('early'));

    clock = 1500;
    early.hold('ours', () => seen.push('ours'));   // any hold prunes
    expect(early.pending).toBe(1);

    early.hold('theirs', () => seen.push('late'));
    expect(early.pending).toBe(1);

    early.release('theirs');
    expect(seen).toEqual([]);
  });

  it('holds a bounded number of executions, dropping the oldest', () => {
    const early = createEarlyExecutionEvents({ maxIds: 2 });
    const seen: string[] = [];
    early.hold('a', () => seen.push('a'));
    early.hold('b', () => seen.push('b'));
    early.hold('c', () => seen.push('c'));
    expect(early.pending).toBe(2);

    early.release('a');
    early.release('b');
    early.release('c');
    expect(seen).toEqual(['b', 'c']);
  });

  it('holds a bounded number of frames per execution', () => {
    const early = createEarlyExecutionEvents({ maxPerId: 2 });
    let count = 0;
    for (let i = 0; i < 5; i++) early.hold('exec', () => { count++; });
    early.release('exec');
    expect(count).toBe(2);
  });

  it('drops what was held for a disowned execution, and what arrives for it afterwards', () => {
    const early = createEarlyExecutionEvents();
    let count = 0;
    early.hold('dismissed', () => { count++; });
    early.disown('dismissed');
    expect(early.pending).toBe(0);

    early.hold('dismissed', () => { count++; });
    early.release('dismissed');
    expect(count).toBe(0);
    expect(early.pending).toBe(0);
  });
});
