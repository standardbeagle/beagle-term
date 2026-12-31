import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { createProcessActivityStore, processActivity, readInferred } from './process-activity.svelte';
import { clearedAsks } from './cleared-asks.svelte';
import { terminalPlaces } from './terminal-places.svelte';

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

  it('keeps the daemon\'s inferred guess as display text, and drops one it cannot read', () => {
    processActivity.apply({
      processId: 'p1', state: 'idle', agent: 'codex',
      inferred: { state: 'needs-input', title: 'Asks to approve the deploy', at: 5, model: 'claude-haiku-5-5', inferred: true }
    });
    expect(processActivity.get('p1')?.inferred).toEqual({ state: 'needs-input', title: 'Asks to approve the deploy', at: 5, model: 'claude-haiku-5-5' });
    // The guess never changes the state: the daemon's verdict stands.
    expect(processActivity.get('p1')?.state).toBe('idle');
    // Gone from the next push (the program spoke for itself): gone here.
    processActivity.apply({ processId: 'p1', state: 'working', agent: 'codex' });
    expect(processActivity.get('p1')?.inferred).toBeUndefined();
    expect(readInferred({ state: 'busy', title: 'x' })).toBeUndefined();
    expect(readInferred({ state: 'idle', title: '  ' })).toBeUndefined();
    expect(readInferred('idle')).toBeUndefined();
  });

  it('knows a prompt by the daemon\'s own word, also under a question the window holds there', () => {
    processActivity.apply({ processId: 'p1', state: 'needs-input', evidence: 'Do you want to proceed?' });
    processActivity.apply({ processId: 'p2', state: 'working' });
    processActivity.hold('p1', 'Asking whether KEY may be used on this host', 'q1');
    processActivity.hold('p2', 'Asking whether KEY may be used on this host', 'q1');
    expect(processActivity.atPrompt()).toEqual(['p1']);
    processActivity.apply({ processId: 'p1', state: 'working' });
    expect(processActivity.atPrompt()).toEqual([]);
    expect(processActivity.get('p1')?.state).toBe('needs-input');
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

  it('keeps where a plain shell works, though its activity is forgotten, and a push keeps the listed branch', () => {
    // A plain shell: the daemon cannot classify it, so its activity is forgotten — its place is not.
    processActivity.apply({ processId: 'p1', state: 'unknown', name: 'pwsh', nameSource: 'command',
      project: { key: 'k', name: 'acme-web', branch: 'main' }, folder: null });
    expect(processActivity.get('p1')).toBeUndefined();
    expect(processActivity.placeOf('p1')).toEqual({ project: { key: 'k', name: 'acme-web', branch: 'main' }, folder: null });
    // A push names the project without a branch: the branch it was listed on stays.
    processActivity.apply({ processId: 'p1', state: 'working', name: 'pwsh', nameSource: 'command', project: { key: 'k', name: 'acme-web' } });
    expect(processActivity.placeOf('p1')?.project?.branch).toBe('main');
    // It moved to another repository: the push says so.
    processActivity.apply({ processId: 'p1', state: 'working', name: 'pwsh', nameSource: 'command', project: { key: 'k2', name: 'acme-api' } });
    expect(processActivity.placeOf('p1')?.project).toEqual({ key: 'k2', name: 'acme-api', branch: null });
    // A folder that is no project.
    processActivity.apply({ processId: 'p2', state: 'idle', name: 'bash', nameSource: 'command', project: null, folder: 'scratch/notes' });
    expect(processActivity.placeOf('p2')).toEqual({ project: null, folder: 'scratch/notes' });
  });

  it('places a PowerShell tab from its session\'s place, under the tab\'s own id, and leaves it on a delivery with none', () => {
    // A tab's runspace is no daemon process: no push or listing names it, so sm:complete / sm:connected carry `place`.
    terminalPlaces.noteShell('tab-1', { project: { key: 'k', name: 'acme-web', branch: 'main' }, folder: null });
    expect(processActivity.placeOf('tab-1')).toEqual({ project: { key: 'k', name: 'acme-web', branch: 'main' }, folder: null });
    // It cd'd out of the repository: the folder replaces the project.
    terminalPlaces.noteShell('tab-1', { project: null, folder: '~/notes' });
    expect(processActivity.placeOf('tab-1')).toEqual({ project: null, folder: '~/notes' });
    // An older daemon sends no place: what is held stays.
    terminalPlaces.noteShell('tab-1', undefined);
    expect(processActivity.placeOf('tab-1')?.folder).toBe('~/notes');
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
    processActivity.hold('p1', 'Asking whether KEY may be used on this host', 'q1');
    expect(processActivity.get('p1')).toMatchObject({ state: 'needs-input', evidence: 'Asking whether KEY may be used on this host' });
    expect(processActivity.statusCell('p1')?.state).toBe('needs-input');
    processActivity.apply({ processId: 'p1', state: 'idle' });
    processActivity.answered('p1');
    expect(processActivity.get('p1')?.state).toBe('needs-input');
    processActivity.apply({ processId: 'p1', state: 'idle' });
    processActivity.release('p1');
    expect(processActivity.get('p1')?.state).toBe('idle');
    expect(processActivity.heldIds()).toEqual([]);
    processActivity.hold('p2', 'x', 'q2');
    processActivity.release('p2');
    expect(processActivity.get('p2')).toBeUndefined();
    expect(processActivity.statusCell('p2')).toBeUndefined();
    off();
    expect(seen).toEqual(['working', 'needs-input', 'idle', 'needs-input', undefined]);
  });

  it('a cleared hold shows the daemon\'s word again: on every terminal it holds, also after a reload, for that question only', () => {
    clearedAsks.reset();
    const words = 'Asking whether KEY may be used on this host';
    const page = () => {
      const store = createProcessActivityStore();
      store.apply({ processId: 'p1', state: 'working' });
      store.hold('p1', words, 'q1');
      store.hold('p2', words, 'q1');
      return store;
    };
    const store = page();
    expect(store.clearHold('p1')).toBe(true);
    expect([store.get('p1')?.state, store.get('p2')]).toEqual(['working', undefined]);
    expect(store.clearHold('p1')).toBe(false);
    expect(page().get('p1')?.state).toBe('working');
    // Another question with the same words, with no gap between them.
    store.hold('p1', words, 'q3');
    expect(store.get('p1')?.state).toBe('needs-input');
    store.release('p1');
    expect(store.get('p1')?.state).toBe('working');
  });

  it('an ask the user put away reads as idle, whatever the daemon repeats; a new ask and other states are untouched', () => {
    const store = createProcessActivityStore();
    const report = (state: string, attention?: unknown) => {
      store.apply({ processId: 'p1', state, attention } as never);
      return store.get('p1')?.state;
    };
    expect(report('needs-input', { ask: 1, cleared: false, ignored: false })).toBe('needs-input');
    expect(report('needs-input', { ask: 1, cleared: true, ignored: false })).toBe('idle');
    expect(report('needs-input', { ask: 2, cleared: false, ignored: false })).toBe('needs-input');
    expect(report('needs-input', { ask: 2, cleared: false, ignored: true })).toBe('idle');
    expect(store.ignoredIds()).toEqual(['p1']);
    expect(report('working', { ask: null, cleared: false, ignored: true })).toBe('working');
    expect(report('needs-input')).toBe('needs-input');
    expect(store.ignoredIds()).toEqual([]);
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

  it('the status cell names the agent once the daemon finds one, though the state holds', () => {
    processActivity.apply({ processId: 'p1', state: 'unknown' });
    expect(processActivity.statusCell('p1')?.agent).toBeUndefined();
    processActivity.apply({ processId: 'p1', state: 'unknown', agent: 'claude' });
    expect(processActivity.statusCell('p1')?.agent).toBe('claude');
  });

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

  const HOUR = 3_600_000;
  const NOW = 10 * HOUR;

  it('a fresh page ages a state from the daemon\'s time, not from its own first sight of it', () => {
    vi.setSystemTime(NOW);
    processActivity.apply({ processId: 'p1', state: 'needs-input', stateSince: NOW - HOUR });
    const first = processActivity.statusCell('p1');
    expect(first).toEqual({ state: 'needs-input', since: NOW - HOUR });
    const telemetry = processActivity.telemetryCell('p1');
    expect(telemetry).not.toHaveProperty('stateSince');

    // The same time again wakes nobody.
    vi.setSystemTime(NOW + 1000);
    processActivity.apply({ processId: 'p1', state: 'needs-input', stateSince: NOW - HOUR });
    expect(processActivity.statusCell('p1')).toBe(first);

    // The daemon gives another time for the same state: only the state cell follows.
    processActivity.apply({ processId: 'p1', state: 'needs-input', stateSince: NOW - 1000 });
    expect(processActivity.statusCell('p1')).toEqual({ state: 'needs-input', since: NOW - 1000 });
    expect(processActivity.telemetryCell('p1')).toBe(telemetry);
  });

  it('a daemon that does not know the time leaves the one held for the same state, and a new state starts now', () => {
    vi.setSystemTime(NOW);
    processActivity.apply({ processId: 'p1', state: 'idle', stateSince: NOW - HOUR });
    vi.setSystemTime(NOW + 1000);
    for (const stateSince of [null, undefined, 0]) {
      processActivity.apply({ processId: 'p1', state: 'idle', stateSince });
      expect(processActivity.statusCell('p1')?.since).toBe(NOW - HOUR);
    }
    processActivity.apply({ processId: 'p1', state: 'working', stateSince: null });
    expect(processActivity.statusCell('p1')).toEqual({ state: 'working', since: NOW + 1000 });
    // It learns the time later.
    processActivity.apply({ processId: 'p1', state: 'working', stateSince: NOW + 500 });
    expect(processActivity.statusCell('p1')?.since).toBe(NOW + 500);
  });

  it('the window\'s own hold starts now, and its release shows the daemon\'s time again', () => {
    clearedAsks.reset();
    vi.setSystemTime(NOW);
    processActivity.apply({ processId: 'p1', state: 'idle', stateSince: NOW - HOUR });
    processActivity.hold('p1', 'Asking whether KEY may be used on this host', 'q1');
    expect(processActivity.statusCell('p1')).toEqual({ state: 'needs-input', since: NOW });
    vi.setSystemTime(NOW + 1000);
    // A push under the hold that does not know the time keeps the daemon's earlier one.
    processActivity.apply({ processId: 'p1', state: 'idle', stateSince: null });
    processActivity.release('p1');
    expect(processActivity.statusCell('p1')).toEqual({ state: 'idle', since: NOW - HOUR });
  });

  // `daemonSince`: what the daemon says of the state. Without one, the page's own first sight of it (NOW) is the age.
  for (const [daemon, daemonSince] of [['a daemon that says since when', NOW - HOUR], ['a daemon that does not', undefined]] as const) {
    describe(`a question the window raises on a terminal already waiting, under ${daemon}`, () => {
      const RAISED = NOW + HOUR;
      const own = daemonSince ?? NOW;
      const shown = () => [processActivity.statusCell('p1')?.state, processActivity.statusCell('p1')?.since];

      beforeEach(() => {
        clearedAsks.reset();
        vi.setSystemTime(NOW);
        processActivity.apply({ processId: 'p1', state: 'needs-input', stateSince: daemonSince });
        expect(shown()).toEqual(['needs-input', own]);
        vi.setSystemTime(RAISED);
        processActivity.hold('p1', 'May KEY be used on this host?', 'q1');
      });

      it('starts its own time, and the record says the same as the cell', () => {
        expect(shown()).toEqual(['needs-input', RAISED]);
        expect(processActivity.get('p1')?.stateSince).toBe(RAISED);
      });

      it('keeps its time when delivered again, also with other words, and over the daemon\'s pushes', () => {
        vi.setSystemTime(RAISED + 1000);
        processActivity.hold('p1', 'May KEY be used on this host?', 'q1');
        expect(shown()).toEqual(['needs-input', RAISED]);
        processActivity.hold('p1', 'May KEY and TOKEN be used on this host?', 'q1');
        processActivity.apply({ processId: 'p1', state: 'needs-input', stateSince: daemonSince });
        expect(shown()).toEqual(['needs-input', RAISED]);
        expect(processActivity.get('p1')).toMatchObject({ evidence: 'May KEY and TOKEN be used on this host?', stateSince: RAISED });
      });

      it('gives another question its own time, though the words are the same', () => {
        vi.setSystemTime(RAISED + 1000);
        processActivity.hold('p1', 'May KEY be used on this host?', 'q2');
        expect(shown()).toEqual(['needs-input', RAISED + 1000]);
        expect(processActivity.get('p1')?.stateSince).toBe(RAISED + 1000);
      });

      it('shows the terminal\'s own time again once released or cleared', () => {
        vi.setSystemTime(RAISED + 1000);
        processActivity.release('p1');
        expect(shown()).toEqual(['needs-input', own]);
        processActivity.hold('p1', 'May KEY be used on this host?', 'q2');
        expect(shown()).toEqual(['needs-input', RAISED + 1000]);
        processActivity.clearHold('p1');
        expect(shown()).toEqual(['needs-input', own]);
      });
    });
  }

  it('a state that began under the hold, with no time from the daemon, is as old as the push that brought it', () => {
    clearedAsks.reset();
    vi.setSystemTime(NOW);
    processActivity.apply({ processId: 'p1', state: 'needs-input' });
    processActivity.hold('p1', 'May KEY be used on this host?', 'q1');
    vi.setSystemTime(NOW + 1000);
    processActivity.apply({ processId: 'p1', state: 'working' });
    vi.setSystemTime(NOW + 2000);
    processActivity.release('p1');
    expect(processActivity.statusCell('p1')).toEqual({ state: 'working', since: NOW + 1000 });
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

  it("keeps a program's status records (OSC 7501), checked, and changes the telemetry cell only when they change", () => {
    const records = [
      { id: null, state: 'working', app: 'deploy', msg: 'Deploying', at: 1, source: 'osc7501' },
      { id: 'eu-west', state: 'blocked', kind: 'question', msg: 'Which\u202E region?', at: 2 },
      { id: 'a//b', state: 'done', at: 3 },
      { id: 'x', state: 'paused', at: 4 }
    ];
    processActivity.apply({ processId: 'p1', state: 'needs-input', programStatus: records });
    const kept = processActivity.get('p1')?.programStatus;
    expect(kept?.map((r) => r.id)).toEqual([null, 'eu-west']);
    expect(kept?.[1]).toMatchObject({ state: 'blocked', kind: 'question', msg: 'Which region?' });
    const cell = processActivity.telemetryCell('p1');
    processActivity.apply({ processId: 'p1', state: 'needs-input', programStatus: records });
    expect(processActivity.telemetryCell('p1')).toBe(cell);
    processActivity.apply({ processId: 'p1', state: 'working', programStatus: [{ id: null, state: 'working', at: 5 }] });
    expect(processActivity.telemetryCell('p1')?.programStatus).toHaveLength(1);
  });

  it('keeps status records under an honest unknown when the daemon could not classify the terminal', () => {
    processActivity.apply({ processId: 'p1', state: 'unknown', programStatus: [{ id: null, state: 'done', msg: 'Synced', at: 1 }] });
    expect(processActivity.get('p1')).toMatchObject({ state: 'unknown', programStatus: [{ state: 'done', msg: 'Synced' }] });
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
