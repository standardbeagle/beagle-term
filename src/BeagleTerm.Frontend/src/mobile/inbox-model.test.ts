import { PROOF_NOTICE } from '$lib/utils/proof';
import { describe, it, expect } from 'vitest';
import { asRead, parsePost, type Post } from '$lib/stores/post-model';
import { askingPostsOf } from '$lib/utils/post-placement';
import {
  buildMobileInbox,
  dismissible,
  parseActivity,
  clearsByReading,
  hasPlaceFacts,
  postIsDone,
  postNeedsYou,
  postIsNotice,
  postIsToReview,
  rowKeyForRef,
  questionWaits,
  waitOf,
  projectMessageRows,
  splitMessageRows,
  unreadNotices,
  terminalName,
  ago,
  DONE_LIMIT,
  DONE_WINDOW_MS,
  type TerminalActivity
} from './inbox-model';

const NOW = Date.parse('2026-12-06T12:00:00Z');
const iso = (msAgo: number) => new Date(NOW - msAgo).toISOString();

function post(over: Record<string, unknown> = {}): Post {
  const p = parsePost(
    {
      id: 'n-1',
      projectKey: 'repo:demo',
      projectName: 'demo',
      kind: 'update',
      createdAt: iso(60_000),
      updatedAt: iso(60_000),
      state: 'open',
      from: { processId: 'p-claude', name: 'claude', agent: 'claude' },
      ...over
    },
    'local',
    'sm-1'
  );
  if (!p) throw new Error('bad fixture');
  return p;
}

/** A surface the agent waits on (`surface_ask`), as a post. */
const asked = (over: Record<string, unknown> = {}) =>
  post({
    title: 'Ship the migration?',
    answerable: true,
    surface: {
      id: 'rv-1',
      kind: 'markdown',
      data: { markdown: 'Ship it?' },
      actions: [
        { id: 'approve', label: 'Approve', style: 'primary', effect: { type: 'event' } },
        { id: 'reject', label: 'Reject', effect: { type: 'event' } }
      ]
    },
    ...over
  });

function act(over: Partial<TerminalActivity> = {}): TerminalActivity {
  return {
    processId: 'p-1',
    sessionManagerId: 'sm-1',
    hostKey: 'local',
    via: null,
    state: 'idle',
    background: false,
    evidence: null,
    title: null,
    agent: null,
    lastOutputAt: null,
    outcome: null,
    since: NOW - 30_000,
    project: null,
    ...over
  };
}

const build = (posts: Post[] = [], activity: TerminalActivity[] = []) =>
  buildMobileInbox({ posts, activity, hosts: [], now: NOW });

