import { parsePost, postSection } from '$lib/stores/post-model';
import { describe, expect, it } from 'vitest';
import { backgroundPhrase, buildInbox, eligibleOf, isEligible, MIN_TURN_MS, nextEligible, type InboxProjectNotice, type InboxReview, type InboxSources } from './inbox-items';
import { LEAF_ORB, type LeafStatus, type RailNode } from './rail-nodes';
import type { HostCell } from '$lib/stores/rail-cells';

const NOW = 1_000_000;

function node(over: Partial<RailNode> & { key: string; kind: RailNode['kind'] }): RailNode {
  const base = {
    desktopId: 'd1',
    hostKey: 'local',
    hostLabel: null,
    title: over.key,
    status: 'quiet',
    facts: {},
    project: { repoPath: null },
    activate: { to: 'process', desktopId: over.desktopId ?? 'd1', processId: 'p1' }
  };
  const byKind: Record<string, object> = {
    process: { processId: 'p1', tile: false, activityId: 'p1' },
    terminal: { executionId: 'e1', ownerProcessId: 'p1', pty: false, activityId: null },
    agent: { threadKey: over.key, slotId: 's1', provider: 'claude', ownerProcessId: 'p1' },
    task: { taskId: 't1', worker: 'live' },
    panel: { panelId: 'w1', repoPath: '/r' }
  };
  return { ...base, ...byKind[over.kind], ...over } as RailNode;
}

const host = (state: HostCell['state'], over: Partial<HostCell> = {}): HostCell => ({
  state,
  attempt: null,
  maxAttempts: null,
  olderServer: false,
  failureReason: null,
  error: null,
  stageMessage: null,
  ...over
});

function sources(over: Partial<InboxSources> & { nodes?: Record<string, RailNode[]> } = {}): InboxSources {
  const nodes = over.nodes ?? {};
  return {
    desktops: [{ id: 'd1', name: 'api-server' }, { id: 'd2', name: 'web' }],
    nodesOf: (id) => nodes[id] ?? [],
    credentials: [],
    credentialDialogOpen: true,
    replaces: [],
    replaceDialogOpen: true,
    hosts: [],
    unowned: [],
    daemonStops: [],
    returnedAt: (_k, fallback) => fallback,
    now: NOW,
    ...over
  };
}

describe('a waiting terminal on no desktop', () => {
  const waiting = { daemonProcessId: 'dp-7', title: 'claude', hostKey: 'local', hostLabel: null, ask: 'Trust this folder?', since: NOW - 60_000 };

  it('is listed in Needs you, and its button opens its terminal', () => {
    const { needs } = buildInbox(sources({ unplaced: [waiting] }));
    expect(needs).toHaveLength(1);
    const act = { act: 'show-terminal', daemonProcessId: 'dp-7' };
    expect(needs[0]).toMatchObject({ key: 'unplaced:dp-7', title: 'claude', orb: 'needs', since: NOW - 60_000, act, open: act, phrases: ['waiting on you', 'not on a desktop'] });
    expect(needs[0].item).toMatchObject({ kind: 'unplaced', ask: 'Trust this folder?' });
    expect(isEligible(needs[0])).toBe(true);
  });

  it('names the host when it is another one', () => {
    const { needs } = buildInbox(sources({ unplaced: [{ ...waiting, hostKey: 'ssh:box', hostLabel: 'box' }] }));
    expect(needs[0].where).toEqual(['box']);
  });

  it('is cleared by the ask its daemon named, and can be ignored', () => {
    const { needs } = buildInbox(sources({ unplaced: [{ ...waiting, askId: 42 }] }));
    expect(needs[0].clear).toEqual({ act: 'clear-ask', daemonProcessId: 'dp-7', ask: 42 });
    expect(needs[0].ignore).toEqual({ act: 'ignore', daemonProcessId: 'dp-7', ignored: true });
  });
});

describe('clearing what needs you', () => {
  const needs = (over: Partial<RailNode> & { key: string; kind: RailNode['kind'] }) =>
    buildInbox(sources({ nodes: { d1: [node({ status: 'needs', ...over })] }, askOf: (id) => (id === 'pty-1' ? 9 : null) })).needs[0];

  it('a terminal on a desktop is cleared by its daemon, by the ask it is on', () => {
    const card = needs({ key: 'terminal:e1', kind: 'terminal', pty: true, activityId: 'pty-1' } as Partial<RailNode> & { key: string; kind: 'terminal' });
    expect(card.clear).toEqual({ act: 'clear-ask', daemonProcessId: 'pty-1', ask: 9 });
    expect(card.ignore).toEqual({ act: 'ignore', daemonProcessId: 'pty-1', ignored: true });
  });

  it('a chat is cleared in this window by its own ask, and has no Ignore', () => {
    const card = needs({ key: 'agent:a', kind: 'agent', askKey: 'chat:r1' } as Partial<RailNode> & { key: string; kind: 'agent' });
    expect(card.clear).toEqual({ act: 'clear-local', askKey: 'chat:r1' });
    expect(card.ignore).toBeUndefined();
  });

  it('a password or replace question cleared here is not listed; the others stay', () => {
    const credentials = [{ requestId: 'a1', prompt: 'Password' }, { requestId: 'a2', prompt: 'Password' }] as InboxSources['credentials'];
    const lists = buildInbox(sources({ credentials, isCleared: (key) => key === 'auth:a1' }));
    expect(lists.needs.map((e) => [e.key, e.clear])).toEqual([['auth:a2', { act: 'clear-local', askKey: 'auth:a2' }]]);
  });
});

