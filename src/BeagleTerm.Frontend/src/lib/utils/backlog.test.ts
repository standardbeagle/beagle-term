import { describe, it, expect } from 'vitest';
import {
  backlogActivityState,
  backlogDetail,
  backlogAsk,
  backlogStateWord,
  canRetry,
  closeText,
  compareBacklog,
  displayOrder,
  hasTerminal,
  isEnded,
  moveTarget,
  worktreeText,
  orderBacklog,
  parseBacklogHostState,
  parseBacklogItem,
  leaseText,
  parseBacklogSource,
  parseBacklogSourceKinds,
  safeLink,
  sourceBadge,
  type BacklogItem
} from './backlog';
import { dayTime } from './formats.svelte';

function item(id: string, over: Partial<BacklogItem> = {}): BacklogItem {
  return parseBacklogItem({
    id, project: 'origin:github.com/acme/app', projectName: 'app', agent: 'claude', prompt: `do ${id}`,
    title: `Item ${id}`, priority: 'normal', rank: 1024, state: 'queued', attempts: 0,
    createdAt: '2026-12-08T10:00:00Z', ...over
  })!;
}

describe('parseBacklogItem', () => {
  it('keeps the wire fields and refuses a record without id or project', () => {
    const i = parseBacklogItem({ id: 'bl_1', project: 'repo:/w/x', prompt: 'Fix it\nplease', state: 'running', activity: 'needs-input', processId: 'p1', attempts: 2 });
    expect(i).toMatchObject({ id: 'bl_1', project: 'repo:/w/x', projectName: 'repo:/w/x', title: 'Fix it', state: 'running', activity: 'needs-input', processId: 'p1', attempts: 2, priority: 'normal' });
    expect(i!.settlesBranches).toBe(false);
    expect(item('all', { settlesBranches: true }).settlesBranches).toBe(true);
    expect(parseBacklogItem({ project: 'x' })).toBeNull();
    expect(parseBacklogItem({ id: 'x' })).toBeNull();
    expect(parseBacklogItem(null)).toBeNull();
  });

  it('reads an unknown state, priority or activity as the safe default', () => {
    const i = parseBacklogItem({ id: 'a', project: 'p', state: 'exploded', priority: 'whenever', activity: 'dancing' })!;
    expect(i.state).toBe('queued');
    expect(i.priority).toBe('normal');
    expect(i.activity).toBeNull();
  });
});

describe('what an agent is started on', () => {
  it('reads the model, the effort and the word on permissions of an item, and leaves open what is not said', () => {
    expect(parseBacklogItem({ id: 'a', project: 'p', agent: 'agy', model: 'gemini-helium-high', effort: null, permissions: { skipped: true, text: 'not asked' } }))
      .toMatchObject({ agent: 'agy', model: 'gemini-helium-high', effort: null, permissionsText: 'not asked' });
    expect(parseBacklogItem({ id: 'a', project: 'p' })).toMatchObject({ agent: null, unassignedHost: false, model: null, effort: null, permissionsText: null });
  });

  it('reads a source\'s rules in their order, and passes over one without a tag', () => {
    const s = parseBacklogSource({
      id: 's', kind: 'worktrack', project: 'p', agent: 'claude', model: 'opus', effort: 'high', skipPermissions: true,
      rules: [{ tag: 'neon', agent: 'agy', model: 'gemini-4-neon-high' }, { agent: 'agy' }, { tag: 'quick', agent: 'claude', effort: 'low' }]
    })!;
    expect(s).toMatchObject({ agent: 'claude', model: 'opus', effort: 'high', skipPermissions: true });
    expect(s.rules).toEqual([{ tag: 'neon', agent: 'agy', model: 'gemini-4-neon-high', effort: null }, { tag: 'quick', agent: 'claude', model: null, effort: 'low' }]);
    expect(parseBacklogSource({ id: 's', kind: 'worktrack', project: 'p' })).toMatchObject({ rules: [], skipPermissions: false });
  });

  it('keeps what a host said its agents take when a push leaves it out, and has nothing of a host that never said', () => {
    const first = parseBacklogHostState({ agents: [{ agent: 'agy', models: ['m', 3], efforts: ['low'], effortInModel: true }, {}] });
    expect(first.agents).toEqual([{ agent: 'agy', models: ['m'], efforts: ['low'], effortInModel: true }]);
    expect(parseBacklogHostState({ running: 1 }, first).agents).toBe(first.agents);
    expect(parseBacklogHostState({}).agents).toBeUndefined();
  });
});