describe('buildMobileInbox', () => {
  it('lists what was put off by when it comes back, off Needs you, and its waiting terminal with it', () => {
    const off = (id: string, hours: number) => asked({
      id, cleared: true, needsYou: false, readAt: iso(0), snoozable: true, snoozedUntil: new Date(NOW + hours * 3_600_000).toISOString()
    });
    const waiting = act({ processId: 'p-claude', state: 'needs-input', evidence: 'Waiting for your answer: Ship the migration?' });
    const inbox = build([off('later', 20), off('soon', 1), asked({ id: 'here' })], [waiting]);
    expect(inbox.needs.map((r) => r.key)).toEqual(['post:here']);
    expect(inbox.snoozed.map((r) => [r.key, r.section])).toEqual([['post:soon', 'snoozed'], ['post:later', 'snoozed']]);
    expect(build([off('soon', 1)], [waiting]).needs).toEqual([]);
    const ended = act({ processId: 'p-claude', state: 'idle', outcome: { kind: 'asked', at: NOW, said: 'Ship the migration?' } });
    expect(build([off('soon', 1)], [ended]).needs).toEqual([]);
  });

  it('lists a question an agent waits on under Needs you, then under Done once answered', () => {
    expect(build([asked()]).needs.map((r) => r.key)).toEqual(['post:n-1']);

    const answered = asked({
      state: 'answered',
      answerable: false,
      updatedAt: iso(5_000),
      answer: { actionId: 'approve', label: 'Approve', via: 'event', at: iso(5_000) }
    });
    const inbox = build([answered]);
    expect(inbox.needs).toEqual([]);
    expect(inbox.done.map((r) => [r.key, r.at])).toEqual([['post:n-1', NOW - 5_000]]);
  });

  it('lists a question once: the asking terminal’s own needs-input is the same fact', () => {
    const inbox = build([asked()], [act({ processId: 'p-claude', state: 'needs-input', evidence: 'Waiting for your answer: Ship the migration?' })]);
    expect(inbox.needs.map((r) => r.key)).toEqual(['post:n-1']);
  });

  it('a question, new, opened or put away, stands for its own wait and for nothing else its terminal asks', () => {
    const waiting = (evidence: string) => act({ processId: 'p-claude', state: 'needs-input', evidence });
    const keys = (over: Record<string, unknown>, evidence: string) =>
      build([asked({ waits: 'new', ...over })], [waiting(evidence)]).needs.map((r) => r.key).sort();
    for (const over of [{ cleared: false }, { cleared: false, readAt: iso(1) }]) {
      expect(keys(over, 'Waiting for your answer: Ship the migration?')).toEqual(['post:n-1']);
      expect(keys(over, 'Overwrite it?')).toEqual(['post:n-1', 'term:p-claude']);
    }
    expect(keys({ cleared: true, readAt: iso(1) }, 'Waiting for your answer: Ship the migration?')).toEqual([]);
    expect(keys({ cleared: true, readAt: iso(1) }, 'Overwrite it?')).toEqual(['term:p-claude']);
  });

  it('a cleared question hides nothing its terminal asks later', () => {
    const waiting = act({ processId: 'p-claude', state: 'needs-input', evidence: 'Overwrite it?', attention: { ask: 6, cleared: false, ignored: false } });
    expect(build([asked({ readAt: iso(1), cleared: true })], [waiting]).needs.map((r) => r.key)).toEqual(['term:p-claude']);
  });

  it('lists what the daemon says needs the user, whatever kind of post it is', () => {
    expect(build([post({ kind: 'update', needsYou: true })]).needs).toHaveLength(1);
    expect(build([post({ kind: 'action', needsYou: false })]).needs).toEqual([]);
  });

  it('an agent that waits on a post that asks nothing is listed by its terminal', () => {
    const task = post({ kind: 'action', title: 'Sign in to GitHub', replyable: true, answerable: true, waits: 'new', needsYou: false });
    const waiting = act({ processId: 'p-claude', state: 'needs-input', evidence: 'Waiting for your answer: Sign in to GitHub' });
    expect(build([task], [waiting]).needs.map((r) => r.key)).toEqual(['term:p-claude']);
    expect(build([{ ...task, title: 'Signed in?', needsYou: true }], [{ ...waiting, evidence: 'Waiting for your answer: Signed in?' }]).needs.map((r) => r.key)).toEqual(['post:n-1']);
  });

  it('knows its terminal\'s wait for a question from another one', () => {
    const wait = (evidence: string, over: Partial<TerminalActivity> = {}) =>
      waitOf(asked(), act({ processId: 'p-claude', state: 'needs-input', evidence, attention: { ask: 5, cleared: false, ignored: false }, ...over }));
    expect(wait('Waiting for your answer: Ship the migration?')).toBe(5);
    expect(wait('Waiting for your answer: Ship the migration? · 2 shells running')).toBe(5);
    expect(wait('Waiting for your answer: Ship the migration? Really?')).toBeNull();
    expect(wait('Overwrite it?')).toBeNull();
    expect(wait('Waiting for your answer: Ship the migration?', { processId: 'p-other' })).toBeNull();
    expect(wait('Waiting for your answer: Ship the migration?', { attention: undefined })).toBeNull();
  });

  it('lists a terminal waiting at a prompt that nobody posted about', () => {
    const inbox = build([], [act({ processId: 'p-2', state: 'needs-input', evidence: 'Continue? [Y/n]' })]);
    expect(inbox.needs).toHaveLength(1);
    expect(inbox.needs[0]).toMatchObject({ kind: 'terminal', key: 'term:p-2', section: 'needs' });
  });

  it('puts a finished turn under Done and a turn that ended on a question under Needs you', () => {
    const finished = act({ processId: 'p-a', agent: 'claude', outcome: { at: NOW - 1_000, said: 'All tests pass.', kind: 'finished' } });
    const question = act({ processId: 'p-b', agent: 'claude', outcome: { at: NOW - 2_000, said: 'Commit it?', kind: 'asked' } });
    const inbox = build([], [finished, question]);
    expect(inbox.done.map((r) => [r.kind, r.key])).toEqual([['outcome', 'term:p-a']]);
    expect(inbox.needs.map((r) => [r.kind, r.key])).toEqual([['outcome', 'term:p-b']]);
    // The idle agent behind each outcome is not a third and fourth row.
    expect(inbox.idle).toEqual([]);
  });

  it('lists working terminals, marking the ones the daemon says went quiet (never by a timer, never background work)', () => {
    const live = act({ processId: 'p-live', state: 'working', lastOutputAt: NOW - 1_000 });
    const quiet = act({ processId: 'p-quiet', state: 'working', lastOutputAt: NOW - 60_000, quiet: { since: NOW - 60_000 } });
    // Old output with no quiet from the daemon is work in progress (a tool call, a build under it), never a stall.
    const silentButBusy = act({ processId: 'p-busy', state: 'working', lastOutputAt: NOW - 60 * 60_000 });
    const bg = act({ processId: 'p-bg', state: 'working', background: true, lastOutputAt: NOW - 600_000 });
    const rows = build([], [live, quiet, silentButBusy, bg]).working;
    const stalled = Object.fromEntries(rows.map((r) => [r.key, r.kind === 'terminal' && r.stalled]));
    expect(stalled).toEqual({ 'term:p-live': false, 'term:p-quiet': true, 'term:p-busy': false, 'term:p-bg': false });
  });

  it('lists an idle agent but not an idle shell', () => {
    const inbox = build([], [act({ processId: 'p-agent', agent: 'codex' }), act({ processId: 'p-shell' })]);
    expect(inbox.idle.map((r) => r.key)).toEqual(['term:p-agent']);
  });

  it('lists an agent whose state the daemon does not know, in a section of its own', () => {
    const inbox = build([], [act({ processId: 'p-agent', agent: 'codex', state: 'unknown' }), act({ processId: 'p-shell', state: 'unknown' })]);
    expect(inbox.noStatus.map((r) => r.key)).toEqual(['term:p-agent']);
    expect(inbox.idle).toEqual([]);
  });

  it('orders Needs you longest-waiting first and Done newest first, and bounds Done', () => {
    const older = asked({ id: 'n-old', createdAt: iso(600_000), from: { processId: 'a' } });
    const newer = asked({ id: 'n-new', createdAt: iso(10_000), from: { processId: 'b' } });
    expect(build([newer, older]).needs.map((r) => r.key)).toEqual(['post:n-old', 'post:n-new']);

    const many = Array.from({ length: DONE_LIMIT + 5 }, (_, i) =>
      post({ id: `n-${i}`, state: 'answered', question: { options: [] }, answer: { at: iso(i * 1000), via: 'event' } })
    );
    const done = build(many).done;
    expect(done).toHaveLength(DONE_LIMIT);
    expect(done[0].key).toBe('post:n-0');
  });

  it('drops Done older than a day', () => {
    const stale = post({ state: 'answered', question: { options: [] }, answer: { at: iso(DONE_WINDOW_MS + 60_000), via: 'event' } });
    expect(build([stale]).done).toEqual([]);
  });

  it('reports only the hosts it cannot reach', () => {
    const inbox = buildMobileInbox({
      posts: [],
      activity: [],
      now: NOW,
      hosts: [
        { sessionManagerId: 'a', hostKey: 'me@box:22', label: 'box', reachable: true, reason: null },
        { sessionManagerId: 'b', hostKey: 'me@prod:22', label: 'prod', reachable: false, reason: 'stopped' }
      ]
    });
    expect(inbox.unreachable.map((h) => h.label)).toEqual(['prod']);
  });
});

