import { describe, it, expect, afterEach } from 'vitest';
import {
  aggregateNodes,
  buildDesktopNodes,
  closedSummaryPhrases,
  closeSummaryOf,
  closeToastText,
  countPhrase,
  isBlockedBy,
  isBlockedNode,
  isStalled,
  LEAF_ORB,
  LEAF_TONE,
  liveLeafOrb,
  stalledWord,
  lostReason,
  leafStatus,
  visibleChildren,
  shortAge,
  aggregatePhrases,
  nodeAccessibleName,
  nodeSince,
  nodeProcessId,
  EMPTY_AGGREGATE,
  type ChatFacts,
  type DesktopNodeInput,
  type RailNode,
  type TurnFacts
} from './rail-nodes';
import { hostIdentity } from '$lib/stores/host-identity.svelte';
import type { HostCell, ProcessCell, StructureCell, TaskCellEntry } from '$lib/stores/rail-cells';
import type { DaemonActivity } from '$lib/stores/process-activity.svelte';

afterEach(() => hostIdentity.reset());

function proc(id: string, over: Partial<ProcessCell> = {}): ProcessCell {
  return {
    id,
    type: 'powershell',
    name: id,
    command: 'pwsh',
    state: 'running',
    tile: false,
    hostKey: 'local',
    hostLabel: null,
    connectionStatus: null,
    activityId: over.daemonProcessId ?? id,
    daemonProcessId: null,
    ...over
  };
}

function tile(id: string, daemonId: string, over: Partial<ProcessCell> = {}): ProcessCell {
  return proc(id, { type: 'pty', tile: true, name: 'htop', command: 'htop', daemonProcessId: daemonId, activityId: daemonId, ...over });
}

function structure(...processes: ProcessCell[]): StructureCell {
  return { name: 'web', foregroundProcessId: processes[0]?.id ?? null, splitProcessId: null, processes };
}

function chat(slotId: string, over: Partial<ChatFacts> = {}): ChatFacts {
  return {
    slotId,
    provider: 'claude',
    title: 'fix the build',
    ownerProcessId: null,
    sessionId: `s-${slotId}`,
    connected: true,
    processing: false,
    blockedOnUser: false,
    ...over
  };
}

function task(id: string, over: Partial<TaskCellEntry> = {}): TaskCellEntry {
  return {
    id, title: id, branch: `task/${id}`, ownerProcessId: 'sh', hostKey: 'local',
    workerKey: null, workerSeen: false, changed: 0, ...over
  };
}

function input(over: Partial<DesktopNodeInput> = {}, activity: Record<string, DaemonActivity> = {}, hosts: Record<string, HostCell> = {}): DesktopNodeInput {
  return {
    desktopId: 'd1',
    structure: structure(proc('sh')),
    tasks: undefined,
    interruptions: undefined,
    turns: [],
    chats: [],
    hostOf: (k) => hosts[k],
    activityOf: (id) => (activity[id] ? { state: activity[id], since: 100 } : undefined),
    lastFailureOf: () => undefined,
    ...over
  };
}

const keys = (nodes: RailNode[]) => nodes.map((n) => n.key);

describe('isBlockedBy', () => {
  it('is a chat question, a terminal asking, or a session held elsewhere — and nothing else', () => {
    expect(isBlockedBy({ chatBlockedOnUser: true })).toBe(true);
    expect(isBlockedBy({ activity: 'needs-input' })).toBe(true);
    expect(isBlockedBy({ interruption: 'held-elsewhere' })).toBe(true);
    expect(isBlockedBy({ interruption: 'unverified' })).toBe(false);
    expect(isBlockedBy({ interruption: 'daemon-restarted' })).toBe(false);
    expect(isBlockedBy({ activity: 'working' })).toBe(false);
    expect(isBlockedBy({})).toBe(false);
  });
});