describe('worktrees', () => {
  it('names the worktree a concurrent item works in, then what became of it', () => {
    expect(worktreeText(item('a', { state: 'running' }))).toBeNull();
    const wt = { path: '/w/app-bl-1', branch: 'bl/1', state: 'active' };
    const running = item('b', { state: 'running', worktree: wt, ranIn: '/w/app-bl-1' });
    expect(running.worktree).toEqual(wt);
    expect(running.ranIn).toBe('/w/app-bl-1');
    expect(worktreeText(running)).toBe('worktree bl/1');
    expect(worktreeText(item('c', { state: 'finished', worktree: { ...wt, state: 'kept: 2 unpushed commits' } }))).toBe('worktree kept: 2 unpushed commits');
    expect(worktreeText(item('d', { state: 'finished', worktree: { ...wt, state: 'removed' } }))).toBe('worktree removed');
    const again = item('f', { state: 'running', worktree: { ...wt, branch: 'bl/1-2' }, keptWorktrees: [{ ...wt, state: 'kept: uncommitted changes' }] });
    expect(worktreeText(again)).toBe('worktree bl/1-2; kept from earlier starts: bl/1');
    expect(worktreeText({ ...again, worktree: null })).toBe('kept from earlier starts: bl/1');
    expect(parseBacklogItem({ id: 'e', project: 'p', worktree: { path: '/x' } })!.worktree).toBeNull();
  });

  it('counts finished and failed items as ended', () => {
    expect(['queued', 'starting', 'running', 'finished', 'failed'].map((s) => isEnded(item('x', { state: s as BacklogItem['state'] }))))
      .toEqual([false, false, false, true, true]);
  });
});

describe('parseBacklogHostState', () => {
  it('reads paused, counts and capacity, and keeps what a partial push leaves out', () => {
    const first = parseBacklogHostState({ paused: { global: true, projects: ['a', 3] }, maxRunning: 3, running: 1, capacity: { provider: 'p', state: 'ok', text: '4 cores free' } });
    expect(first).toEqual({ paused: { global: true, projects: ['a'] }, maxRunning: 3, running: 1, finishedWaiting: 0, capacity: { provider: 'p', state: 'ok', text: '4 cores free' } });
    const next = parseBacklogHostState({ running: 2 }, first);
    expect(next).toEqual({ ...first, running: 2 });
    const open = parseBacklogHostState({ limitSet: false, maxRunning: 16 }, first);
    expect([open.limitOpen, parseBacklogHostState({ running: 2 }, open).limitOpen, parseBacklogHostState({ limitSet: true }, open).limitOpen]).toEqual([true, true, undefined]);
  });
});

describe('ordering', () => {
  it('orders urgent > high > normal > low, then rank ascending', () => {
    const items = [
      item('low', { priority: 'low', rank: 1 }),
      item('n2', { rank: 2048 }),
      item('urgent', { priority: 'urgent', rank: 9999 }),
      item('n1', { rank: 1024 }),
      item('high', { priority: 'high', rank: 5 })
    ];
    expect(orderBacklog(items).map((i) => i.id)).toEqual(['urgent', 'high', 'n1', 'n2', 'low']);
  });

  it('breaks a rank tie by age, then id', () => {
    const a = item('b', { createdAt: '2026-12-08T09:00:00Z' });
    const b = item('a', { createdAt: '2026-12-08T10:00:00Z' });
    expect(compareBacklog(a, b)).toBeLessThan(0);
    expect(compareBacklog(item('a'), item('b'))).toBeLessThan(0);
  });

  it('shows live work first, then the queue, then failed, then finished', () => {
    const items = [
      item('done', { state: 'finished', priority: 'urgent' }),
      item('q', { state: 'queued' }),
      item('bad', { state: 'failed' }),
      item('run', { state: 'running', priority: 'low' }),
      item('st', { state: 'starting' })
    ];
    expect(displayOrder(items).map((i) => i.id)).toEqual(['st', 'run', 'q', 'bad', 'done']);
  });
});