describe('postNeedsYou / postIsDone', () => {
  it('an unread decision needs you; read, it does not; wanting something done without asking never does', () => {
    expect(postNeedsYou(post({ kind: 'action', demand: 'decide' }))).toBe(true);
    expect(postNeedsYou(post({ kind: 'action', demand: 'decide', readAt: iso(1) }))).toBe(false);
    expect(postNeedsYou(post({ kind: 'action' }))).toBe(false);
    expect(postNeedsYou(post({ kind: 'update' }))).toBe(false);
  });

  it('a question or decision that was only opened, on any device, still needs you; what informs does not', () => {
    const opened = { readAt: iso(1), cleared: false };
    expect(postNeedsYou(asked(opened))).toBe(true);
    expect(postNeedsYou(post({ kind: 'action', demand: 'decide', ...opened }))).toBe(true);
    expect(postNeedsYou(post({ kind: 'update', title: 'Shall I merge it?', ...opened }))).toBe(true);
    expect(postNeedsYou(post({ kind: 'update', readAt: iso(1), cleared: true }))).toBe(false);
    const [row] = build([asked(opened)]).needs;
    expect([dismissible(row), clearsByReading(row)]).toEqual([true, true]);
    expect(postNeedsYou(asked({ readAt: iso(1), cleared: true }))).toBe(false);
  });

  it('a question cleared on any surface leaves Needs you unanswered, and stays findable and answerable', () => {
    const cleared = asked({ readAt: iso(1), cleared: true });
    expect([postNeedsYou(asked()), postNeedsYou(cleared)]).toEqual([true, false]);
    expect([postIsDone(cleared), postIsNotice(cleared), questionWaits(cleared)]).toEqual([false, true, true]);
    // Its terminal stays marked until it is answered, with nothing moving (question-waits.kdl); the push follows `readAt` (PushNotifierTests).
    const owner = [cleared.from.processId];
    expect([asked(), cleared].map((p) => askingPostsOf([p], owner).map((q) => q.waits))).toEqual([['new'], ['seen']]);
  });

  it("a console command's prompt needs you until it is answered (its host notice is an update, but blocked)", () => {
    const prompt = {
      kind: 'update', demand: 'blocked', category: 'beagleterm.server', key: `beagleterm.server.prompt.${'a'.repeat(32)}`,
      from: { processId: null, name: 'BeagleTerm', agent: null }
    };
    expect(postNeedsYou(post(prompt))).toBe(true);
    expect(postNeedsYou(post({ ...prompt, resolved: { reason: 'answered', at: iso(1) } }))).toBe(false);
    // Cleared here or in a window: read, not dismissed, so it stays answerable in its project's messages.
    const [row] = build([post(prompt)]).needs;
    expect([dismissible(row), clearsByReading(row)]).toEqual([true, true]);
    const cleared = post({ ...prompt, readAt: iso(1) });
    expect([postNeedsYou(cleared), postIsNotice(cleared)]).toEqual([false, true]);
    expect(postNeedsYou(post({ ...prompt, dismissedAt: iso(1), state: 'dismissed' }))).toBe(false);
  });

  it('a question nobody can answer any more is not asking (its poster is gone, or it was dismissed)', () => {
    expect(postNeedsYou(asked({ answerable: false }))).toBe(false);
    expect(postNeedsYou(asked({ resolved: { reason: 'poster-gone', at: iso(1) } }))).toBe(false);
    expect(postNeedsYou(asked({ dismissedAt: iso(1), state: 'dismissed' }))).toBe(false);
    expect(postIsDone(asked({ dismissedAt: iso(1), state: 'dismissed' }))).toBe(false);
  });
});