describe('buildInbox', () => {
  it('lists a blocked agent in Needs you with its desktop, and nothing quiet', () => {
    const lists = buildInbox(sources({
      nodes: {
        d1: [
          node({ key: 'agent:a', kind: 'agent', title: 'fix the login redirect', status: 'needs', facts: { chatBlockedOnUser: true }, blockedSince: NOW - 60_000 }),
          node({ key: 'process:p1', kind: 'process', status: 'quiet' })
        ]
      }
    }));
    expect(lists.needs.map((e) => e.title)).toEqual(['fix the login redirect']);
    expect(lists.needs[0].where).toEqual(['api-server']);
    // The asker is named once: no trailing "· Claude".
    expect(lists.needs[0].phrases).toEqual(['Claude is waiting on you']);
    expect(lists.review).toEqual([]);
    expect(lists.working).toEqual([]);
  });

  it('orders Needs you by kind, then oldest first', () => {
    const lists = buildInbox(sources({
      nodes: {
        d1: [node({ key: 'process:p1', kind: 'process', status: 'needs', facts: { activity: 'needs-input' }, blockedSince: NOW - 900_000 })],
        d2: [
          node({ key: 'agent:new', kind: 'agent', desktopId: 'd2', status: 'needs', facts: { chatBlockedOnUser: true }, blockedSince: NOW - 10_000 }),
          node({ key: 'agent:old', kind: 'agent', desktopId: 'd2', status: 'needs', facts: { chatBlockedOnUser: true }, blockedSince: NOW - 20_000 })
        ]
      },
      credentials: [{ requestId: 'r1', prompt: 'Password:', connectionKey: 'u@devbox:22', hostLabel: 'devbox' }]
    }));
    expect(lists.needs.map((e) => e.key)).toEqual(['thread:agent:old', 'thread:agent:new', 'thread:process:p1', 'auth:r1']);
  });

  it('gives a terminal asking for input "Go to terminal", never an answer', () => {
    const lists = buildInbox(sources({
      nodes: { d1: [node({ key: 'process:p1', kind: 'process', status: 'needs', facts: { activity: 'needs-input' } })] }
    }));
    expect(lists.needs[0].act?.act).toBe('go-terminal');
    expect(lists.needs[0].open?.act).toBe('open');
  });

  it('lists a running terminal program the daemon cannot call busy, but not a shell at its prompt', () => {
    const old = NOW - MIN_TURN_MS;
    const devServer = node({ key: 'terminal:pty:x', kind: 'terminal', pty: true, startedAt: old, facts: { activity: 'unknown' } });
    const tile = node({ key: 'process:t1', kind: 'process', tile: true, facts: {} });
    const shellTile = node({ key: 'process:t2', kind: 'process', tile: true, facts: { activity: 'idle' } });
    const young = node({ key: 'terminal:pty:y', kind: 'terminal', pty: true, startedAt: NOW - 1000 });
    const plainShell = node({ key: 'process:p9', kind: 'process', tile: false });
    const lists = buildInbox(sources({ nodes: { d1: [devServer, tile, shellTile, young, plainShell] } }));
    expect(lists.working.map((e) => e.key)).toEqual(['thread:terminal:pty:x', 'thread:process:t1']);
    expect(lists.working[0].phrases[0]).toBe('running');
    // Its own mark: alive, not busy. The working arc stays for work the daemon can vouch for.
    expect(lists.working.map((e) => e.orb)).toEqual(['running', 'running']);
  });

  it('lists a working turn only after MIN_TURN_MS, and never the shell it runs in', () => {
    const shell = node({ key: 'process:p1', kind: 'process', status: 'working' });
    const young = node({ key: 'terminal:e1', kind: 'terminal', status: 'working', startedAt: NOW - 1000 });
    expect(buildInbox(sources({ nodes: { d1: [shell, young] } })).working).toEqual([]);
    const old = node({ key: 'terminal:e1', kind: 'terminal', status: 'working', startedAt: NOW - MIN_TURN_MS });
    expect(buildInbox(sources({ nodes: { d1: [shell, old] } })).working.map((e) => e.key)).toEqual(['thread:terminal:e1']);
  });

  it('puts a lost or unverified node in To review, as that node and not a second row', () => {
    const lists = buildInbox(sources({
      nodes: {
        d1: [
          node({ key: 'terminal:e1', kind: 'terminal', status: 'lost', interruption: 'daemon-restarted' }),
          node({ key: 'agent:b', kind: 'agent', status: 'unverified', interruption: 'unverified' })
        ]
      }
    }));
    expect(lists.review.map((e) => e.key).sort()).toEqual(['thread:agent:b', 'thread:terminal:e1']);
    expect(lists.needs).toEqual([]);
  });

  it('orders To review by when each first appeared, newest first, and keeps that order', () => {
    const seen = new Map([['thread:terminal:a', 100], ['thread:terminal:b', 300]]);
    const lists = buildInbox(sources({
      nodes: {
        d1: [
          node({ key: 'terminal:a', kind: 'terminal', status: 'lost', interruption: 'daemon-restarted' }),
          node({ key: 'terminal:b', kind: 'terminal', status: 'lost', interruption: 'daemon-restarted' })
        ]
      },
      returnedAt: (k, f) => seen.get(k) ?? f
    }));
    expect(lists.review.map((e) => e.key)).toEqual(['thread:terminal:b', 'thread:terminal:a']);
  });

  it('folds threads on an unreachable host under one host card', () => {
    const lists = buildInbox(sources({
      nodes: {
        d1: [node({ key: 'agent:x', kind: 'agent', hostKey: 'u@prod-db:22', status: 'disconnected', facts: { chatBlockedOnUser: true } })],
        d2: [node({ key: 'process:q', kind: 'process', hostKey: 'u@prod-db:22', status: 'disconnected', desktopId: 'd2' })]
      },
      hosts: [{ key: 'u@prod-db:22', label: 'prod-db', cell: host('disconnected'), inUse: true }]
    }));
    expect(lists.needs).toEqual([]);
    expect(lists.review).toHaveLength(1);
    expect(lists.review[0]).toMatchObject({ key: 'host:u@prod-db:22', title: 'prod-db unreachable', foldedNeeds: 1 });
    expect(lists.review[0].act).toEqual({ act: 'reconnect', hostKey: 'u@prod-db:22' });
  });

  it('lists a reconnecting host in Working, and ignores hosts no open desktop uses', () => {
    const lists = buildInbox(sources({
      hosts: [
        { key: 'u@prod-db:22', label: 'prod-db', cell: host('reconnecting', { attempt: 3, maxAttempts: 5 }), inUse: true },
        { key: 'u@idle:22', label: 'idle', cell: host('failed'), inUse: false }
      ]
    }));
    expect(lists.working.map((e) => e.title)).toEqual(['Reconnecting to prod-db']);
    expect(lists.working[0].phrases).toEqual(['try 3 of 5']);
    expect(lists.review).toEqual([]);
  });

  it('one host, one card: a question beats the outage and carries its connection line', () => {
    const lists = buildInbox(sources({
      hosts: [{ key: 'u@staging:22', label: 'staging', cell: host('connecting'), inUse: true }],
      replaces: [{ requestId: 'q1', connectionKey: 'u@staging:22', hostLabel: 'staging', localVersion: '0.9.4', remoteVersion: '0.9.2', deadline: NOW + 38_000 }]
    }));
    expect(lists.working).toEqual([]);
    expect(lists.needs).toHaveLength(1);
    expect(lists.needs[0]).toMatchObject({ key: 'replace:q1', status: 'Dialog open', act: null, deadline: NOW + 38_000 });
    expect(lists.needs[0].hostLine).toEqual(['Connecting to staging']);
  });

  it('keeps an unanswered secret question per host, and none for a refused one', () => {
    const secrets = [
      { connectionKey: 'k1', name: 'B_KEY', denied: false, since: NOW - 5_000, ask: 'q1' },
      { connectionKey: 'k1', name: 'A_KEY', denied: false, since: NOW - 9_000, ask: 'q1' },
      { connectionKey: 'k2', name: 'A_KEY', denied: true, since: NOW, ask: 'q2' }
    ];
    const lists = buildInbox(sources({ secrets }));
    expect(lists.needs).toHaveLength(1);
    expect(lists.needs[0]).toMatchObject({
      key: 'secret:q1', title: 'Use 2 secrets?', since: NOW - 9_000,
      phrases: ['k1 is waiting', 'A_KEY, B_KEY'],
      act: { act: 'ask-secret', hostKey: 'k1' }
    });

    const single = buildInbox(sources({ secrets: secrets.slice(1, 2) }));
    expect(single.needs[0]).toMatchObject({ title: 'Use A_KEY?', phrases: ['k1 is waiting'], where: [] });

    const open = buildInbox(sources({ secrets, secretDialogs: ['k1'] }));
    expect(open.needs[0]).toMatchObject({ status: 'Dialog open', act: null });

    // Cleared is that question, also with one of its secrets answered elsewhere; the next question shows again.
    const isCleared = (k: string) => k === 'secret:q1';
    expect(buildInbox(sources({ secrets, isCleared })).needs).toEqual([]);
    expect(buildInbox(sources({ secrets: secrets.slice(1), isCleared })).needs).toEqual([]);
    expect(buildInbox(sources({ secrets: secrets.map((s) => ({ ...s, ask: 'q3' })), isCleared })).needs).toHaveLength(1);
  });

  it('offers Show dialog for a put-off replace question, and nothing while a password dialog is in front', () => {
    const put = buildInbox(sources({
      replaceDialogOpen: false,
      replaces: [{ requestId: 'q1', connectionKey: 'k', localVersion: '1', remoteVersion: '0' }]
    }));
    expect(put.needs[0].act).toEqual({ act: 'show-dialog', requestId: 'q1' });
    const behind = buildInbox(sources({
      replaceDialogOpen: false,
      credentials: [{ requestId: 'c1', prompt: 'Password:' }],
      replaces: [{ requestId: 'q1', connectionKey: 'k', localVersion: '1', remoteVersion: '0' }]
    }));
    const card = behind.needs.find((e) => e.key === 'replace:q1')!;
    expect(card.act).toBeNull();
    expect(card.status).toBe('Dialog open · waiting behind the password dialog');
  });

  it('names a credential card by host (B7), and says so when the host is unknown', () => {
    const lists = buildInbox(sources({
      credentials: [
        { requestId: 'c1', prompt: 'Password:', connectionKey: 'u@devbox:22', hostLabel: 'devbox' },
        { requestId: 'c2', prompt: 'Passphrase:' }
      ]
    }));
    expect(lists.needs.map((e) => [e.title, e.status, e.act])).toEqual([
      ['devbox needs a password', 'Authentication dialog open', null],
      ['A host is asking for a password', 'Waiting behind another password dialog', null]
    ]);
  });

  it('files one daemon-stopped notice per host and one older-server notice', () => {
    const lists = buildInbox(sources({
      daemonStops: [
        { id: 'i1', hostKey: 'u@devbox:22', hostLabel: 'devbox' },
        { id: 'i2', hostKey: 'u@devbox:22', hostLabel: 'devbox' }
      ],
      hosts: [{ key: 'u@staging:22', label: 'staging', cell: host('connected', { olderServer: true }), inUse: true }]
    }));
    expect(lists.review.map((e) => e.title).sort()).toEqual([
      'The session server on devbox was stopped',
      'staging'
    ]);
    expect(lists.review.find((e) => e.key.startsWith('notice:older'))?.act).toEqual({ act: 'replace-now', hostKey: 'u@staging:22' });
  });

  it('files the session servers stopped on several hosts as ONE notice naming them', () => {
    const lists = buildInbox(sources({
      daemonStops: [
        { id: 'i1', hostKey: 'u@devbox:22', hostLabel: 'devbox', at: 1 },
        { id: 'i2', hostKey: 'u@buildhost3:22', hostLabel: 'buildhost3', at: 2 },
        { id: 'i3', hostKey: 'u@devbox:22', hostLabel: 'devbox', at: 3 }
      ]
    }));
    expect(lists.review).toHaveLength(1);
    expect(lists.review[0]).toMatchObject({
      key: 'notice:daemon-stopped:*',
      title: 'The session servers on 2 hosts were stopped',
      phrases: ['stopped', 'buildhost3, devbox']
    });
  });

  it('files a burst of daemon-restart casualties as one row, keeping each unverified one with its Retry', () => {
    const lists = buildInbox(sources({
      unowned: [
        { id: 'u1', reason: 'daemon-restarted', what: 'terminal', at: 5 },
        { id: 'u2', reason: 'daemon-restarted', what: '/acp agent chat', at: 9 },
        { id: 'u3', reason: 'daemon-restarted', what: 'terminal', at: 7 },
        { id: 'u4', reason: 'unverified', what: 'terminal', at: 6 }
      ]
    }));
    expect(lists.review.map((e) => [e.title, e.act?.act ?? null])).toEqual([
      ['3 sessions lost', null],
      ['Terminal', 'retry']
    ]);
    expect(lists.review[0].phrases).toEqual(['lost', 'daemon restarted', '/acp agent chat, terminal']);
    expect(lists.review[0].item).toMatchObject({ kind: 'notice', notice: 'daemon-restarted', interruptionIds: ['u1', 'u2', 'u3'] });
  });

  it('lists an unclaimed interruption as a standalone return, with Retry when it can be verified again', () => {
    const lists = buildInbox(sources({
      unowned: [
        { id: 'u1', reason: 'unverified', what: 'terminal', at: 5 },
        { id: 'u2', reason: 'daemon-restarted', what: '/acp agent chat', at: 9 }
      ]
    }));
    expect(lists.review.map((e) => [e.title, e.act?.act ?? null])).toEqual([
      ['/acp agent chat', null],
      ['Terminal', 'retry']
    ]);
  });
});

