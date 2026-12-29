import { describe, it, expect } from 'vitest';
import {
  applyCells,
  cellEqual,
  projectAllStructure,
  projectHosts,
  projectInterruptions,
  projectPanels,
  projectStructure,
  projectTasks,
  UNOWNED,
  type DesktopLike
} from './rail-cells';

const local = () => ({ key: 'local', label: null });

function desktop(id: string, processes: Partial<DesktopLike['processes'][number]>[] = []): DesktopLike {
  return {
    id,
    name: id,
    processes: processes.map((p, i) => ({
      id: p.id ?? `${id}-p${i}`,
      type: p.type ?? 'powershell',
      name: p.name ?? 'pwsh',
      command: p.command ?? 'pwsh',
      state: p.state ?? 'running',
      ...(p.cliRole ? { cliRole: p.cliRole } : {}),
      ...(p.daemonProcessId ? { daemonProcessId: p.daemonProcessId } : {})
    }))
  };
}

/** A write target that records what it was asked to do. */
function recorder<V>() {
  const map = new Map<string, V>();
  const log: string[] = [];
  return {
    map,
    log,
    set(k: string, v: V) { log.push(`set ${k}`); map.set(k, v); },
    delete(k: string) { log.push(`delete ${k}`); map.delete(k); }
  };
}

describe('cellEqual', () => {
  it('compares plain data structurally', () => {
    expect(cellEqual({ a: 1, b: [1, { c: 'x' }] }, { a: 1, b: [1, { c: 'x' }] })).toBe(true);
    expect(cellEqual({ a: 1 }, { a: 2 })).toBe(false);
    expect(cellEqual({ a: 1 }, { a: 1, b: undefined })).toBe(false);
    expect(cellEqual([1, 2], [1, 2, 3])).toBe(false);
    expect(cellEqual([], {})).toBe(false);
    expect(cellEqual(null, null)).toBe(true);
    expect(cellEqual(null, {})).toBe(false);
  });
});

describe('the console in the rail', () => {
  it('is titled Console and marked; an extra shell keeps its own name', () => {
    const cell = projectStructure(desktop('d1', [{ id: 'c', cliRole: 'cli' }, { id: 'x', cliRole: 'extra-shell' }, { id: 'y' }]), local);
    expect(cell.processes.map((p) => [p.name, p.console])).toEqual([['Console', true], ['pwsh', undefined], ['pwsh', undefined]]);
  });
});

describe('applyCells', () => {
  it('writes only the keys whose projection changed, and deletes the keys that are gone', () => {
    const target = recorder<{ n: number }>();
    const last = new Map<string, { n: number }>();

    expect(applyCells(target, last, new Map([['a', { n: 1 }], ['b', { n: 1 }]]))).toEqual({ written: 2, deleted: 0 });
    // A fresh but equal projection of `a` is not a write.
    expect(applyCells(target, last, new Map([['a', { n: 1 }], ['b', { n: 2 }]]))).toEqual({ written: 1, deleted: 0 });
    expect(target.log).toEqual(['set a', 'set b', 'set b']);
    expect(applyCells(target, last, new Map([['b', { n: 2 }]]))).toEqual({ written: 0, deleted: 1 });
    expect(target.log.at(-1)).toBe('delete a');
    expect([...last.keys()]).toEqual(['b']);
  });

  it('compares against its own last projection, never the target, so a cell another writer touched is not read', () => {
    const target = recorder<{ n: number }>();
    const last = new Map<string, { n: number }>();
    applyCells(target, last, new Map([['a', { n: 1 }]]));
    target.map.set('a', { n: 99 });
    expect(applyCells(target, last, new Map([['a', { n: 1 }]]))).toEqual({ written: 0, deleted: 0 });
  });
});