describe('parseActivity', () => {
  const row = (over: Record<string, unknown>) => ({ processId: 'p', state: 'idle', ...over });

  it('reads whether it is a service, and lets the daemon take that back', () => {
    const service = parseActivity(row({ service: true }), 5000)!;
    expect(service.service).toBe(true);
    expect(parseActivity(row({}), 6000, service)!.service).toBe(true);
    expect(parseActivity(row({ service: false }), 6000, service)!.service).toBeUndefined();
  });

  it('takes when a state began from the daemon, and keeps it when a later word does not know', () => {
    const first = parseActivity(row({ stateSince: 100 }), 5000)!;
    expect([first.since, first.stateSince]).toEqual([100, 100]);
    const lost = parseActivity(row({ stateSince: null }), 6000, first)!;
    expect([lost.since, lost.stateSince]).toEqual([100, 100]);
    // Another state: what is known of the last one says nothing of it.
    const next = parseActivity(row({ state: 'working', stateSince: null }), 7000, lost)!;
    expect([next.since, next.stateSince]).toEqual([7000, null]);
    // An older daemon says nothing: counted from when this page saw it, and not claimed as known.
    const old = parseActivity(row({}), 8000)!;
    expect([old.since, old.stateSince]).toEqual([8000, null]);
    // The page saw it first, then the daemon says when it was.
    expect(parseActivity(row({ stateSince: 200 }), 9000, old)!.since).toBe(200);
    // A plain shell nobody reads: its last output, not when it started.
    const shell = { state: 'unknown', agent: null, stateSince: 100, lastOutputAt: new Date(5000).toISOString() };
    expect(parseActivity(row(shell), 9000)!.since).toBe(5000);
    expect(parseActivity(row({ ...shell, agent: 'claude' }), 9000)!.since).toBe(100);
    const asked = { state: 'needs-input', stateSince: 100, attention: { ask: 1, cleared: true } };
    expect(parseActivity(row(asked), 9000)).toMatchObject({ state: 'idle', waitPutAway: true, since: 100 });
    expect(parseActivity(row({ ...asked, state: 'idle' }), 9000)!.waitPutAway).toBeUndefined();
  });

  it('keeps what a row shows, and when the state began', () => {
    const first = parseActivity({ processId: 'p', state: 'working', sessionManagerId: 'sm', agent: 'claude', title: 'Fix the build' }, 100);
    expect(first).toMatchObject({ processId: 'p', state: 'working', agent: 'claude', title: 'Fix the build', since: 100 });
    // Same state: `since` carries; a new state starts its own clock.
    expect(parseActivity({ processId: 'p', state: 'working' }, 200, first!)!.since).toBe(100);
    expect(parseActivity({ processId: 'p', state: 'needs-input' }, 300, first!)!.since).toBe(300);
  });

  it('reads a turn outcome, deciding its kind from what was said when an older daemon gives none', () => {
    expect(parseActivity({ processId: 'p', state: 'idle', outcome: { at: 5, said: 'Want me to commit?' } }, 0)!.outcome)
      .toEqual({ at: 5, said: 'Want me to commit?', kind: 'asked' });
    expect(parseActivity({ processId: 'p', state: 'idle', outcome: { at: 5, said: 'Done.', kind: 'finished' } }, 0)!.outcome!.kind)
      .toBe('finished');
  });

  it('marks background work only while working, and reads an unknown state as unknown', () => {
    expect(parseActivity({ processId: 'p', state: 'working', phase: 'background' }, 0)!.background).toBe(true);
    expect(parseActivity({ processId: 'p', state: 'idle', phase: 'background' }, 0)!.background).toBe(false);
    expect(parseActivity({ processId: 'p', state: 'sleeping' }, 0)!.state).toBe('unknown');
    expect(parseActivity({ state: 'idle' }, 0)).toBeNull();
  });
});