/**
 * The state table: one meaning per leaf state, the same in the Inbox, on the rail row and on the
 * desktop tile. Orb and section per status; the words lead with the rail's state word.
 */
describe('review panels in the Inbox', () => {
  const ref = { to: 'process' as const, desktopId: 'd1', processId: 'p1' };
  const review = (over: Partial<InboxReview> = {}): InboxReview => ({
    ownerProcessId: 'dp-1', surfaceId: 'plan', title: 'Ship the migration?', asker: 'claude', project: 'app',
    desktopName: 'api-server', ref, since: NOW - 60_000,
    ...over
  });

  it('lists each one under Needs you: what asks, who, where, since when', () => {
    const [row] = buildInbox(sources({ reviews: [review()] })).needs;
    expect(row).toMatchObject({
      key: 'surface:dp-1:plan', section: 'needs', title: 'Ship the migration?', orb: 'needs',
      phrases: ['waiting for your answer', 'claude'], where: ['api-server', 'app'], since: NOW - 60_000
    });
    expect(row.act).toEqual({ act: 'open-review', ref, ownerProcessId: 'dp-1', surfaceId: 'plan' });
  });

  it('a question and the terminal waiting for its answer are one row, counted once; another wait keeps its own', () => {
    const terminal = node({ key: 'terminal:t1', kind: 'terminal', status: 'needs', activityId: 'dp-1', facts: { activity: 'needs-input' } } as never);
    const why = (words: string | undefined) => buildInbox(sources({
      nodes: { d1: [terminal] }, reviews: [review()], whyWaits: () => words
    })).needs.filter(isEligible).map((e) => e.item.kind).sort();
    expect(why('Waiting for your answer: Ship the migration?')).toEqual(['surface']);
    expect(why('Waiting for your answer: Ship the migration? \u00b7 2 shells running')).toEqual(['surface']);
    expect(why('Waiting for your answer: Ship the migration? And then?')).toEqual(['surface', 'thread']);
    expect(why('Do you want to proceed?')).toEqual(['surface', 'thread']);
    expect(why(undefined)).toEqual(['surface', 'thread']);

    const unplaced = { daemonProcessId: 'dp-1', title: 'claude', hostKey: 'local', hostLabel: null, ask: null, since: NOW } as never;
    expect(buildInbox(sources({ unplaced: [unplaced], reviews: [review()], whyWaits: () => 'Waiting for your answer: Ship the migration?' }))
      .needs.map((e) => e.item.kind)).toEqual(['surface']);
  });

  it('a question put away takes its terminal\'s wait for the answer with it, and no other wait', () => {
    const terminal = node({ key: 'terminal:t1', kind: 'terminal', status: 'needs', activityId: 'dp-1', facts: { activity: 'needs-input' } } as never);
    const rows = (why: string) => buildInbox(sources({ nodes: { d1: [terminal] }, questionsOf: () => ['Ship the migration?'], whyWaits: () => why })).needs.length;
    expect(rows('Waiting for your answer: Ship the migration?')).toBe(0);
    expect(rows('Do you want to proceed?')).toBe(1);
  });

  it('one that is a post is put away as the post', () => {
    const notice = { windowKey: 'w', noticeId: 'n1' };
    expect(buildInbox(sources({ reviews: [review({ notice })] })).needs[0].clear).toEqual({ act: 'read-notice', ...notice });
    expect(buildInbox(sources({ reviews: [review()] })).needs[0].clear).toBeUndefined();
  });

  it("an interview's button is Answer (the panel); its row still opens its terminal", () => {
    const [row] = buildInbox(sources({ reviews: [review({ interview: true, title: 'Questions' })] })).needs;
    expect(row.act).toEqual({ act: 'answer-interview', ownerProcessId: 'dp-1', surfaceId: 'plan' });
    expect(row.open).toEqual({ act: 'open-review', ref, ownerProcessId: 'dp-1', surfaceId: 'plan' });
  });

  it('still lists one whose terminal is on no open desktop', () => {
    const [row] = buildInbox(sources({ reviews: [review({ ref: null, desktopName: null, project: null, asker: null })] })).needs;
    expect(row.where).toEqual([]);
    expect(row.phrases).toEqual(['waiting for your answer']);
    expect(row.act).toMatchObject({ act: 'open-review', ref: null });
  });
});