describe('moveTarget', () => {
  const items = [item('a', { rank: 1 }), item('b', { rank: 2 }), item('c', { rank: 3 }), item('r', { state: 'running', rank: 0 })];

  it('up goes above the queued item before it; the first cannot go up', () => {
    expect(moveTarget(items, 'b', 'up')).toEqual({ beforeId: 'a' });
    expect(moveTarget(items, 'a', 'up')).toBeNull();
  });

  it('down goes above the one two below it, or to the bottom; the last cannot go down', () => {
    expect(moveTarget(items, 'a', 'down')).toEqual({ beforeId: 'c' });
    expect(moveTarget(items, 'b', 'down')).toEqual({ position: 'bottom' });
    expect(moveTarget(items, 'c', 'down')).toBeNull();
  });

  it('never moves a started item, and never past one', () => {
    expect(moveTarget(items, 'r', 'up')).toBeNull();
    expect(moveTarget(items, 'r', 'down')).toBeNull();
  });
});

describe('state in the shared vocabulary', () => {
  it('maps each state to an activity state (queued has none)', () => {
    expect(backlogActivityState({ state: 'queued', activity: null })).toBeNull();
    expect(backlogActivityState({ state: 'starting', activity: null })).toBe('working');
    expect(backlogActivityState({ state: 'running', activity: 'working' })).toBe('working');
    expect(backlogActivityState({ state: 'running', activity: 'needs-input' })).toBe('needs-input');
    expect(backlogActivityState({ state: 'running', activity: 'ready' })).toBe('ready');
    expect(backlogActivityState({ state: 'running', activity: null })).toBe('ready');
    expect(backlogActivityState({ state: 'failed', activity: null })).toBe('disconnected');
    expect(backlogActivityState({ state: 'finished', activity: null })).toBe('ready');
  });

});