describe('words', () => {
  it('names a terminal by its title, else its agent', () => {
    expect(terminalName(act({ title: 'Fix login', agent: 'claude' }))).toBe('Fix login');
    expect(terminalName(act({ agent: 'claude' }))).toBe('Claude');
    expect(terminalName(act())).toBe('Terminal');
  });

  it('says how long ago, coarsely', () => {
    expect(ago(NOW - 10_000, NOW)).toBe('just now');
    expect(ago(NOW - 5 * 60_000, NOW)).toBe('5 min ago');
    expect(ago(NOW - 3 * 3_600_000, NOW)).toBe('3 h ago');
    expect(ago(NOW - 72 * 3_600_000, NOW)).toBe('3 d ago');
  });
});

describe('clearing rows', () => {
  it('a dismissed post has left Done, answered or not (the user cleared it, here or at the computer)', () => {
    const answered = asked({ state: 'answered', answerable: false, answer: { actionId: 'approve', label: 'Approve', via: 'event', at: iso(5_000) } });
    expect(postIsDone(answered)).toBe(true);
    const cleared = asked({ state: 'answered', answerable: false, answer: { actionId: 'approve', label: 'Approve', via: 'event', at: iso(5_000) }, dismissedAt: iso(1_000) });
    expect(postIsDone(cleared)).toBe(false);
    expect(build([cleared]).done).toEqual([]);
  });

  it('posts and ended turns can be cleared; live terminals and consent cards cannot', () => {
    const inbox = build(
      [asked(), post({ id: 'n-2', state: 'answered', question: { options: [] }, answer: { at: iso(1000), via: 'event' } })],
      [
        act({ processId: 'p-done', agent: 'claude', outcome: { at: NOW - 1000, said: 'Done.', kind: 'finished' } }),
        act({ processId: 'p-work', state: 'working' })
      ]
    );
    const byKey = Object.fromEntries([...inbox.needs, ...inbox.done, ...inbox.working].map((r) => [r.key, r]));
    expect(dismissible(byKey['post:n-1'])).toBe(true);
    expect(dismissible(byKey['post:n-2'])).toBe(true);
    expect(dismissible(byKey['term:p-done'])).toBe(true);
    expect(dismissible(byKey['term:p-work'])).toBe(false);
    const consent = buildMobileInbox({ posts: [], activity: [], hosts: [], now: NOW, consents: [
      { id: 'beagle-consent-1', ownerProcessId: 'p-1', title: null, markdown: null, hostKey: 'local', via: null, since: NOW }
    ] }).needs[0];
    expect(dismissible(consent)).toBe(false);
  });

  it('clearing a waiting question only reads it (its agent hears nothing); Done rows are dismissed', () => {
    const inbox = build(
      [asked(), post({ id: 'n-2', state: 'answered', question: { options: [] }, answer: { at: iso(1000), via: 'event' } })],
      [act({ processId: 'p-done', agent: 'claude', outcome: { at: NOW - 1000, said: 'Done.', kind: 'finished' } })]
    );
    expect(clearsByReading(inbox.needs[0])).toBe(true);
    for (const r of inbox.done) expect(clearsByReading(r)).toBe(false);
  });

  it('a listed terminal names its project; a push keeps what the listing said', () => {
    const listed = parseActivity({ processId: 'p-1', state: 'idle', project: { key: 'repo:/w/demo', name: 'demo' } }, NOW);
    expect(listed?.project).toEqual({ key: 'repo:/w/demo', name: 'demo', branch: null });
    const pushed = parseActivity({ processId: 'p-1', state: 'working' }, NOW, listed!);
    expect(pushed?.project).toEqual({ key: 'repo:/w/demo', name: 'demo', branch: null });
    expect(parseActivity({ processId: 'p-2', state: 'idle', project: { name: 'no key' } }, NOW)?.project).toBeNull();
  });

  it('a push names the project but not its branch: the listing\'s branch is kept', () => {
    const listed = parseActivity({ processId: 'p-1', state: 'idle', project: { key: 'k', name: 'web', branch: 'main' } }, NOW);
    const pushed = parseActivity({ processId: 'p-1', state: 'working', project: { key: 'k', name: 'web' } }, NOW, listed!);
    expect(pushed?.project).toEqual({ key: 'k', name: 'web', branch: 'main' });
    expect(hasPlaceFacts(pushed!)).toBe(true);
  });
});