describe('leafStatus', () => {
  it('ranks disconnected over blocked over busy', () => {
    expect(leafStatus({ disconnected: true, facts: { activity: 'needs-input' }, busy: true })).toBe('disconnected');
    expect(leafStatus({ facts: { activity: 'needs-input' }, busy: true })).toBe('needs');
    expect(leafStatus({ facts: {}, busy: true })).toBe('working');
    expect(leafStatus({ facts: {} })).toBe('quiet');
  });

  it('lets an interruption replace the activity it would otherwise read', () => {
    expect(leafStatus({ interruption: 'daemon-restarted', facts: { activity: 'working' } })).toBe('lost');
    expect(leafStatus({ interruption: 'unverified', facts: { activity: 'needs-input' } })).toBe('unverified');
    expect(leafStatus({ interruption: 'held-elsewhere', facts: { interruption: 'held-elsewhere' } })).toBe('needs');
    expect(leafStatus({ exited: true, interruption: 'daemon-restarted', facts: {} })).toBe('exited');
  });
});

describe('buildDesktopNodes', () => {
  it('lists each process followed by what it owns, then unowned chats and tasks, in position order', () => {
    const turns: TurnFacts[] = [{ workKey: 'cmd:sh:e1', executionId: 'e1', processId: 'sh', command: 'npm test', startedAt: 5, pty: false }];
    const { nodes } = buildDesktopNodes(input({
      structure: structure(proc('sh'), tile('top', 'dp1')),
      turns,
      chats: [chat('c1', { ownerProcessId: 'sh' }), chat('c2'), chat('c3', { ownerProcessId: 'not-here' })],
      tasks: { tasks: [task('t1', { ownerProcessId: 'top' }), task('t2', { ownerProcessId: 'elsewhere' })] }
    }));
    expect(keys(nodes)).toEqual([
      'process:sh', 'terminal:cmd:sh:e1', 'agent:c1',
      'process:top', 'task:t1',
      'agent:c2', 'agent:c3', 'task:t2'
    ]);
    expect(nodes.find((n) => n.key === 'terminal:cmd:sh:e1')!.status).toBe('working');
  });

  it("a chat's row stands for the agent process that IS the chat, never the shell that opened it", () => {
    // 90a4a139: a chat is a desktop process. Its owner is the shell (which has its own row); the
    // row read the owner and so presented no process at all: no process-row, close or menu.
    const { nodes } = buildDesktopNodes(input({
      structure: structure(proc('sh')),
      chats: [chat('c1', { ownerProcessId: 'sh', processId: 'agent-1' }), chat('c2', { ownerProcessId: 'sh' })]
    }));
    const c1 = nodes.find((n) => n.key === 'agent:c1')!;
    const c2 = nodes.find((n) => n.key === 'agent:c2')!;
    expect(nodeProcessId(c1)).toBe('agent-1');
    expect(nodeProcessId(c2), 'a chat that is no desktop process presents none').toBeUndefined();
    expect(nodeProcessId(nodes.find((n) => n.key === 'process:sh')!)).toBe('sh');
  });

  it("folds a PTY tile's own turn into the tile's row", () => {
    const { nodes } = buildDesktopNodes(input({
      structure: structure(tile('top', 'dp1')),
      turns: [{ workKey: 'pty:dp1', processId: 'top', command: 'htop', startedAt: 7, pty: true }]
    }, { dp1: 'needs-input' }));
    expect(keys(nodes)).toEqual(['process:top']);
    expect(nodes[0]).toMatchObject({ status: 'needs', startedAt: 7, blockedSince: 100 });
  });

  it("shows a task's live worker on the task's row, not again as a terminal", () => {
    const { nodes } = buildDesktopNodes(input({
      structure: structure(proc('sh')),
      turns: [{ workKey: 'pty:w1', executionId: 'x', processId: 'sh', command: 'claude', startedAt: 1, pty: true }],
      tasks: { tasks: [task('t', { workerKey: 'pty:w1', workerSeen: true })] }
    }, { w1: 'working' }));
    expect(keys(nodes)).toEqual(['process:sh', 'task:t']);
    expect(nodes[1]).toMatchObject({ kind: 'task', worker: 'live', status: 'working', startedAt: 1 });
  });

  it('a live terminal opens at its own block; a command has none to type into', () => {
    const { nodes } = buildDesktopNodes(input({
      structure: structure(proc('sh')),
      turns: [
        { workKey: 'pty:w1', executionId: 'x', processId: 'sh', command: 'claude', startedAt: 1, pty: true },
        { workKey: 'cmd:sh:e1', executionId: 'e1', processId: 'sh', command: 'make', startedAt: 2, pty: false }
      ]
    }));
    const at = (id: string) => nodes.find((n) => n.kind === 'terminal' && n.executionId === id)?.activate;
    expect(at('x')).toEqual({ to: 'process', desktopId: 'd1', processId: 'sh', executionId: 'x' });
    expect(at('e1')).not.toHaveProperty('executionId');
  });

  it('tells a task whose worker ended from one whose worker was never seen', () => {
    const { nodes } = buildDesktopNodes(input({
      tasks: { tasks: [task('a', { workerKey: 'pty:gone', workerSeen: true }), task('b', { workerKey: 'pty:x' }), task('c', { changed: 4 })] }
    }));
    expect(nodes.filter((n) => n.kind === 'task').map((n) => n.kind === 'task' && [n.worker, n.changed])).toEqual([
      ['ended', undefined], ['unknown', undefined], ['none', 4]
    ]);
  });

  it('reads an agent chat: disconnected, then its question, then its turn', () => {
    const { nodes } = buildDesktopNodes(input({
      chats: [
        chat('a', { connected: false, blockedOnUser: true }),
        chat('b', { blockedOnUser: true, processing: true }),
        chat('c', { processing: true }),
        chat('d', { provider: 'acp', sessionId: null })
      ]
    }));
    expect(nodes.slice(1).map((n) => n.status)).toEqual(['disconnected', 'needs', 'working', 'quiet']);
    const d = nodes[4];
    expect(d.kind === 'agent' && d.threadKey).toBe('acp:d');
    expect(isBlockedNode(nodes[2])).toBe(true);
  });

  it('applies an interruption to the node whose session it is about, and an unclaimed one to its owner', () => {
    const { nodes } = buildDesktopNodes(input({
      structure: structure(proc('sh'), tile('top', 'dp1')),
      chats: [chat('c', { sessionId: 'sess-c' })],
      interruptions: {
        items: [
          { id: 'i1', reason: 'daemon-restarted', ownerProcessId: 'top', sessionIds: ['dp1'] },
          { id: 'i2', reason: 'unverified', ownerProcessId: 'sh', sessionIds: ['sess-c'] },
          { id: 'i3', reason: 'held-elsewhere', ownerProcessId: 'sh', sessionIds: ['inline-pty'] }
        ]
      }
    }));
    const by = Object.fromEntries(nodes.map((n) => [n.key, n.status]));
    expect(by['process:top']).toBe('lost');
    expect(by['agent:c']).toBe('unverified');
    // The inline PTY behind i3 has no row of its own: its shell carries it.
    expect(by['process:sh']).toBe('needs');
  });

  // A terminal lost with its daemon is a loss, never a failure: the tablet's rail read "1 failed" for an inline claude a
  // SIGTERM had taken, which said nothing about what happened.
  it('counts a lost terminal as lost, and says so', () => {
    const { nodes } = buildDesktopNodes(input({
      structure: structure(proc('sh')),
      interruptions: { items: [{ id: 'i1', reason: 'daemon-restarted', ownerProcessId: 'sh', sessionIds: ['inline-claude'] }] }
    }));
    const a = aggregateNodes(nodes);
    expect(a).toMatchObject({ lost: 1, failed: 0 });
    expect(aggregatePhrases(a)).toEqual(['1 lost']);
  });

  it('marks a host that is down on every node on it, and labels only the rows off the desktop\'s own host', () => {
    const one = buildDesktopNodes(input({ structure: structure(proc('a', { hostKey: 'wsl:U', hostLabel: 'Ubuntu' })) },
      { a: 'working' }, { 'wsl:U': { state: 'reconnecting', attempt: 1, maxAttempts: 5, olderServer: false, failureReason: null, error: null, stageMessage: null } }));
    expect(one.nodes[0]).toMatchObject({ status: 'disconnected', hostLabel: null });

    const two = buildDesktopNodes(input({ structure: structure(proc('a'), proc('b', { hostKey: 'wsl:U', hostLabel: 'Ubuntu' })) }));
    expect(two.nodes.map((n) => n.hostLabel)).toEqual([null, 'Ubuntu']);
  });

  it('names no host on the rows of the desktop\'s own host, and names the one row that runs elsewhere', () => {
    // The Desktops rail printed the system name on every row of a desktop once one terminal on it was on another host.
    hostIdentity.learn('dev@buildhost2:22', 'basehub');
    hostIdentity.learn('dev@basebox:22', 'basebox');
    const r = buildDesktopNodes(input({ structure: structure(
      proc('a', { hostKey: 'dev@buildhost2:22', hostLabel: 'buildhost2' }),
      proc('b', { hostKey: 'dev@buildhost2:22', hostLabel: 'buildhost2' }),
      proc('c', { hostKey: 'dev@basebox:22', hostLabel: 'basebox' }),
      proc('d', { hostKey: 'dev@buildhost2:22', hostLabel: 'buildhost2' })
    ) }));
    expect(r.nodes.map((n) => n.hostLabel)).toEqual([null, null, 'basebox', null]);
    expect(r.nodes.some((n) => n.hostLabel === 'basehub')).toBe(false);
  });

  it('counts two keys of one computer as one host: no row is named', () => {
    hostIdentity.learn('dev@buildhost3:22', 'buildhost3');
    hostIdentity.learn('dev@100.64.0.13:22', 'buildhost3');
    const r = buildDesktopNodes(input({ structure: structure(
      proc('a', { hostKey: 'dev@buildhost3:22', hostLabel: 'buildhost3' }),
      proc('b', { hostKey: 'dev@100.64.0.13:22', hostLabel: '100.64.0.13' })
    ) }));
    expect(r.nodes.map((n) => n.hostLabel)).toEqual([null, null]);
  });

  it("names the rows off the desktop's STORED home, not whichever terminal is first now", () => {
    // Decision 3: the home is fixed when the first terminal is added; closing that terminal does not move it.
    const r = buildDesktopNodes(input({ structure: { ...structure(
      proc('b', { hostKey: 'wsl:U', hostLabel: 'Ubuntu' }),
      proc('c')
    ), homeHostKey: 'local' } }));
    expect(r.nodes.map((n) => n.hostLabel)).toEqual(['Ubuntu', null]);
  });

  it("carries a shell's last failed command until the next one starts", () => {
    const { nodes } = buildDesktopNodes(input({ lastFailureOf: (p) => (p === 'sh' ? { exit: 2, reason: 'complete' } : undefined) }));
    expect(nodes[0].kind === 'process' && nodes[0].lastFailure).toEqual({ exit: 2, reason: 'complete' });
  });

  it('marks an exited process exited whatever else is true', () => {
    const { nodes } = buildDesktopNodes(input({ structure: structure(proc('sh', { state: 'exited' })) }, { sh: 'needs-input' }));
    expect(nodes[0].status).toBe('exited');
  });

  it('returns the previous object for a node that did not change', () => {
    const turns: TurnFacts[] = [{ workKey: 'cmd:sh:e1', executionId: 'e1', processId: 'sh', command: 'ls', startedAt: 1, pty: false }];
    const first = buildDesktopNodes(input({ turns, chats: [chat('c')] }));
    const second = buildDesktopNodes(input({ turns, chats: [chat('c', { processing: true })] }), first.cache);
    expect(second.nodes[0]).toBe(first.nodes[0]);
    expect(second.nodes[1]).toBe(first.nodes[1]);
    expect(second.nodes[2]).not.toBe(first.nodes[2]);
    expect(second.nodes[2].status).toBe('working');
  });

  it('builds nothing for a desktop with no structure cell', () => {
    expect(buildDesktopNodes(input({ structure: undefined })).nodes).toEqual([]);
  });
});

