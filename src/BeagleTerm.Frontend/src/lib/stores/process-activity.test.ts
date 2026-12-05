import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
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

  it('keeps the daemon\'s background phase, and its other-task count, only on a working state', () => {
    processActivity.apply({
      processId: 'p1', state: 'working', phase: 'background', evidence: 'waiting on 2 subagents',
      background: { agents: 2, shells: 0, monitors: 0, other: 3 }
    });
    expect(processActivity.get('p1')).toMatchObject({ state: 'working', phase: 'background' });
    expect(processActivity.telemetryCell('p1')?.phase).toBe('background');
    expect(processActivity.telemetryCell('p1')?.background).toEqual({ agents: 2, shells: 0, monitors: 0, other: 3 });

    // The agent woke: a live turn has no phase, and the telemetry cell changes with it.
    processActivity.apply({ processId: 'p1', state: 'working' });
    expect(processActivity.telemetryCell('p1')?.phase).toBeUndefined();

    // A phase on any other state is not one this build reads.
    processActivity.apply({ processId: 'p1', state: 'idle', phase: 'background' });
    expect(processActivity.get('p1')?.phase).toBeUndefined();
  });

  it('treats a state it does not know as no information, not as idle', () => {
    processActivity.apply({ processId: 'p1', state: 'needs-input' });
    processActivity.apply({ processId: 'p1', state: 'unknown' });
    expect(processActivity.get('p1')).toBeUndefined();
  });

  it('a GUI hold outranks the daemon, survives typing, and releases to the daemon\'s latest word', () => {
    const seen: (string | undefined)[] = [];
    const off = processActivity.subscribe({ activity: (_id, next) => seen.push(next?.state) });
    processActivity.apply({ processId: 'p1', state: 'working' });
    processActivity.hold('p1', 'Asking whether KEY may be used on this host');
    expect(processActivity.get('p1')).toMatchObject({ state: 'needs-input', evidence: 'Asking whether KEY may be used on this host' });
    expect(processActivity.statusCell('p1')?.state).toBe('needs-input');
    processActivity.apply({ processId: 'p1', state: 'idle' });
    processActivity.answered('p1');
    expect(processActivity.get('p1')?.state).toBe('needs-input');
    processActivity.apply({ processId: 'p1', state: 'idle' });
    processActivity.release('p1');
    expect(processActivity.get('p1')?.state).toBe('idle');
    expect(processActivity.heldIds()).toEqual([]);
    processActivity.hold('p2', 'x');
    processActivity.release('p2');
    expect(processActivity.get('p2')).toBeUndefined();
    expect(processActivity.statusCell('p2')).toBeUndefined();
    off();
    expect(seen).toEqual(['working', 'needs-input', 'idle', 'needs-input', undefined]);
  });

  it('keeps the agent the daemon named, even under an unknown state, and drops an empty one', () => {
    processActivity.apply({ processId: 'p1', state: 'working', agent: 'claude' });
    expect(processActivity.get('p1')?.agent).toBe('claude');
    processActivity.apply({ processId: 'p2', state: 'unknown', agent: 'codex' });
    expect(processActivity.get('p2')).toMatchObject({ state: 'unknown', agent: 'codex' });
    processActivity.apply({ processId: 'p1', state: 'working', agent: '' });
    expect(processActivity.get('p1')?.agent).toBeUndefined();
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

describe('processActivity cells', () => {
  beforeEach(() => {
    processActivity.reset();
    vi.useFakeTimers();
  });
  afterEach(() => vi.useRealTimers());

  it('the status cell keeps its since while the state holds, and restarts it on a change', () => {
    vi.setSystemTime(1000);
    processActivity.apply({ processId: 'p1', state: 'working', status: 'a' });
    const first = processActivity.statusCell('p1');
    expect(first).toEqual({ state: 'working', since: 1000 });

    vi.setSystemTime(2000);
    processActivity.apply({ processId: 'p1', state: 'working', status: 'b' });
    // Same state: the very same cell, so nothing reading the status wakes for a telemetry tick.
    expect(processActivity.statusCell('p1')).toBe(first);

    vi.setSystemTime(3000);
    processActivity.apply({ processId: 'p1', state: 'needs-input' });
    expect(processActivity.statusCell('p1')).toEqual({ state: 'needs-input', since: 3000 });
  });

  it('the telemetry cell is replaced only when what it holds changes', () => {
    processActivity.apply({ processId: 'p1', state: 'working', status: 'compiling', progress: 10 });
    const first = processActivity.telemetryCell('p1');
    expect(first).toMatchObject({ status: 'compiling', progress: 10 });

    processActivity.apply({ processId: 'p1', state: 'needs-input', status: 'compiling', progress: 10 });
    expect(processActivity.telemetryCell('p1')).toBe(first);

    processActivity.apply({ processId: 'p1', state: 'needs-input', status: 'compiling', progress: 20 });
    expect(processActivity.telemetryCell('p1')).not.toBe(first);
    expect(processActivity.telemetryCell('p1')?.progress).toBe(20);
  });

  it('carries the daemon\'s user variables, re-sanitized, and replaces telemetry only when they change', () => {
    processActivity.apply({ processId: 'p1', state: 'unknown', userVars: { git_branch: 'main', 'bad name': 'x', host: 'a\u202Eb' } });
    // A plain shell with only user variables is still kept, under an honest unknown.
    expect(processActivity.get('p1')).toMatchObject({ state: 'unknown', userVars: { git_branch: 'main', host: 'ab' } });
    const first = processActivity.telemetryCell('p1');

    processActivity.apply({ processId: 'p1', state: 'unknown', userVars: { git_branch: 'main', host: 'ab' } });
    expect(processActivity.telemetryCell('p1')).toBe(first);

    processActivity.apply({ processId: 'p1', state: 'unknown', userVars: { git_branch: 'dev', host: 'ab' } });
    expect(processActivity.telemetryCell('p1')?.userVars).toEqual({ git_branch: 'dev', host: 'ab' });
  });

  it('both cells go when the process exits', () => {
    processActivity.apply({ processId: 'p1', state: 'working', status: 'x' });
    processActivity.exited('p1');
    expect(processActivity.statusCell('p1')).toBeUndefined();
    expect(processActivity.telemetryCell('p1')).toBeUndefined();
    expect(processActivity.statusCell(undefined)).toBeUndefined();
  });

  it('keeps a program\'s badges, even on a state it cannot classify, and changes the telemetry cell only when they change', () => {
    processActivity.apply({ processId: 'p1', state: 'unknown', badges: [{ key: 'proxy', value: ':3000', action: 'open' }] });
    expect(processActivity.get('p1')).toMatchObject({ state: 'unknown', badges: [{ key: 'proxy', value: ':3000', action: 'open' }] });
    const cell = processActivity.telemetryCell('p1');
    processActivity.apply({ processId: 'p1', state: 'unknown', badges: [{ key: 'proxy', value: ':3000', action: 'open' }] });
    expect(processActivity.telemetryCell('p1')).toBe(cell);
    processActivity.apply({ processId: 'p1', state: 'unknown', badges: [{ key: 'proxy', value: ':3001', action: 'open' }] });
    expect(processActivity.telemetryCell('p1')?.badges?.[0].value).toBe(':3001');
  });

  it('a badge is not attention: it never makes a process needs-input', () => {
    processActivity.apply({ processId: 'p1', state: 'working', badges: [{ key: 'errors', value: '2' }] });
    expect(processActivity.statusCell('p1')?.state).toBe('working');
  });

  it('forgets badges with the process', () => {
    processActivity.apply({ processId: 'p1', state: 'idle', badges: [{ key: 'errors', value: '2' }] });
    processActivity.exited('p1');
    expect(processActivity.get('p1')).toBeUndefined();
    expect(processActivity.telemetryCell('p1')).toBeUndefined();
  });
});
