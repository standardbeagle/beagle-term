import { describe, it, expect, beforeEach } from 'vitest';
import { processActivity } from './process-activity.svelte';

describe('processActivity', () => {
  beforeEach(() => processActivity.reset());

  it('says nothing about a process the daemon has not reported', () => {
    expect(processActivity.get('p1')).toBeUndefined();
    expect(processActivity.get(undefined)).toBeUndefined();
  });

  it('keeps the latest state with its evidence', () => {
    processActivity.apply({ processId: 'p1', state: 'needs-input', evidence: 'Do you want to proceed?' });
    expect(processActivity.get('p1')).toMatchObject({ state: 'needs-input', evidence: 'Do you want to proceed?' });
    processActivity.apply({ processId: 'p1', state: 'working' });
    expect(processActivity.get('p1')?.state).toBe('working');
    expect(processActivity.get('p1')?.evidence).toBeUndefined();
  });

  it('treats a state it does not know as no information, not as idle', () => {
    processActivity.apply({ processId: 'p1', state: 'needs-input' });
    processActivity.apply({ processId: 'p1', state: 'unknown' });
    expect(processActivity.get('p1')).toBeUndefined();
  });

  it('forgets a process once the user has answered it', () => {
    processActivity.apply({ processId: 'p1', state: 'needs-input' });
    processActivity.answered('p1');
    expect(processActivity.get('p1')).toBeUndefined();
  });

  it('keeps what an unclassifiable program said about itself, under an honest unknown', () => {
    processActivity.apply({ processId: 'p1', state: 'unknown', status: 'compiling 3/10', progress: 30, progressState: 'normal' });
    expect(processActivity.get('p1')).toMatchObject({
      state: 'unknown',
      status: 'compiling 3/10',
      progress: 30,
      progressState: 'normal'
    });
    // ...and drops it again once it has nothing left to say.
    processActivity.apply({ processId: 'p1', state: 'unknown' });
    expect(processActivity.get('p1')).toBeUndefined();
  });

  it('records a notification once per arrival, newest wins, and identical ones stay distinct', () => {
    expect(processActivity.notification('p1')).toBeUndefined();
    processActivity.applyNotify({ processId: 'p1', title: 'Build', body: 'done' });
    const first = processActivity.notification('p1');
    expect(first).toMatchObject({ title: 'Build', body: 'done' });
    processActivity.applyNotify({ processId: 'p1', title: 'Build', body: 'done' });
    expect(processActivity.notification('p1')!.seq).toBeGreaterThan(first!.seq);
  });

  it('ignores an empty notification or one with no process', () => {
    processActivity.applyNotify({ processId: 'p1' });
    processActivity.applyNotify({ title: 'x', body: 'y' });
    expect(processActivity.notification('p1')).toBeUndefined();
  });

  it('keeps the notification when the user answers, and drops it when the process exits', () => {
    processActivity.apply({ processId: 'p1', state: 'needs-input' });
    processActivity.applyNotify({ processId: 'p1', title: 'Build', body: 'done' });
    processActivity.answered('p1');
    expect(processActivity.notification('p1')).toBeDefined();

    processActivity.exited('p1');
    expect(processActivity.notification('p1')).toBeUndefined();
    expect(processActivity.get('p1')).toBeUndefined();
  });

  it('tells subscribers every transition in order, including the forget', () => {
    const seen: Array<[string, string | undefined]> = [];
    const notes: string[] = [];
    const off = processActivity.subscribe({
      activity: (id, next) => seen.push([id, next?.state]),
      notify: (id, n) => notes.push(`${id}:${n.body}`)
    });
    processActivity.apply({ processId: 'p1', state: 'working' });
    processActivity.apply({ processId: 'p1', state: 'needs-input' });
    processActivity.answered('p1');
    processActivity.applyNotify({ processId: 'p1', body: 'done' });
    off();
    processActivity.apply({ processId: 'p1', state: 'idle' });

    expect(seen).toEqual([['p1', 'working'], ['p1', 'needs-input'], ['p1', undefined]]);
    expect(notes).toEqual(['p1:done']);
  });
});
