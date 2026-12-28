import { describe, expect, it } from 'vitest';
import type { FleetAllocation, FleetMachine, FleetSnapshot } from '$lib/types/fleet';
import {
  bottleneckBadge, noticeProjects, noticeRuns, predictedText, priorityText, projectQueues, queueNoticeOf, startNowOutcome, startNowQuestion,
  startNowStatus, stepPriority, trustModes, waitedText, NO_PROJECT
} from './fleet-queue-view';

const NOW = Date.parse('2026-12-19T12:00:00Z');
const min = 60_000;

function run(id: string, over: Partial<FleetAllocation> = {}): FleetAllocation {
  return { id, machine: 'build-a', kind: 'build', state: 'waiting', source: 'tman', queuedAt: NOW - 10 * min, ...over };
}

const machines = [
  { name: 'build-a', role: 'runner', state: 'ok', host: 'build-a', trustMode: 'observe' },
  { name: 'build-b-wsl', role: 'runner', state: 'ok', host: 'build-b', trustMode: 'on' },
  { name: 'old-box', role: 'runner', state: 'ok' }
] as FleetMachine[];

function snap(allocations: FleetAllocation[]): FleetSnapshot {
  return { rev: 1, instanceId: 'i', machines, allocations, agents: [] };
}

describe('the queue, by project', () => {
  it('calls a folder a folder: it is no project, and no project of the same name', () => {
    const allocations = [run('a1', { repo: 'proj-a' }), run('f1', { repo: 'proj-a', repoIsFolder: true })];
    const groups = projectQueues(snap(allocations));
    expect(groups.map((g) => [g.label, g.named])).toEqual([['folder proj-a', false], ['proj-a', true]]);
    // A notice sends the user to lower a project's priority: a folder has none.
    expect(noticeProjects(snap([allocations[1]]), 'build-a')).toEqual([]);
    expect(noticeProjects(snap([allocations[0]]), 'build-a')).toEqual(['proj-a']);
  });

  it('groups waiting tman runs by project, a project with a false bottleneck first, runs by priority then wait', () => {
    const groups = projectQueues(snap([
      run('a1', { repo: 'proj-a', priority: 0, queuedAt: NOW - 5 * min }),
      run('a2', { repo: 'proj-a', priority: 2, queuedAt: NOW - 1 * min }),
      run('a3', { repo: 'proj-a', priority: 0, queuedAt: NOW - 20 * min, bottleneck: 'shortage' }),
      run('b1', { repo: 'proj-b', bottleneck: 'false', priority: -1 }),
      run('n1', {}),
      run('r1', { repo: 'proj-a', state: 'running' }),
      run('l1', { repo: 'proj-a', source: 'lease' })
    ]));
    expect(groups.map((g) => g.repo)).toEqual(['proj-b', 'proj-a', NO_PROJECT]);
    const a = groups[1];
    expect(a.runs.map((r) => r.id)).toEqual(['a2', 'a3', 'a1']);
    expect(a.priority).toBe(0);
    expect(a.shortages).toBe(1);
    expect(groups[0].falseBottlenecks).toBe(1);
    expect(groups[2].label).toBe('No project');
    expect(projectQueues(null)).toEqual([]);
  });

  it('badges a false bottleneck apart from a real shortage, and nothing on a run that only waits its turn', () => {
    const f = bottleneckBadge(run('f', { bottleneck: 'false', measuredSince: NOW - 3 * min }), NOW)!;
    expect(f.kind).toBe('false');
    expect(f.label).toBe('False bottleneck');
    expect(f.title).toContain('3m');
    const s = bottleneckBadge(run('s', { bottleneck: 'shortage', waitReason: 'memory full' }), NOW)!;
    expect(s.label).toBe('Short of room');
    expect(s.title).toContain('memory full');
    expect(bottleneckBadge(run('w'), NOW)).toBeNull();
  });

  it('says the wait so far, tman’s predicted start and length, and the priority', () => {
    expect(waitedText(run('w'), NOW)).toBe('10m');
    expect(predictedText(run('p', { estimatedStartAt: NOW + 5 * min, predictedWallSeconds: 420 }), NOW)).toBe('starts in ~5m · runs ~7m');
    expect(predictedText(run('p', { estimatedStartAt: NOW - min }), NOW)).toBe('');
    expect([priorityText(3), priorityText(0), priorityText(-2), priorityText(undefined)]).toEqual(['+3', '0', '-2', '0']);
    expect([stepPriority(9, 1), stepPriority(-9, -1), stepPriority(undefined, 1), stepPriority(-2, -1)]).toEqual([null, null, 1, -3]);
  });

  it('explains a start-now before it, and says what an asked one still waits on', () => {
    const q = startNowQuestion([run('w', { name: 'cargo build' })]);
    expect(q).toContain('"cargo build" on build-a');
    expect(q).toContain('memory and cores the machine really has free');
    expect(q).toContain('pressure guard');
    expect(startNowQuestion([run('a'), run('b')])).toContain('2 waiting runs');
    expect(startNowStatus(run('w', { startNowAt: NOW, waitingOn: 'memory pressure' }))).toBe('start-now asked · waiting on memory pressure');
    expect(startNowStatus(run('w'))).toBe('');
    expect(startNowOutcome('it', null, null)).toBeNull();
    expect(startNowOutcome('it', 'memory pressure', null)).toBe('it still waits on memory pressure.');
    expect(startNowOutcome('it', 'memory pressure', 'Not signed.')).toBe('it still waits on memory pressure and may go back in line behind a protected run. Not signed.');
    expect(startNowOutcome('it', null, 'Not signed.')).toBe('it may go back in line behind a protected run. Not signed.');
  });

  it('lists each machine’s trust switch, read only', () => {
    expect(trustModes(machines)).toEqual([['build-a', 'observe'], ['build-b-wsl', 'on']]);
  });
});

describe('the state review’s queue notices', () => {
  it('reads the host from the notice key, and nothing from another notice', () => {
    expect(queueNoticeOf('state-review-false-bottleneck-build-a')).toEqual({ kind: 'false-bottleneck', host: 'build-a' });
    expect(queueNoticeOf('state-review-shortage-build-b')).toEqual({ kind: 'shortage', host: 'build-b' });
    expect(queueNoticeOf('state-review-disk-build-a')).toBeNull();
    expect(queueNoticeOf(null)).toBeNull();
  });

  it('means the waiters on that host the daemon marks, by machine name or physical host', () => {
    const s = snap([
      run('f1', { bottleneck: 'false', repo: 'proj-a' }),
      run('f2', { bottleneck: 'false', machine: 'build-b-wsl', repo: 'proj-b' }),
      run('s1', { bottleneck: 'shortage', machine: 'build-b-wsl', repo: 'proj-b' }),
      run('s2', { machine: 'build-b-wsl', repo: 'proj-c' }),
      run('s3', { machine: 'build-b-wsl', repo: 'proj-b' })
    ]);
    expect(noticeRuns(s, { kind: 'false-bottleneck', host: 'build-a' }).map((a) => a.id)).toEqual(['f1']);
    expect(noticeRuns(s, { kind: 'false-bottleneck', host: 'build-b' }).map((a) => a.id)).toEqual(['f2']);
    expect(noticeRuns(s, { kind: 'shortage', host: 'build-b' }).map((a) => a.id)).toEqual(['s1']);
    expect(noticeProjects(s, 'build-b')).toEqual(['proj-b', 'proj-c']);
    expect(noticeRuns(null, { kind: 'shortage', host: 'build-b' })).toEqual([]);
  });
});
