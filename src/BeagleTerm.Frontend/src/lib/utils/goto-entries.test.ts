import { describe, expect, it } from 'vitest';
import type { Desktop, DesktopProcess } from '$lib/types/desktop';
import {
  buildGotoEntries,
  countByState,
  filterGotoEntries,
  branchForCwd,
  gotoStateOf,
  nextNeedingInput,
  type GotoLookups
} from './goto-entries';

function proc(id: string, over: Partial<DesktopProcess> = {}): DesktopProcess {
  return { id, type: 'pty', name: id, command: id, state: 'running', startedAt: '2026-01-01T00:00:00Z', ...over };
}

function desktop(id: string, processes: DesktopProcess[], fg: string | null = null): Desktop {
  return { id, name: `desk-${id}`, processes, foregroundProcessId: fg, outputStream: [], createdAt: '' };
}

describe('gotoStateOf', () => {
  it('reads an exited process as exited whatever else is known', () => {
    expect(gotoStateOf(proc('a', { state: 'exited' }), { state: 'working' }, 'daemon-restarted')).toBe('exited');
  });

  it('reads a restarted daemon as disconnected, a held session as needing input, and an unverified one as unverifiable', () => {
    expect(gotoStateOf(proc('a'), undefined, 'daemon-restarted')).toBe('disconnected');
    expect(gotoStateOf(proc('a'), undefined, 'held-elsewhere')).toBe('needs-input');
    // Spec v11 §2.3: unverified is not blocked; it may still be running and the act is Retry.
    expect(gotoStateOf(proc('a'), undefined, 'unverified')).toBe('unverified');
  });

  it('takes working and needs-input from the daemon, and calls silence idle, never unknown', () => {
    expect(gotoStateOf(proc('a'), { state: 'needs-input' }, undefined)).toBe('needs-input');
    expect(gotoStateOf(proc('a'), { state: 'working' }, undefined)).toBe('working');
    expect(gotoStateOf(proc('a'), { state: 'unknown', status: 'hi' }, undefined)).toBe('idle');
    expect(gotoStateOf(proc('a'), undefined, undefined)).toBe('idle');
  });
});

describe('buildGotoEntries', () => {
  const desktops = [
    desktop('d1', [proc('p1'), proc('p2', { daemonProcessId: 'dm2' })], 'p1'),
    desktop('d2', [proc('p3'), proc('p4', { state: 'exited' })])
  ];
  const lookups: GotoLookups = {
    activity: (key) =>
      key === 'dm2' ? { state: 'needs-input', evidence: 'Allow this edit?' }
      : key === 'p3' ? { state: 'working', status: 'Running tests' }
      : undefined,
    interruption: () => undefined,
    host: (p) => (p.id === 'p3' ? 'build-box' : undefined)
  };

  it('lists every terminal on every desktop, needing input first and exited last', () => {
    const rows = buildGotoEntries(desktops, 'd1', lookups);
    expect(rows.map((r) => [r.processId, r.state])).toEqual([
      ['p2', 'needs-input'],
      ['p3', 'working'],
      ['p1', 'idle'],
      ['p4', 'exited']
    ]);
  });

  it('keeps desktop order inside a state, and carries host, detail and focus', () => {
    const rows = buildGotoEntries(desktops, 'd1', lookups);
    const p3 = rows.find((r) => r.processId === 'p3')!;
    expect(p3).toMatchObject({ host: 'build-box', detail: 'Running tests', desktopName: 'desk-d2', isActiveDesktop: false });
    expect(rows.find((r) => r.processId === 'p1')).toMatchObject({ isForeground: true, isActiveDesktop: true });
    expect(rows.find((r) => r.processId === 'p2')!.detail).toBe('Allow this edit?');
  });

  it('does not leak its sort key into the rows', () => {
    expect(Object.keys(buildGotoEntries(desktops, null, lookups)[0])).not.toContain('order');
  });
});