describe('projectAllStructure', () => {
  it('projects each desktop and marks PTY tiles, host and activity id', () => {
    const cells = projectAllStructure(
      [desktop('d1', [{ id: 'sh' }, { id: 'tile', type: 'pty', name: 'htop', command: 'htop', daemonProcessId: 'dp1' }])],
      (p) => (p.id === 'tile' ? { key: 'wsl:Ubuntu', label: 'Ubuntu' } : local())
    );
    const cell = cells.get('d1')!;
    expect(cell.processes.map((p) => [p.id, p.tile, p.hostKey, p.activityId])).toEqual([
      ['sh', false, 'local', 'sh'],
      ['tile', true, 'wsl:Ubuntu', 'dp1']
    ]);
  });

  it('projects an unchanged desktop equal to its last projection', () => {
    const a = projectAllStructure([desktop('d1', [{ id: 'x' }])], local);
    const b = projectAllStructure([desktop('d1', [{ id: 'x' }])], local);
    expect(cellEqual(a.get('d1'), b.get('d1'))).toBe(true);
  });
});

describe('projectTasks', () => {
  it('copies the fields a node needs and skips desktops with no tasks', () => {
    const status = { dirty: 2, untracked: 1 };
    const cells = projectTasks({
      d1: [{ id: 't', title: 'fix', branch: 'b', ownerProcessId: 'p', hostKey: 'local', workerId: 'blk', workerKey: 'pty:w', status }],
      d2: []
    });
    expect([...cells.keys()]).toEqual(['d1']);
    expect(cells.get('d1')!.tasks[0]).toEqual({
      id: 't', title: 'fix', branch: 'b', ownerProcessId: 'p', hostKey: 'local', workerKey: 'pty:w', workerSeen: true, changed: 3
    });
    // A copy: mutating the store's object does not reach into the cell.
    status.dirty = 9;
    expect(cells.get('d1')!.tasks[0].changed).toBe(3);
  });
});

describe('projectPanels', () => {
  it('keys panels by desktop', () => {
    const cells = projectPanels(new Map([
      ['d1', [{ id: 'w', kind: 'gitStatus', target: { repoPath: '/r' }, ownerProcessId: 'p' }]],
      ['d2', []]
    ]));
    expect([...cells.keys()]).toEqual(['d1']);
    expect(cells.get('d1')!.panels).toEqual([{ id: 'w', kind: 'gitStatus', repoPath: '/r', ownerProcessId: 'p' }]);
  });
});

describe('projectInterruptions', () => {
  const where = (p: string) => ({ p1: 'd1', p2: 'd2' } as Record<string, string>)[p];

  it('files a record under the desktop that holds its owner, else under UNOWNED', () => {
    const cells = projectInterruptions(
      [
        { id: 'a', reason: 'daemon-restarted', ownerProcessId: 'p1', sessionIds: ['s1'] },
        { id: 'b', reason: 'unverified', ownerProcessId: 'gone', sessionIds: ['s2'] },
        { id: 'c', reason: 'held-elsewhere', sessionIds: ['s3'] }
      ],
      () => true,
      where
    );
    expect(cells.get('d1')!.items.map((i) => i.id)).toEqual(['a']);
    expect(cells.get(UNOWNED)!.items.map((i) => i.id)).toEqual(['b', 'c']);
  });

  it('keeps only the sessions still lost, drops a record with none, and keeps a daemon-wide notice', () => {
    const cells = projectInterruptions(
      [
        { id: 'a', reason: 'daemon-restarted', ownerProcessId: 'p1', sessionIds: ['s1', 's2'] },
        { id: 'b', reason: 'unverified', ownerProcessId: 'p2', sessionIds: ['s3'] },
        { id: 'c', reason: 'daemon-stopped', ownerProcessId: 'p2', sessionIds: [] }
      ],
      (s) => s === 's2',
      where
    );
    expect(cells.get('d1')!.items[0].sessionIds).toEqual(['s2']);
    expect(cells.get('d2')!.items.map((i) => i.id)).toEqual(['c']);
  });
});

describe('projectHosts', () => {
  it('projects one cell per connection key', () => {
    const cells = projectHosts(
      new Map([['wsl:U', { state: 'reconnecting' as const, attempt: 2, maxAttempts: 5 }], ['local', { state: 'connected' as const }]]),
      (k) => k === 'wsl:U'
    );
    expect(cells.get('wsl:U')).toEqual({
      state: 'reconnecting', attempt: 2, maxAttempts: 5, olderServer: true, failureReason: null, error: null, stageMessage: null
    });
    expect(cells.get('local')).toEqual({
      state: 'connected', attempt: null, maxAttempts: null, olderServer: false, failureReason: null, error: null, stageMessage: null
    });
  });
});