describe('To review: messages that ask nothing', () => {
  const todo = (over: Record<string, unknown> = {}) => post({ id: 'n-todo', kind: 'action', title: 'Look at the new pictures', needsYou: false, ...over });
  const lists = (posts: Post[]) => {
    const inbox = buildMobileInbox({ posts, activity: [], hosts: [], now: NOW });
    return { needs: inbox.needs.map((r) => r.key), review: inbox.review.map((r) => r.key), done: inbox.done.map((r) => r.key) };
  };

  it('lists one that wants something done, with a project or without, and does not count it under Needs you', () => {
    for (const projectKey of ['repo:demo', 'host:']) {
      expect(lists([todo({ projectKey })]), projectKey).toEqual({ needs: [], review: ['post:n-todo'], done: [] });
    }
  });

  it('keeps it once read, until it is put away, pressed or taken back', () => {
    expect(lists([todo({ readAt: iso(1), cleared: false })]).review).toEqual(['post:n-todo']);
    expect(lists([todo({ readAt: iso(1), cleared: true })]).review).toEqual([]);
    expect(lists([todo({ dismissedAt: iso(1), state: 'dismissed' })]).review).toEqual([]);
    expect(lists([todo({ resolved: { reason: 'withdrawn', at: iso(1) } })])).toEqual({ needs: [], review: [], done: ['post:n-todo'] });
  });

  it('lists news only when no project’s sheet shows it, and never what is ambient', () => {
    expect(lists([post({ projectKey: 'host:' })]).review).toEqual(['post:n-1']);
    expect(lists([post()]).review).toEqual([]);
    expect(lists([post({ projectKey: 'host:', readAt: iso(1) })]).review).toEqual([]);
    expect(lists([post({ projectKey: 'host:', demand: 'ambient' })]).review).toEqual([]);
  });

  it('lists the proof of finished work, read or not, until the user answered it or put it away', () => {
    const proof = (over: Record<string, unknown> = {}) => lists([post({ category: PROOF_NOTICE, demand: 'outcome', ...over })]).review;
    expect(proof()).toEqual(['post:n-1']);
    expect(proof({ readAt: iso(1) })).toEqual(['post:n-1']);
    expect(proof({ resolved: { reason: 'proof-settled', at: iso(1) } })).toEqual([]);
    expect(proof({ dismissedAt: iso(1) })).toEqual([]);
    expect(proof({ readAt: iso(1), snoozedUntil: new Date(NOW + 60_000).toISOString() })).toEqual([]);
  });

  it('leaves a question where it was: under Needs you, and off the inbox once put away', () => {
    expect(lists([asked()])).toEqual({ needs: ['post:n-1'], review: [], done: [] });
    expect(lists([asked({ readAt: iso(1), cleared: true })])).toEqual({ needs: [], review: [], done: [] });
  });

  it('newest first, each can be cleared, and a notification finds its row', () => {
    const inbox = buildMobileInbox({ posts: [todo({ id: 'old', createdAt: iso(9_000) }), todo({ id: 'new', createdAt: iso(1_000) })], activity: [], hosts: [], now: NOW });
    expect(inbox.review.map((r) => r.key)).toEqual(['post:new', 'post:old']);
    expect(inbox.review.every(dismissible)).toBe(true);
    expect(rowKeyForRef('post:old', inbox)).toBe('post:old');
    expect(postIsToReview(inbox.review[0].kind === 'post' ? inbox.review[0].post : post())).toBe(true);
  });
});