describe('visibleChildren', () => {
  const many = (n: number, blockedAt: number[] = []) =>
    buildDesktopNodes(input({
      structure: structure(...Array.from({ length: n }, (_, i) => proc(`p${i}`)))
    }, Object.fromEntries(blockedAt.map((i) => [`p${i}`, 'needs-input' as DaemonActivity])))).nodes;

  it('shows everything up to the limit', () => {
    expect(visibleChildren(many(10))).toMatchObject({ hidden: 0 });
  });

  // The same rows as command turns: what the fold applies to (a process is never folded, below).
  const asTurns = (nodes: RailNode[]): RailNode[] => nodes.map((n) => ({
    ...n, kind: 'terminal', executionId: n.key, ownerProcessId: 'sh', pty: false, activityId: null
  }) as RailNode);

  it('shows the first ten in position order plus blocked children beyond them, never re-sorted', () => {
    const { shown, hidden } = visibleChildren(asTurns(many(14, [12, 3])));
    expect(shown.map((n) => n.key)).toEqual([...Array.from({ length: 10 }, (_, i) => `process:p${i}`), 'process:p12']);
    expect(hidden).toBe(3);
  });

  it('keeps a later row that was shown and no longer needs the user, and names the rows it would keep', () => {
    const { shown, hidden, late } = visibleChildren(asTurns(many(14, [12])), new Set(['process:p11', 'process:gone']));
    expect(shown.slice(10).map((n) => n.key)).toEqual(['process:p11', 'process:p12']);
    expect(late).toEqual(['process:p11', 'process:p12']);
    expect(hidden).toBe(2);
  });

  it('never folds a desktop process away: the rail is where processes are switched', () => {
    const { shown, hidden } = visibleChildren(many(14));
    expect(shown).toHaveLength(14);
    expect(hidden).toBe(0);
  });
});

