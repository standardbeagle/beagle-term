import { describe, expect, it } from 'vitest';
import type { Desktop, DesktopProcess } from '$lib/types/desktop';
import type { LeafStatus, RailNode } from './rail-nodes';
import {
  branchForCwd,
  buildGotoEntries,
  countByState,
  desktopEntries,
  filterGotoEntries,
  gotoWhere,
  type GotoFacts,
  type GotoLookups
} from './goto-entries';

function proc(id: string): DesktopProcess {
  return { id, type: 'powershell', name: id, command: 'pwsh', state: 'running', startedAt: '2026-01-01T00:00:00Z' };
}

function desktop(id: string, processes: DesktopProcess[] = [], fg: string | null = null): Desktop {
  return { id, name: `desk-${id}`, processes, foregroundProcessId: fg, outputStream: [], createdAt: '' };
}

const base = (desktopId: string, key: string, title: string, status: LeafStatus) => ({
  key, desktopId, hostKey: 'local', hostLabel: null, title, status, facts: {}, project: { repoPath: null }
});

function shell(desktopId: string, id: string, status: LeafStatus = 'quiet', detail = 'pwsh'): RailNode {
  return {
    ...base(desktopId, `proc:${id}`, id, status), detail, kind: 'process', processId: id, tile: false, activityId: id,
    activate: { to: 'process', desktopId, processId: id }
  } as RailNode;
}

/** A program started at a shell's prompt: a terminal inside that shell's console, and no process of the desktop. */
function inline(desktopId: string, owner: string, executionId: string, title: string, status: LeafStatus, pty = true): RailNode {
  return {
    ...base(desktopId, `run:${executionId}`, title, status), detail: 'claude', kind: 'terminal', executionId,
    ownerProcessId: owner, pty, activityId: pty ? `dm-${executionId}` : null,
    activate: { to: 'process', desktopId, processId: owner, executionId }
  } as RailNode;
}

function lookups(nodes: Record<string, RailNode[]>, facts: Record<string, GotoFacts> = {}): GotoLookups {
  return { nodesOf: (id) => nodes[id] ?? [], factsOf: (n) => facts[n.key] ?? {} };
}

describe('an agent started at a shell prompt', () => {
  const desktops = [desktop('d1', [proc('PowerShell')], 'PowerShell')];
  const all = lookups(
    { d1: [shell('d1', 'PowerShell'), inline('d1', 'PowerShell', 'e1', 'Refund rounding', 'needs')] },
    { 'run:e1': { agent: 'Claude Code', project: 'shop-api', host: 'devbox', detail: 'Delete the old branch?' } }
  );
  const rows = buildGotoEntries(desktops, 'd1', all);

  const agent = rows.find((r) => r.key === 'run:e1')!;

  it('has a row of its own, after the console it was started in, marked when it needs you', () => {
    expect(rows.map((r) => [r.name, r.state])).toEqual([['PowerShell', 'idle'], ['Refund rounding', 'needs-input']]);
  });

  it('is found by title, agent, project, host and question', () => {
    for (const q of ['refund', 'claude code', 'shop-api', 'devbox', 'old branch', 'rounding devbox']) {
      expect(filterGotoEntries(rows, q).map((r) => r.key), q).toEqual(['run:e1']);
    }
  });

  it('opens its own terminal, not only the console around it', () => {
    expect(agent.activate).toEqual({ to: 'process', desktopId: 'd1', processId: 'PowerShell', executionId: 'e1' });
    expect(agent.processId).toBeUndefined();
  });

  it('says who and where', () => {
    expect(gotoWhere(agent)).toBe('Claude Code · shop-api · devbox');
  });
});

describe('buildGotoEntries', () => {
  const desktops = [desktop('d1', [proc('p1'), proc('p2')], 'p1'), desktop('d2', [proc('p3'), proc('p4')])];
  const all = lookups({
    d1: [shell('d1', 'p1'), shell('d1', 'p2', 'needs')],
    d2: [shell('d2', 'p3', 'working'), shell('d2', 'p4', 'exited')]
  });

  it('lists every desktop\'s rows in their own order, whatever each is doing', () => {
    expect(buildGotoEntries(desktops, 'd1', all).map((r) => [r.processId, r.state])).toEqual([
      ['p1', 'idle'], ['p2', 'needs-input'], ['p3', 'working'], ['p4', 'exited']
    ]);
  });

  it('keeps one desktop in its own order, and marks what is in front', () => {
    const rows = desktopEntries(desktops[0], 'd1', all);
    expect(rows.map((r) => [r.processId, r.isForeground, r.isActiveDesktop])).toEqual([['p1', true, true], ['p2', false, true]]);
  });

  it('leaves out a shell\'s running command and a repository panel, which are not places to go', () => {
    const panel = { ...base('d1', 'panel:x', 'Git status', 'quiet'), kind: 'panel', panelId: 'x', repoPath: '/r' } as unknown as RailNode;
    const rows = buildGotoEntries([desktops[0]], null, lookups({ d1: [shell('d1', 'p1'), inline('d1', 'p1', 'e2', 'npm test', 'working', false), panel] }));
    expect(rows.map((r) => r.key)).toEqual(['proc:p1']);
  });

  it('reads the rail\'s status: a lost terminal is disconnected, one not verified says so, a finished one is idle', () => {
    const state = (s: LeafStatus) => desktopEntries(desktops[0], null, lookups({ d1: [shell('d1', 'p1', s)] }))[0].state;
    expect([state('lost'), state('disconnected'), state('unverified'), state('done'), state('failed')])
      .toEqual(['disconnected', 'disconnected', 'unverified', 'idle', 'idle']);
  });
});

describe('filterGotoEntries and countByState', () => {
  const rows = buildGotoEntries([desktop('d1'), desktop('d2')], null, lookups(
    { d1: [shell('d1', 'api', 'needs', 'claude'), shell('d1', 'web', 'quiet', 'pnpm dev')], d2: [shell('d2', 'db', 'quiet', 'psql')] },
    { 'proc:api': { detail: 'Proceed (y/n)?' }, 'proc:db': { host: 'prod-1' } }
  ));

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