describe('a project’s messages (the project sheet)', () => {
  const status = (id: string, over: Record<string, unknown> = {}) => post({ id, title: `Status ${id}`, ...over });

  it('lists the project’s notices read and unread, as the desktop’s project queue does', () => {
    const unread = status('s1', { updatedAt: iso(10_000) });
    const read = status('s2', { readAt: iso(5_000), updatedAt: iso(20_000) });
    const act = post({ id: 'a1', kind: 'action', demand: 'decide', title: 'Sign in' });
    const actRead = post({ id: 'a2', kind: 'action', demand: 'decide', readAt: iso(1_000) });
    const elsewhere = status('s3', { projectKey: 'repo:other' });
    const dismissed = status('s4', { dismissedAt: iso(1_000) });
    const all = [unread, read, act, actRead, elsewhere, dismissed];
    expect(all.map(postIsNotice)).toEqual([true, true, false, true, true, false]);

    const inbox = buildMobileInbox({ posts: all, activity: [], hosts: [], now: NOW });
    const rows = projectMessageRows(inbox, all, 'repo:demo', 'local');
    // Needs first (the unread call to act), then the notices newest first.
    expect(rows.map((r) => `${r.section}:${r.key}`)).toEqual(['needs:post:a1', 'notice:post:s1', 'notice:post:s2', 'notice:post:a2']);
    // Only the unread notices are what looking at it reads: never a call to act (its "Got it" is the user's).
    expect(unreadNotices(rows).map((p) => p.id)).toEqual(['s1']);
  });

  it('lists what is unread or needs the user; read posts are Earlier, but not from under the reader', () => {
    const all = [status('s1'), status('s2', { readAt: iso(5_000) }), post({ id: 'a2', kind: 'action', readAt: iso(1_000) })];
    const rows = projectMessageRows(buildMobileInbox({ posts: all, activity: [], hosts: [], now: NOW }), all, 'repo:demo', 'local');
    const split = (held: string[]) => {
      const s = splitMessageRows(rows, new Set(held));
      return [s.current.map((r) => r.key).sort(), s.earlier.map((r) => r.key)];
    };
    expect(split([])).toEqual([['post:a2', 'post:s1'], ['post:s2']]);
    expect(split(['post:s2'])).toEqual([['post:a2', 'post:s1', 'post:s2'], []]);
  });

  it('a notice read anywhere is read here: its row follows readAt, nothing else', () => {
    const before = [status('s1')];
    const after = [status('s1', { readAt: iso(0) })];
    const rowsOf = (posts: Post[]) => projectMessageRows(buildMobileInbox({ posts, activity: [], hosts: [], now: NOW }), posts, 'repo:demo', 'local');
    expect(unreadNotices(rowsOf(before))).toHaveLength(1);
    expect(rowsOf(after).map((r) => r.section)).toEqual(['notice']);
    expect(unreadNotices(rowsOf(after))).toHaveLength(0);
  });
});