describe('aggregate and close summary', () => {
  const nodes = buildDesktopNodes(input({
    structure: structure(proc('sh'), tile('t', 'dp')),
    chats: [chat('a', { processing: true }), chat('b', { processing: true }), chat('c', { blockedOnUser: true })],
    turns: [{ workKey: 'cmd:sh:1', executionId: '1', processId: 'sh', command: 'make', startedAt: 1, pty: false }]
  }, { dp: 'needs-input' })).nodes;

  it('counts children by state', () => {
    expect(aggregateNodes(nodes)).toEqual({ total: 6, needs: 2, working: 3, quiet: 0, running: 0, failed: 0, lost: 0, disconnected: 0, unverified: 0 });
  });

  it('summarises what is live and what is blocked by node kind; a quiet shell is neither', () => {
    expect(closeSummaryOf(nodes)).toEqual({ live: { agent: 2, terminal: 1 }, blocked: { agent: 1, process: 1 } });
  });
});

describe('close copy', () => {
  it('names the desktop alone when nothing was running', () => {
    expect(closeToastText('scratch', null)).toBe('Closed "scratch"');
    expect(closeToastText('scratch', { live: {}, blocked: {} })).toBe('Closed "scratch"');
  });

  it('says what keeps working and what waits on the user', () => {
    expect(closeToastText('web', { live: { agent: 2 }, blocked: { agent: 1 } }))
      .toBe('Closed "web". 2 agents keep working; 1 is waiting on you.');
    expect(closeToastText('web', { live: { terminal: 1 }, blocked: {} })).toBe('Closed "web". 1 terminal keeps working.');
    expect(closeToastText('web', { live: {}, blocked: { agent: 2 } }))
      .toBe('Closed "web". 2 agents are waiting on you.');
  });

  it('joins kinds in a fixed order', () => {
    expect(countPhrase({ task: 1, agent: 2, process: 3 })).toBe('2 agents, 3 processes and 1 task');
  });

  it('puts the Closed-here phrases in the past tense', () => {
    expect(closedSummaryPhrases({ live: { agent: 1 }, blocked: {} })).toEqual(['1 agent was working']);
    expect(closedSummaryPhrases({ live: { agent: 1 }, blocked: { terminal: 2 } })).toEqual(['1 agent was working', '2 were waiting on you']);
    expect(closedSummaryPhrases(null)).toEqual([]);
  });
});