describe('labels', () => {
  it('says the state word, and why', () => {
    expect(backlogStateWord({ state: 'running', activity: 'needs-input' })).toBe('needs you');
    expect(backlogStateWord({ state: 'running', activity: 'ready' })).toBe('idle');
    expect(backlogDetail(item('q', { waitingFor: 'capacity', waitingText: 'Waiting for 2 free cores' }))).toBe('Waiting for 2 free cores');
    expect(backlogDetail(item('q', { reason: 'interrupted' }))).toBe('last try: interrupted');
    expect(backlogDetail(item('f', { state: 'failed', reason: 'spawn-failed: no claude' }))).toBe('spawn-failed: no claude');
    expect(backlogDetail(item('d', { state: 'finished', exitCode: 0 }))).toBe('exit 0');
    expect(backlogDetail(item('i', { state: 'running', activity: 'ready' }))).toBe('Idle');
  });

  it('says what a running agent asks, never the state a second time', () => {
    const why = { level: 'needs-you' as const, rank: 0, headline: 'Waiting on you', detail: 'Trust this folder?' };
    const asks = item('r', { state: 'running', activity: 'needs-input', why });
    expect(backlogAsk(asks)).toBe('Trust this folder?');
    expect(backlogDetail(asks)).toBe('Trust this folder?');
    // An older daemon says only that it waits: the state word stands alone.
    expect(backlogDetail(item('o', { state: 'running', activity: 'needs-input' }))).toBeNull();
    // Answered, or ended, with a reason left over from before: nothing is asked.
    expect(backlogAsk(item('w', { state: 'running', activity: 'working', why }))).toBeNull();
    expect(backlogAsk(item('f', { state: 'finished', activity: 'needs-input', why }))).toBeNull();
  });

  it('says that a finished agent waits for the user, and which idle one keeps its slot', () => {
    const running = (slot: unknown) => parseBacklogItem({ id: 'a', project: 'p', state: 'running', activity: 'ready', slot })!;
    const done = running({ held: false, idleSince: '2026-12-21T14:05:00Z', text: 'finished, waiting for you' });
    expect(backlogDetail(done)).toMatch(/^finished, waiting for you since .*21/);
    const kept = running({ held: true, idleSince: '2026-12-21T14:05:00Z', text: 'idle, keeps its slot: a terminal it started still runs' });
    expect(backlogDetail(kept)).toMatch(/^idle, keeps its slot: a terminal it started still runs \(idle since .*21/);
    // One that waits for work elsewhere gave its slot up, and is not done.
    const away = running({ held: false, finished: false, idleSince: '2026-12-21T14:05:00Z', text: 'it waits for “suite”; its slot is free' });
    expect(backlogDetail(away)).toMatch(/^it waits for “suite”; its slot is free \(idle since .*21/);
    // An older daemon sends no slot: as before.
    expect(running(undefined).slot).toBeNull();
  });

  it('says what keeps a finished one open, and what became of one that closed, in the words of the daemon', () => {
    const wire = { id: 'a', project: 'p', state: 'running', activity: 'ready', slot: { held: false, idleSince: '2026-12-21T14:05:00Z', text: 'finished, waiting for you' } };
    const open = parseBacklogItem({ ...wire, close: { step: 'keptOpen', reason: 'request', text: 'finished, stays open: pull request #7 is a draft' } })!;
    expect(backlogDetail(open)).toMatch(/^finished, stays open: pull request #7 is a draft \(idle since .*21/);
    const closed = parseBacklogItem({ ...wire, state: 'finished', slot: undefined, close: { step: 'closed', text: 'closed by itself', at: '2026-12-21T14:05:00Z' }, canReopen: true, lastMessage: 'Merged.' })!;
    expect([backlogDetail(closed), closed.lastMessage, closed.canReopen]).toEqual([`closed by itself (${dayTime(Date.parse('2026-12-21T14:05:00Z'), Date.now())})`, 'Merged.', true]);
    // One from before the time was told.
    expect(closeText({ step: 'closed', text: 'closed by itself', at: null })).toBe('closed by itself');
    expect(parseBacklogItem({ ...wire, close: { step: 'later', text: 'x' } })!.close).toBeNull();
  });

  it('says that an agent has not begun, and what it waits for, instead of running', () => {
    const wire = { id: 'a', project: 'p', state: 'running', activity: 'working', slot: { held: true, idleSince: '2026-12-21T14:05:00Z', text: 'idle, keeps its slot: it has not begun' } };
    const stands = parseBacklogItem({ ...wire, notBegun: { since: '2026-12-21T14:05:00Z', text: 'it stands at its first-run page' } })!;
    expect([backlogStateWord(stands), backlogDetail(stands), backlogActivityState(stands)]).toEqual(['not begun', 'it stands at its first-run page', 'needs-input']);
    // Its own question is the page's: the daemon's words say more.
    expect(backlogStateWord({ ...stands, activity: 'needs-input' })).toBe('not begun');
    // One that began, one that ended there, and a daemon that does not say.
    const begun = parseBacklogItem({ ...wire, notBegun: null })!;
    expect([backlogStateWord(begun), begun.notBegun]).toEqual(['running', null]);
    expect(backlogStateWord({ ...stands, state: 'finished' })).toBe('finished');
    expect(parseBacklogItem(wire)!.notBegun).toBeNull();
  });

  it('says the question before the slot, and the slot where the question is not known', () => {
    const asking = (why: unknown) => parseBacklogItem({
      id: 'a', project: 'p', state: 'running', activity: 'needs-input', why,
      slot: { held: true, idleSince: null, text: 'idle, keeps its slot: it asked you a question' }
    })!;
    expect(backlogDetail(asking({ level: 'needs-you', rank: 0, headline: 'Waiting on you', detail: 'Trust this folder?' }))).toBe('Trust this folder?');
    expect(backlogDetail(asking(undefined))).toBe('idle, keeps its slot: it asked you a question');
  });

  it('offers retry and the terminal only where they apply', () => {
    expect(canRetry({ state: 'failed' })).toBe(true);
    expect(canRetry({ state: 'finished' })).toBe(true);
    expect(canRetry({ state: 'queued' })).toBe(false);
    expect(hasTerminal({ state: 'running', processId: 'p' })).toBe(true);
    expect(hasTerminal({ state: 'finished', processId: 'p' })).toBe(true);
    expect(hasTerminal({ state: 'running', processId: null })).toBe(false);
    expect(hasTerminal({ state: 'failed', processId: 'p' })).toBe(false);
  });
});

describe('sources', () => {
  const item = (over: Record<string, unknown>) => parseBacklogItem({ id: 'bl_1', project: 'p', ...over })!;

  it('reads an imported item\'s source and lease, and links only http(s)', () => {
    const i = item({
      source: { kind: 'worktrack', ref: '019b2c3d4e5f6a', url: 'https://track.example/ui/t/019b2c3d4e5f6a', sourceId: 'src_1' },
      lease: { state: 'held', expiresAt: '2026-12-09T15:00:00Z', note: null, holder: 'beagleterm@h/bl_1' }
    });
    expect(i.source).toEqual({ kind: 'worktrack', ref: '019b2c3d4e5f6a', url: 'https://track.example/ui/t/019b2c3d4e5f6a', sourceId: 'src_1' });
    expect(i.lease).toEqual({ state: 'held', expiresAt: '2026-12-09T15:00:00Z', note: null });
    expect(sourceBadge(i)).toEqual({ kind: 'worktrack', text: 'worktrack 019b2c3d…', url: 'https://track.example/ui/t/019b2c3d4e5f6a' });

    expect(item({ source: { kind: 'worktrack', ref: 'T1', url: 'javascript:alert(1)' } }).source!.url).toBeNull();
    expect(safeLink('file:///etc/passwd')).toBeNull();
    expect(safeLink('not a url')).toBeNull();
    expect(item({ lease: { state: 'stolen' } }).lease).toBeNull();
  });

  it('badges only work imported from elsewhere', () => {
    expect(sourceBadge(item({ source: { kind: 'window' } }))).toBeNull();
    expect(sourceBadge(item({ source: { kind: 'bctl' } }))).toBeNull();
    expect(sourceBadge(item({ source: { kind: 'beaglectl' } }))).toBeNull();
    expect(sourceBadge(item({}))).toBeNull();
    expect(sourceBadge(item({ source: { kind: 'github', ref: 'o/r#1' } }))).toEqual({ kind: 'github', text: 'github o/r#1', url: null });
  });

  it('says what became of the lease', () => {
    expect(leaseText(item({}))).toBeNull();
    expect(leaseText(item({ lease: { state: 'held' } }))).toBe('lease held');
    expect(leaseText(item({ lease: { state: 'lost', note: 'someone else holds it' } }))).toBe('lease lost: someone else holds it');
    expect(leaseText(item({ lease: { state: 'completed', note: 'done' } }))).toBe('completed: done');
    expect(leaseText(item({ lease: { state: 'released', note: 'released, back to todo' } }))).toBe('released: released, back to todo');
  });

  it('reads a configured source and its status line', () => {
    expect(parseBacklogSource({ id: 'x' })).toBeNull();
    const s = parseBacklogSource({
      id: 'src_1', kind: 'worktrack', project: 'p', settings: { workspace: 'alpha', n: 3 }, status: { lastPullAt: 't', ready: 3, queued: 1, running: 1 }
    })!;
    expect(s.settings).toEqual({ workspace: 'alpha' });
    expect(s.agent).toBe('claude');
    expect(parseBacklogSourceKinds([{ kind: 'worktrack', settings: [{ name: 'workspace', required: true }, { bad: 1 }] }, 'x']))
      .toEqual([{ kind: 'worktrack', settings: [{ name: 'workspace', required: true, help: '' }] }]);
  });
});

describe('files of an item', () => {
  it('are read by name and size, and an item without any has no list', () => {
    const wire = { id: 'bl_1', project: 'p' };
    expect(parseBacklogItem({ ...wire, files: [{ name: 'a.png', path: '/h/a.png', bytes: 3 }, { bytes: 1 }, null] })?.files).toEqual([{ name: 'a.png', bytes: 3 }]);
    expect(parseBacklogItem({ ...wire, files: [] })).not.toHaveProperty('files');
  });

  it('are taken by a host until its list says otherwise', () => {
    const newer = parseBacklogHostState({ takesFiles: true });
    expect(newer.takesFiles).toBe(true);
    expect(parseBacklogHostState({ running: 1 }, newer).takesFiles).toBe(true);
    expect(parseBacklogHostState({ takesFiles: false }, newer).takesFiles).toBeUndefined();
  });
});