describe('what only the user can do elsewhere', () => {
  const errand = (over: Record<string, unknown> = {}) => post({
    kind: 'action', demand: 'blocked', title: 'Sign in', needsYou: true, snoozable: true,
    errand: { url: 'https://example.com/sign-in', state: 'waiting', until: null, watched: false, said: null }, ...over
  });
  const ended = act({ processId: 'p-claude', outcome: { kind: 'asked', at: NOW, said: 'Which port?' } });
  const needs = (p: Post) => buildMobileInbox({ posts: [p], activity: [ended], hosts: [], now: NOW }).needs.map((r) => r.kind).sort();

  it('leaves its terminal\'s own question listed, put off or not', () => {
    expect(needs(errand())).toEqual(['outcome', 'post']);
    expect(needs(errand({ needsYou: false, snoozedUntil: iso(-3_600_000) }))).toEqual(['outcome']);
  });

  it('is only read by "Mark read" while it waits', () => {
    expect(asRead(errand(), iso(0), true)).toMatchObject({ needsYou: true, cleared: false, readAt: iso(0) });
    const over = errand({ errand: { url: 'https://example.com/sign-in', state: 'failed', until: null, watched: false, said: null } });
    expect(asRead(over, iso(0), true)).toMatchObject({ needsYou: false, cleared: true });
  });
});