describe('row text (§5.3, §7.4)', () => {
  it('shortAge is never finer than a minute', () => {
    const t = 1_000_000_000;
    expect(shortAge(t, t + 20_000)).toBe('now');
    expect(shortAge(t, t + 4 * 60_000)).toBe('4m');
    expect(shortAge(t, t + 2 * 3600_000 + 5)).toBe('2h');
    expect(shortAge(t, t + 3 * 86400_000)).toBe('3d');
    expect(shortAge(t + 1000, t)).toBe('now');
  });

  // Decision 7: worst first (disconnected, needs you, failed, working), and `idle` rather than nothing.
  it('aggregatePhrases counts what the desktop row says aloud', () => {
    expect(aggregatePhrases(EMPTY_AGGREGATE)).toEqual(['idle']);
    expect(aggregatePhrases({ total: 6, needs: 2, working: 1, quiet: 0, running: 0, failed: 1, lost: 1, disconnected: 1, unverified: 1 }))
      .toEqual(['1 disconnected', '2 need you', '1 failed', '1 lost', '1 working', "1 can't be verified"]);
    expect(aggregatePhrases({ total: 1, needs: 1, working: 0, quiet: 0, running: 0, failed: 0, lost: 0, disconnected: 0, unverified: 0 }))
      .toEqual(['1 needs you']);
    expect(aggregatePhrases({ total: 3, needs: 0, working: 1, quiet: 2, running: 0, failed: 0, lost: 0, disconnected: 0, unverified: 0 }))
      .toEqual(['2 quiet', '1 working']);
  });

  // Decision 7's `N quiet`: the daemon's quiet fact rides the node, so the row counts it instead of calling it working.
  it('carries the daemon\'s quiet fact on a working node and counts it as quiet, not working', () => {
    const quiet = { since: 50 };
    const r = buildDesktopNodes({
      ...input({ structure: structure(tile('a', 'da'), tile('b', 'db')) }),
      activityOf: (id) => (id === 'da' ? { state: 'working', since: 1, quiet } : id === 'db' ? { state: 'working', since: 1 } : undefined)
    });
    expect(r.nodes.find((n) => n.key === 'process:a')?.quiet).toEqual(quiet);
    expect(r.nodes.find((n) => n.key === 'process:b')?.quiet).toBeUndefined();
    expect(aggregateNodes(r.nodes)).toMatchObject({ working: 1, quiet: 1 });
  });

  // The row said `idle` beside a build that was printing: the daemon has no word for a plain program, which is not idle.
  it('says running of a terminal program the daemon has no word for, never idle and never working', () => {
    const said = (state?: DaemonActivity, agent?: string) => aggregatePhrases(aggregateNodes(buildDesktopNodes({
      ...input({
        structure: structure(proc('sh')),
        turns: [{ workKey: 'pty:b', executionId: 'x', processId: 'sh', command: './build.sh', startedAt: 1, pty: true }]
      }),
      activityOf: (id) => (id === 'b' && state ? { state, since: 1, ...(agent ? { agent } : {}) } : undefined)
    }).nodes));
    expect(said()).toEqual(['1 running']);
    expect(said('unknown')).toEqual(['1 running']);
    expect(said('working')).toEqual(['1 working']);
    expect(said('idle'), 'at its prompt').toEqual(['idle']);
    expect(said('unknown', 'claude'), 'an agent with no status is not known to run').toEqual(['idle']);
    const tiled = buildDesktopNodes(input({ structure: structure(proc('sh'), tile('t', 'dp')) })).nodes;
    expect(aggregatePhrases(aggregateNodes(tiled)), 'the console itself is at rest').toEqual(['1 running']);
    const waits = buildDesktopNodes(input({ structure: structure(proc('sh'), proc('t', { type: 'pty', tile: true, waiting: true })) })).nodes;
    expect(aggregatePhrases(aggregateNodes(waits)), "a layout's terminal before its Start").toEqual(['idle']);
  });

  it('a child names what it is, its state, its failure and what Enter does', () => {
    const { nodes } = buildDesktopNodes(input({ structure: structure(proc('p1', { name: 'npm test' })) }));
    const n = nodes[0];
    expect(nodeAccessibleName(n, null)).toBe('npm test, shell. Enter to open.');
    const failed = { ...n, lastFailure: { exit: 1, reason: 'exit' } } as RailNode;
    expect(nodeAccessibleName(failed, '4m')).toBe('npm test, shell, last command failed to run, exit 1, 4m. Enter to open.');
    const needs = { ...n, status: 'needs', hostLabel: 'devbox' } as RailNode;
    expect(nodeAccessibleName(needs, 'now')).toBe('npm test, shell, needs you, on devbox. Enter to open.');
  });

  it('a blocked child is aged from when it started waiting', () => {
    const { nodes } = buildDesktopNodes(input({ structure: structure(proc('p1')) }));
    const base = nodes[0];
    expect(nodeSince({ ...base, status: 'needs', blockedSince: 50, startedAt: 10 } as RailNode)).toBe(50);
    expect(nodeSince({ ...base, status: 'working', blockedSince: 50, startedAt: 10 } as RailNode)).toBe(10);
  });
});