describe('an open question in Needs you', () => {
  const asked = (id: string, since: number): InboxReview => ({
    ownerProcessId: 'dp-1', surfaceId: id, title: id, asker: null, project: null, desktopName: null, ref: null, since
  });

  it('is counted, and the jump to the next one goes to it, the oldest first', () => {
    const lists = buildInbox(sources({ reviews: [asked('newer', NOW - 1_000), asked('older', NOW - 9_000)] }));
    expect(lists.review).toEqual([]);
    expect(eligibleOf(lists).map((e) => e.title)).toEqual(['older', 'newer']);
    expect(nextEligible(lists, null)?.title).toBe('older');
  });
});

describe('project notices', () => {
  const notice = (over: Partial<InboxProjectNotice> = {}): InboxProjectNotice => ({
    id: 'n1', windowKey: 'origin:github.com/acme/app', projectName: 'app', kind: 'update',
    title: 'Build is green', from: 'claude · app', since: NOW - 30_000, ...over
  });

  it('an error an agent posted is drawn as a failure, not with the done tick', () => {
    const [failed, fine] = buildInbox(sources({ projectNotices: [notice({ severity: 'error', title: 'Deploy failed' }), notice({ id: 'n2', severity: 'info' })] })).review;
    expect(failed).toMatchObject({ orb: 'fail', phrases: ['failed', 'claude · app'] });
    expect(fine).toMatchObject({ orb: 'done', phrases: ['update', 'claude · app'] });
  });

  it('lists an update or an answer under To review, filed under its project; opening reads the queue', () => {
    const lists = buildInbox(sources({ projectNotices: [notice(), notice({ id: 'n2', kind: 'answer', title: 'Why it failed' })] }));
    expect(lists.needs).toEqual([]);
    expect(lists.review.map((r) => r.key)).toEqual(['project-notice:n1', 'project-notice:n2']);
    expect(lists.review[0]).toMatchObject({ title: 'Build is green', phrases: ['update', 'claude · app'], where: ['app'] });
    expect(lists.review[0].act).toEqual({ act: 'open-notices', windowKey: 'origin:github.com/acme/app', noticeId: 'n1' });
    expect(eligibleOf(lists)).toEqual([]);
  });

  it('lists an action notice under Needs you, and counts it', () => {
    const lists = buildInbox(sources({ projectNotices: [notice({ kind: 'action', title: 'Approve the deploy?' })] }));
    const [row] = lists.needs;
    expect(row).toMatchObject({ section: 'needs', orb: 'needs', phrases: ['needs you', 'claude · app'] });
    expect(isEligible(row)).toBe(true);
    expect(nextEligible(lists, null)?.key).toBe('project-notice:n1');
  });

  it("follows the poster's demand over its kind: ambient stays out, blocked asks, outcome is reviewed", () => {
    const lists = buildInbox(sources({ projectNotices: [
      notice({ id: 'quiet', kind: 'action', section: null, title: 'Disk 80% full' }),
      notice({ id: 'stop', kind: 'update', section: 'needs', title: 'Disk full: builds are failing' }),
      notice({ id: 'done', kind: 'action', section: 'review', title: 'Cleaned 4 GB' })
    ] }));
    expect(lists.needs.map((r) => r.key)).toEqual(['project-notice:stop']);
    expect(lists.needs[0]).toMatchObject({ orb: 'needs', phrases: ['needs you', 'claude · app'] });
    expect(lists.review.map((r) => r.key)).toEqual(['project-notice:done']);
  });
});