describe('filterGotoEntries and countByState', () => {
  const rows = buildGotoEntries(
    [
      desktop('d1', [proc('api', { command: 'claude' }), proc('web', { command: 'pnpm dev' })]),
      desktop('d2', [proc('db', { command: 'psql' })])
    ],
    null,
    {
      activity: (k) => (k === 'api' ? { state: 'needs-input', evidence: 'Proceed (y/n)?' } : undefined),
      interruption: () => undefined,
      host: (p) => (p.id === 'db' ? 'prod-1' : undefined)
    }
  );

  it('counts every state, zeros included', () => {
    expect(countByState(rows)).toEqual({ 'needs-input': 1, working: 0, idle: 2, disconnected: 0, unverified: 0, exited: 0 });
  });

  it('filters by state, and an empty set means all', () => {
    expect(filterGotoEntries(rows, '', new Set(['needs-input'])).map((r) => r.processId)).toEqual(['api']);
    expect(filterGotoEntries(rows, '')).toHaveLength(3);
  });

  it('matches every word, case-insensitively, across desktop, name, command, host and detail', () => {
    expect(filterGotoEntries(rows, 'DESK-D2 psql').map((r) => r.processId)).toEqual(['db']);
    expect(filterGotoEntries(rows, 'prod-1').map((r) => r.processId)).toEqual(['db']);
    expect(filterGotoEntries(rows, 'proceed').map((r) => r.processId)).toEqual(['api']);
    expect(filterGotoEntries(rows, 'pnpm psql')).toEqual([]);
  });

  it('combines the state filter with the text filter', () => {
    expect(filterGotoEntries(rows, 'web', new Set(['needs-input']))).toEqual([]);
    expect(filterGotoEntries(rows, 'web', new Set(['idle'])).map((r) => r.processId)).toEqual(['web']);
  });
});

describe('nextNeedingInput', () => {
  const lookups: GotoLookups = {
    activity: (k) => (['a', 'b', 'c'].includes(k) ? { state: 'needs-input' } : undefined),
    interruption: () => undefined,
    host: () => undefined
  };
  const rows = buildGotoEntries(
    [desktop('d1', [proc('a'), proc('x'), proc('b')]), desktop('d2', [proc('c')])],
    null,
    lookups
  );

  it('starts at the first waiting terminal when the current one is not waiting', () => {
    expect(nextNeedingInput(rows, 'x')!.processId).toBe('a');
    expect(nextNeedingInput(rows, null)!.processId).toBe('a');
  });

  it('visits each waiting terminal in turn and wraps round', () => {
    expect(nextNeedingInput(rows, 'a')!.processId).toBe('b');
    expect(nextNeedingInput(rows, 'b')!.processId).toBe('c');
    expect(nextNeedingInput(rows, 'c')!.processId).toBe('a');
  });

  it('has nowhere to go when nothing else is waiting', () => {
    const only = buildGotoEntries([desktop('d1', [proc('a'), proc('x')])], null, lookups);
    expect(nextNeedingInput(only, 'a')).toBeUndefined();
    expect(nextNeedingInput(buildGotoEntries([desktop('d1', [proc('x')])], null, lookups), null)).toBeUndefined();
  });
});

describe('branchForCwd', () => {
  const tasks = [
    { worktreePath: '/w/app-a', branch: 'task/a' },
    { worktreePath: 'C:\\w\\app-b', branch: 'task/b' },
    { worktreePath: '/w/app-a/nested', branch: 'task/nested' }
  ];
  it('matches the worktree itself and anything under it, across separators', () => {
    expect(branchForCwd(tasks, '/w/app-a')).toBe('task/a');
    expect(branchForCwd(tasks, '/w/app-a/src/lib/')).toBe('task/a');
    expect(branchForCwd(tasks, 'C:\\w\\app-b\\src')).toBe('task/b');
  });
  it('prefers the deepest worktree and ignores sibling-prefix names', () => {
    expect(branchForCwd(tasks, '/w/app-a/nested/x')).toBe('task/nested');
    expect(branchForCwd(tasks, '/w/app-ab')).toBeUndefined();
  });
  it('is undefined with no cwd or no match', () => {
    expect(branchForCwd(tasks, undefined)).toBeUndefined();
    expect(branchForCwd([], '/w/app-a')).toBeUndefined();
  });
});