describe('stalled is drawn, not stored (§2.4)', () => {
  const now = 10_000_000;
  it('draws a working leaf stalled when, and only when, the daemon says it has gone quiet', () => {
    expect(liveLeafOrb('working', { since: now - 60_000, why: 'no tool or subagent is running' })).toBe('stalled');
    expect(isStalled('working', { since: now - 60_000 })).toBe(true);
    expect(liveLeafOrb('working', null)).toBe('working');
    expect(liveLeafOrb('working', undefined)).toBe('working');
  });
  it('never calls a leaf that is not working stalled', () => {
    expect(liveLeafOrb('needs', { since: 0 })).toBe('needs');
    expect(liveLeafOrb('quiet', { since: 0 })).toBeNull();
  });
  it('says how long it has been quiet, from the daemon\'s last sign of life', () => {
    expect(stalledWord({ since: now - 12 * 60_000 }, now)).toBe('no output for 12m');
    expect(stalledWord({ since: now - 20_000 }, now)).toBe('no output for a while');
  });
});

describe('one orb and one tone per leaf state (§7.5)', () => {
  it('maps every state to the orb the tile draws', () => {
    expect(LEAF_ORB).toEqual({
      needs: 'needs', working: 'working', quiet: null, done: 'done', failed: 'fail',
      exited: 'exit', lost: 'fail', disconnected: 'off', unverified: 'unv'
    });
  });
  it('tones lost like failed', () => {
    expect(LEAF_TONE.lost).toBe(LEAF_TONE.failed);
  });
  it('says why a leaf is lost only when it is', () => {
    expect(lostReason({ status: 'lost', interruption: 'daemon-restarted', facts: {} })).toBe('daemon restarted');
    expect(lostReason({ status: 'lost', facts: { interruption: 'daemon-restarted' } })).toBe('daemon restarted');
    expect(lostReason({ status: 'disconnected', interruption: 'daemon-restarted', facts: {} })).toBeNull();
  });
});