describe('postSection', () => {
  it('places a post by its demand, else by its kind', () => {
    expect(postSection({ kind: 'action', demand: 'ambient' })).toBeNull();
    expect(postSection({ kind: 'action', demand: 'outcome' })).toBe('review');
    expect(postSection({ kind: 'update', demand: 'decide' })).toBe('needs');
    expect(postSection({ kind: 'update', demand: 'blocked' })).toBe('needs');
    expect(postSection({ kind: 'action', demand: null })).toBe('needs');
    expect(postSection({ kind: 'answer', demand: null })).toBe('review');
  });

  it('reads scope and demand off the wire, and nothing it does not know', () => {
    const base = { id: 'n-1', projectKey: 'host:', projectName: 'buildhost', kind: 'update' };
    expect(parsePost({ ...base, scope: 'host', demand: 'ambient' }, 'h', 'sm')).toMatchObject({ scope: 'host', demand: 'ambient' });
    expect(parsePost({ ...base, scope: 'galaxy', demand: 'urgent' }, 'h', 'sm')).toMatchObject({ scope: 'project', demand: null });
  });
});

describe('the state table', () => {
  const row = (n: RailNode) => {
    const lists = buildInbox(sources({ nodes: { d1: [n] } }));
    const all = [...lists.needs, ...lists.review, ...lists.working];
    return all.length === 0 ? null : { section: all[0].section, orb: all[0].orb, phrases: all[0].phrases };
  };
  const old = NOW - MIN_TURN_MS - 1;

  it.each<[string, Partial<RailNode>, ReturnType<typeof row>]>([
    ['agent needs you', { status: 'needs', facts: { chatBlockedOnUser: true } },
      { section: 'needs', orb: 'needs', phrases: ['Claude is waiting on you'] }],
    ['agent held in another window', { status: 'needs', interruption: 'held-elsewhere', facts: { interruption: 'held-elsewhere' } },
      { section: 'needs', orb: 'needs', phrases: ['held in another window', 'Claude'] }],
    ['agent working', { status: 'working', startedAt: old },
      { section: 'working', orb: 'working', phrases: ['working', 'Claude'] }],
    ['agent lost', { status: 'lost', interruption: 'daemon-restarted' },
      { section: 'review', orb: 'fail', phrases: ['lost', 'daemon restarted', 'Claude'] }],
    ['agent unverified', { status: 'unverified', interruption: 'unverified' },
      { section: 'review', orb: 'unv', phrases: ["can't verify — may still be running", 'Claude'] }],
    // Disconnected threads fold into their host's card; ended turns file no row until 2b-ii.
    ['agent disconnected', { status: 'disconnected' }, null],
    ['agent quiet', { status: 'quiet' }, null],
    ['agent finished', { status: 'done' }, null],
    ['agent failed', { status: 'failed' }, null],
    ['agent exited', { status: 'exited' }, null]
  ])('%s', (_name, over, expected) => {
    expect(row(node({ key: 'agent:a', kind: 'agent', ...over }))).toEqual(expected);
  });

  it('draws every listed thread with its leaf orb, so the Inbox and the rail cannot disagree', () => {
    const listed: LeafStatus[] = ['needs', 'working', 'lost', 'unverified'];
    for (const status of listed) {
      const r = row(node({ key: 'terminal:e', kind: 'terminal', status, startedAt: old, facts: { activity: 'needs-input' } }));
      expect(r?.orb, status).toBe(LEAF_ORB[status]);
    }
  });

  it('draws lost as failed, never as disconnected (§7.5: failed / lost share the × square)', () => {
    expect(LEAF_ORB.lost).toBe('fail');
    expect(LEAF_ORB.lost).not.toBe(LEAF_ORB.disconnected);
    const lists = buildInbox(sources({ unowned: [{ id: 'u', reason: 'daemon-restarted', what: 'terminal', at: 1 }] }));
    expect(lists.review[0]).toMatchObject({ orb: 'fail', phrases: ['lost', 'daemon restarted'] });
  });

  it('words a terminal and a task as the rail does, naming each once', () => {
    expect(row(node({ key: 'terminal:e', kind: 'terminal', status: 'needs', facts: { activity: 'needs-input' } }))?.phrases)
      .toEqual(['terminal waits for input']);
    expect(row(node({ key: 'task:t', kind: 'task', status: 'needs', facts: { activity: 'needs-input' } }))?.phrases)
      .toEqual(['worker is waiting on you', 'task']);
    expect(row(node({ key: 'terminal:e', kind: 'terminal', status: 'lost', interruption: 'daemon-restarted' }))?.phrases)
      .toEqual(['lost', 'daemon restarted']);
  });

  it('leads a credential card with the host\'s own prompt, not the word "credential"', () => {
    const lists = buildInbox(sources({
      credentials: [{ requestId: 'c1', prompt: '[sudo] password for andy:' }, { requestId: 'c2', prompt: '' }]
    }));
    expect(lists.needs.map((e) => e.phrases)).toEqual([['[sudo] password for andy:'], ['password']]);
  });

  it('folds two or more older servers into one row with Replace all', () => {
    const lists = buildInbox(sources({
      hosts: [
        { key: 'u@buildhost2:22', label: 'buildhost2', cell: host('connected', { olderServer: true }), inUse: true },
        { key: 'u@ab:22', label: 'ab', cell: host('connected', { olderServer: true }), inUse: true },
        { key: 'u@c:22', label: 'c', cell: host('connected'), inUse: true }
      ]
    }));
    const rows = lists.review.filter((e) => e.key.startsWith('notice:older'));
    expect(rows).toHaveLength(1);
    expect(rows[0].title).toBe('2 hosts kept older servers');
    expect(rows[0].phrases).toEqual(['ab, buildhost2']);
    expect(rows[0].act).toEqual({ act: 'replace-all', hostKeys: ['u@ab:22', 'u@buildhost2:22'] });
  });

  it('lists a replace waiting for idle with what keeps it, and Keep older server — not as an older server to replace', () => {
    const lists = buildInbox(sources({
      hosts: [
        { key: 'u@hub:22', label: 'hub', cell: host('connected', { olderServer: true }), inUse: true },
        { key: 'u@ab:22', label: 'ab', cell: host('connected', { olderServer: true }), inUse: true }
      ],
      pendingReplaces: [{ hostKey: 'u@hub:22', working: 2, needsInput: 1 }]
    }));
    const waiting = lists.review.find((e) => e.key === 'notice:replace-when-idle:u@hub:22')!;
    expect(waiting.title).toBe('Drain: hub replaces its server when idle');
    expect(waiting.phrases).toEqual(['waiting on 2 working, 1 waiting for you', 'new terminals wait; running ones continue']);
    expect(waiting.act).toEqual({ act: 'keep-older', hostKey: 'u@hub:22' });
    // The other host is still offered on its own; the waiting one is not offered twice.
    const older = lists.review.filter((e) => e.key.startsWith('notice:older'));
    expect(older.map((e) => e.act)).toEqual([{ act: 'replace-now', hostKey: 'u@ab:22' }]);
  });

  it('shows each phase of Drain → Replace → Continue, with the held count, and offers Keep only while it drains', () => {
    const at = (phase: 'drain' | 'replace' | 'continue') => buildInbox(sources({
      hosts: [{ key: 'u@hub:22', label: 'hub', cell: host('connected', { olderServer: true }), inUse: true }],
      pendingReplaces: [{ hostKey: 'u@hub:22', working: 1, needsInput: 0, held: 3, phase }]
    })).review.find((e) => e.key === 'notice:replace-when-idle:u@hub:22')!;

    const drain = at('drain');
    expect(drain.phrases).toEqual(['waiting on 1 working', '3 terminals held', 'new terminals wait; running ones continue']);
    expect(drain.act).toEqual({ act: 'keep-older', hostKey: 'u@hub:22' });

    const replace = at('replace');
    expect(replace.title).toBe('Replace: hub is switching to the new server');
    expect(replace.phrases).toEqual(['3 terminals held']);
    expect(replace.act).toBeNull();

    const cont = at('continue');
    expect(cont.title).toBe('Continue: hub is on the new server');
    expect(cont.act).toBeNull();
  });

  it('names a single older server once: the title is the host, the meta line does not repeat it', () => {
    const lists = buildInbox(sources({
      hosts: [{ key: 'k', label: '100.64.0.10', cell: host('connected', { olderServer: true }), inUse: true }]
    }));
    expect(lists.review[0].title).toBe('100.64.0.10');
    expect(lists.review[0].where).toEqual([]);
  });

  it('draws an older-server notice as a check-this ring, not as an exited process', () => {
    const lists = buildInbox(sources({
      hosts: [{ key: 'k', label: 'staging', cell: host('connected', { olderServer: true }), inUse: true }]
    }));
    expect(lists.review[0].orb).toBe('unv');
    expect(lists.review[0].orb).not.toBe(LEAF_ORB.exited);
  });
});

describe('eligibility and the cursor', () => {
  const lists = buildInbox(sources({
    nodes: {
      d1: [
        node({ key: 'agent:a', kind: 'agent', status: 'needs', facts: { chatBlockedOnUser: true }, blockedSince: 1 }),
        node({ key: 'agent:b', kind: 'agent', status: 'needs', facts: { chatBlockedOnUser: true }, blockedSince: 2 }),
        node({ key: 'terminal:c', kind: 'terminal', status: 'lost', interruption: 'daemon-restarted' })
      ]
    }
  }));

  it('counts only blocked items', () => {
    expect(eligibleOf(lists).map((e) => e.key)).toEqual(['thread:agent:a', 'thread:agent:b']);
    expect(lists.review.every((e) => !isEligible(e))).toBe(true);
  });

  it('walks Needs you in order and wraps', () => {
    expect(nextEligible(lists, null)?.key).toBe('thread:agent:a');
    expect(nextEligible(lists, 'thread:agent:a')?.key).toBe('thread:agent:b');
    expect(nextEligible(lists, 'thread:agent:b')?.key).toBe('thread:agent:a');
    expect(nextEligible(lists, 'gone')?.key).toBe('thread:agent:a');
  });

  it('has nowhere to go with nothing blocked', () => {
    expect(nextEligible(buildInbox(sources()), null)).toBeUndefined();
  });
});

describe('ended turns', () => {
  const claude = (over: Partial<RailNode> = {}) =>
    node({ key: 'process:p1', kind: 'process', title: 'claude', activityId: 'dp-1', ...over } as Partial<RailNode> & { key: string; kind: 'process' });
  const outcome = (over: Partial<NonNullable<InboxSources['outcomes']>[number]> = {}) => ({
    daemonProcessId: 'dp-1', desktopId: 'd1', kind: 'finished' as const, about: null, said: 'Done. All 14 tests pass.', at: NOW - 5_000, ...over
  });

  it('an ignored terminal raises no question it ended on; what it finished is still listed', () => {
    const lists = (kind: 'asked' | 'finished') =>
      buildInbox(sources({ nodes: { d1: [claude()] }, outcomes: [outcome({ kind })], isIgnored: (id) => id === 'dp-1' }));
    expect(eligibleOf(lists('asked'))).toEqual([]);
    expect(lists('asked').review).toEqual([]);
    expect(lists('finished').review).toHaveLength(1);
  });

  it('lists a finished agent with what it said, and opening it settles it', () => {
    const lists = buildInbox(sources({ nodes: { d1: [claude()] }, outcomes: [outcome()] }));
    expect(lists.review).toHaveLength(1);
    const e = lists.review[0];
    expect(e.title).toBe('claude');
    expect(e.orb).toBe('done');
    expect(e.phrases).toEqual(['finished', 'Done. All 14 tests pass.']);
    expect(e.where).toEqual(['api-server']);
    expect(e.open).toEqual({ act: 'open', ref: claude().activate, settles: 'dp-1' });
    // Read, not blocked: it never counts toward the pulse.
    expect(eligibleOf(lists)).toEqual([]);
  });

  it('says asked, with the needs orb, when the turn ended on a question', () => {
    const lists = buildInbox(sources({
      nodes: { d1: [claude()] },
      outcomes: [outcome({ kind: 'asked', said: 'Want me to push it?', about: 'Inbox views' })]
    }));
    // As on the phone: the user's move, so it is listed and counted with the rest that is, and can be put away unanswered.
    expect(lists.review).toEqual([]);
    expect(eligibleOf(lists)).toHaveLength(1);
    expect(lists.needs[0]).toMatchObject({
      title: 'claude (Inbox views)', orb: 'needs', phrases: ['asked', 'Want me to push it?'], clear: { act: 'read-outcome', daemonProcessId: 'dp-1' }
    });
  });

  it('a turn that ended on the question its agent also posted is one row, the post', () => {
    const lists = buildInbox(sources({
      nodes: { d1: [claude()] }, outcomes: [outcome({ kind: 'asked', said: 'Which one?' })],
      projectNotices: [{ id: 'n1', windowKey: 'w', projectName: 'app', kind: 'action', section: 'needs', processId: 'dp-1', title: 'Which one?', from: null, since: NOW }]
    }));
    expect(lists.needs.map((e) => e.key)).toEqual(['project-notice:n1']);
  });

  it('says what still runs behind a finished turn', () => {
    const lists = buildInbox(sources({
      nodes: { d1: [claude()] },
      outcomes: [outcome()],
      backgroundOf: (id) => (id === 'dp-1' ? { agents: 0, shells: 1, monitors: 2 } : undefined)
    }));
    expect(lists.review[0].phrases).toEqual(['finished', 'Done. All 14 tests pass.', '1 shell, 2 monitors still running']);
  });

  it('lists a working agent\'s background agents under it, with what each waits on', () => {
    const subagents = [{ kind: 'general-purpose', doing: 'Core leftovers', waitingOn: '2 shells' }, { kind: 'Explore' }];
    const lists = buildInbox(sources({
      nodes: { d1: [claude({ status: 'working', tile: true } as Partial<RailNode>)] },
      backgroundOf: () => ({ agents: 2, shells: 2, monitors: 0, subagents })
    }));
    expect(lists.working[0].subagents).toEqual(subagents);
  });

  it('says what a working agent has running in the background', () => {
    const lists = buildInbox(sources({
      nodes: { d1: [claude({ status: 'working', tile: true } as Partial<RailNode>)] },
      backgroundOf: () => ({ agents: 2, shells: 7, monitors: 0 })
    }));
    expect(lists.working[0].phrases).toContain('2 subagents, 7 shells');
  });

  it('lists an agent paused on its own background work as working, never as finished', () => {
    const subagents = [{ kind: 'general-purpose', doing: 'Run the suites' }];
    const lists = buildInbox(sources({
      nodes: { d1: [claude({ status: 'working', tile: true } as Partial<RailNode>)] },
      // The daemon's turn-outcome is never set while it holds the turn; an old one is dropped too.
      outcomes: [outcome()],
      backgroundOf: () => ({ agents: 2, shells: 1, monitors: 0, subagents }),
      inBackground: (id) => id === 'dp-1'
    }));
    expect(lists.review).toEqual([]);
    expect(lists.needs).toEqual([]);
    const row = lists.working[0];
    expect(row.phrases).toEqual(['working', 'waiting on 2 subagents, 1 shell']);
    // The background orb (slow, dimmed): not the live turn's, and nothing for the pulse.
    expect(row.orb).toBe('background');
    expect(row.subagents).toEqual(subagents);
    expect(eligibleOf(lists)).toEqual([]);
  });

  it('says the footer\'s bare task count when that is all there is', () => {
    expect(backgroundPhrase({ agents: 0, shells: 0, monitors: 0, other: 9 })).toBe('9 background tasks');
    expect(backgroundPhrase({ agents: 6, shells: 0, monitors: 0, other: 3 })).toBe('6 subagents, 3 other tasks');
    expect(backgroundPhrase({ agents: 0, shells: 0, monitors: 0, subagents: [{ kind: 'a' }, { kind: 'b' }] })).toBe('2 subagents');
  });

  it('drops an outcome whose terminal is gone, or is working or asking again', () => {
    expect(buildInbox(sources({ nodes: { d1: [] }, outcomes: [outcome()] })).review).toEqual([]);
    expect(buildInbox(sources({ nodes: { d1: [claude({ status: 'working' })] }, outcomes: [outcome()] })).review).toEqual([]);
    expect(buildInbox(sources({ nodes: { d1: [claude({ status: 'needs' })] }, outcomes: [outcome()] })).review).toEqual([]);
    expect(buildInbox(sources({ nodes: { d1: [claude()] }, outcomes: [outcome({ desktopId: 'gone' })] })).review).toEqual([]);
  });
});

describe('a terminal the daemon names gets a card (docs/design/terminal-names.md)', () => {
  const claude = node({
    key: 'process:p1', kind: 'process', title: 'claude --dangerously-skip-permissions -c', activityId: 'dp-1', tile: true,
    status: 'working', startedAt: NOW - 20 * 60_000, hostKey: 'beagle@buildhost2:22', hostLabel: 'buildhost2'
  } as Partial<RailNode> & { key: string; kind: 'process' });
  const describeTerminal: InboxSources['describe'] = (id) => id === 'dp-1' ? {
    name: 'Fix the login flow', nameSource: 'title', commandLine: 'claude --dangerously-skip-permissions -c', agent: 'claude',
    project: { name: 'beagle-term' }, status: 'Running the tests', turnStartedAt: NOW - 12 * 60_000
  } : undefined;

  it('leads with its name, then project · agent, its activity, time on task, work and host', () => {
    const lists = buildInbox(sources({
      desktops: [{ id: 'd1', name: 'buildhost2' }],
      nodes: { d1: [claude] },
      describe: describeTerminal,
      backgroundOf: () => ({ agents: 0, shells: 6, monitors: 1 })
    }));
    const e = lists.working[0];
    expect(e.title).toBe('Fix the login flow');
    expect(e.card).toMatchObject({
      headline: 'Fix the login flow',
      context: 'beagle-term · Claude Code',
      said: 'Running the tests',
      onTask: 'on task 12m',
      work: '6 shells, 1 monitor',
      // Every card here is on one host: the host tells the user nothing, so no card names it.
      host: null,
      detail: 'claude --dangerously-skip-permissions -c'
    });
    // A desktop named after its host is the tooltip, never a second word for the same machine.
    expect(e.where).toEqual([]);
    expect(e.whereTitle).toBe('buildhost2');
  });

  it('keeps a desktop that says something the card does not', () => {
    const lists = buildInbox(sources({ nodes: { d1: [claude] }, describe: describeTerminal }));
    expect(lists.working[0].where).toEqual(['api-server']);
  });

  it('names an ended turn by the same name', () => {
    const lists = buildInbox(sources({
      nodes: { d1: [{ ...claude, status: 'quiet' }] },
      describe: describeTerminal,
      outcomes: [{ daemonProcessId: 'dp-1', desktopId: 'd1', kind: 'finished', about: null, said: 'Done.', at: NOW - 5_000 }]
    }));
    expect(lists.review[0].title).toBe('Fix the login flow');
    expect(lists.review[0].card?.context).toBe('beagle-term · Claude Code');
  });
});

describe('the Inbox names a card\'s host only when it tells the user something', () => {
  const at = (key: string, hostKey: string, activityId: string) => node({
    key, kind: 'process', activityId, tile: true, status: 'working', startedAt: NOW - 60_000, hostKey,
    hostLabel: hostKey === 'local' ? null : 'buildhost2'
  } as Partial<RailNode> & { key: string; kind: 'process' });
  const describeAll: InboxSources['describe'] = (id) => ({ name: `task ${id}`, nameSource: 'title', agent: 'claude', commandLine: 'claude' });

  it('a mixed list carries one alias chip on each remote card, none on this computer\'s', () => {
    const lists = buildInbox(sources({
      nodes: { d1: [at('process:a', 'local', 'dp-a'), at('process:b', 'beagle@buildhost2:22', 'dp-b')] },
      describe: describeAll
    }));
    const byTitle = Object.fromEntries(lists.working.map((e) => [e.title, e.card?.host ?? null]));
    expect(byTitle).toEqual({ 'task dp-a': null, 'task dp-b': 'buildhost2' });
  });

  it('a list on one remote host names no host at all', () => {
    const lists = buildInbox(sources({
      nodes: { d1: [at('process:a', 'beagle@buildhost2:22', 'dp-a'), at('process:b', 'beagle@buildhost2:22', 'dp-b')] },
      describe: describeAll
    }));
    expect(lists.working.map((e) => e.card?.host ?? null)).toEqual([null, null]);
  });
});

describe('a terminal held in another window', () => {
  const ref = { to: 'process' as const, desktopId: 'd1', processId: 'tile-1' };
  const describeHeld: InboxSources['describe'] = (id) => id === 'dp-9' ? {
    name: 'Fix the login flow', nameSource: 'title', commandLine: 'claude -c', agent: 'claude', project: { name: 'beagle-term' }
  } : undefined;

  it('is named by the shared descriptor, never just "Session", and offers Take over here, Open and Clear', () => {
    const lists = buildInbox(sources({
      describe: describeHeld,
      unowned: [{
        id: 'h1', reason: 'held-elsewhere', at: NOW - 60_000, sessionId: 'dp-9', hostKey: 'local',
        holderClientId: 'other-window', ref, desktopName: 'api-server', label: 'claude'
      }]
    }));
    const [card] = lists.needs;
    expect(card.title).toBe('Fix the login flow');
    expect(card.card?.context).toBe('beagle-term · Claude Code');
    expect(card.phrases[0]).toBe('held in another window');
    expect(card.where).toEqual(['api-server']);
    expect(card.act).toEqual({ act: 'take-over', interruptionId: 'h1' });
    expect(card.open).toEqual({ act: 'open', ref });
    expect(card.clear).toEqual({ act: 'dismiss', interruptionId: 'h1' });
    expect(card.dismiss).toBeUndefined();
    expect(isEligible(card)).toBe(true);
  });

  it('names a remote one\'s host on its card when the list spans hosts', () => {
    const lists = buildInbox(sources({
      describe: (id) => id === 'dp-1' ? { name: 'local work', nameSource: 'title', commandLine: 'claude', agent: 'claude' } : describeHeld!(id),
      hosts: [{ key: 'beagle@buildhost2:22', label: 'buildhost2', cell: host('connected'), inUse: true }],
      unowned: [{ id: 'h1', reason: 'held-elsewhere', sessionId: 'dp-9', hostKey: 'beagle@buildhost2:22', holderClientId: 'x' }],
      nodes: { d1: [node({ key: 'process:p1', kind: 'process', status: 'working', activityId: 'dp-1', tile: true } as Partial<RailNode> & { key: string; kind: 'process' })] }
    }));
    expect(lists.needs[0].card?.host).toBe('buildhost2');
  });

  it('before the daemon has described it, takes the pane\'s label and where it is; with no holder known it only opens', () => {
    const lists = buildInbox(sources({
      unowned: [{ id: 'h1', reason: 'held-elsewhere', what: 'session', sessionId: 'dp-9', hostKey: 'beagle@buildhost2:22', ref, desktopName: 'api-server', label: 'htop' }],
      hosts: [{ key: 'beagle@buildhost2:22', label: 'buildhost2', cell: host('connected'), inUse: true }]
    }));
    const [card] = lists.needs;
    expect(card.title).toBe('htop');
    expect(card.where).toEqual(['api-server', 'buildhost2']);
    expect(card.act).toEqual({ act: 'open', ref });
    expect(card.clear).toEqual({ act: 'dismiss', interruptionId: 'h1' });
    expect(card.dismiss).toBeUndefined();
  });
});

describe('an agent whose state the daemon does not know', () => {
  // The daemon's word for it is "No status" (ActivityWhy.cs). The Inbox listed it under Working as "running" while the
  // phone counted the same terminal as idle.
  const agent = (over: Partial<RailNode> = {}) => node({
    key: 'terminal:e1', kind: 'terminal', pty: true, activityId: 'pty-1', startedAt: NOW - 60 * 60_000, ...over
  } as Partial<RailNode> & { key: string; kind: 'terminal' });
  const noStatusOf = (id: string) => (id === 'pty-1' ? 'No status' : null);

  it('is under No status, never Working', () => {
    const lists = buildInbox(sources({ nodes: { d1: [agent()] }, noStatusOf }));
    expect(lists.working).toEqual([]);
    expect(lists.noStatus.map((e) => [e.section, e.orb, e.phrases[0]])).toEqual([['no-status', 'pending', 'No status']]);
  });

  it('keeps a dev server the daemon has no word for in Working', () => {
    const lists = buildInbox(sources({ nodes: { d1: [agent({ activityId: 'pty-2' } as Partial<RailNode>)] }, noStatusOf }));
    expect(lists.working).toHaveLength(1);
    expect(lists.noStatus).toEqual([]);
  });

  it('still needs you when it is asking', () => {
    const lists = buildInbox(sources({ nodes: { d1: [agent({ status: 'needs', blockedSince: NOW - 1000 })] }, noStatusOf }));
    expect(lists.needs).toHaveLength(1);
    expect(lists.noStatus).toEqual([]);
  });
});
