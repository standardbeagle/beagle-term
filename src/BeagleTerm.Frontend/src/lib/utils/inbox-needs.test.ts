import { describe, expect, it } from 'vitest';
import { asksUser, putsQuestion, asRead, isCurrent, type Post } from '$lib/stores/post-model';
import type { Surface } from '$lib/stores/surfaces.svelte';
import type { AttentionItem, PlanHost } from '$lib/types/project-plan';
import { nextEligible, type InboxEntry, type InboxItem, type InboxLists, type InboxSection } from './inbox-items';
import { inboxNeeds } from './inbox-needs';
import { needsYouFrom, NOTHING_SEEN, waitKey, type AskedAttention, type NeedsYouList, type NeedsYouSources } from './needs-you-list';
import { questionsFrom } from './questions';

/** The Inbox over the one list, made as the window makes it: from its own rows, its posts and the daemons' lists. */

const AT = 1_000_000;
const iso = (ms: number) => new Date(ms).toISOString();

const wait = (over: Partial<AttentionItem>): AttentionItem => ({
  kind: 'question', title: 'Which one?', since: AT, key: null, project: null, guess: false, noticeId: null, surfaceId: null, itemId: null,
  number: null, url: null, readAt: null, owner: null, ...over
});
const by = (processId: string) => ({ processId, name: `agent ${processId}`, agent: 'claude' });
const at = (hostKey: string, needsYou: AttentionItem[], o: { total?: number; error?: string } = {}): PlanHost<AskedAttention> => ({
  hostKey, label: hostKey, kind: hostKey === 'local' ? 'local' : 'ssh', error: o.error ?? null, unsupported: false,
  result: { ask: 2, at: AT, daemonInstanceId: `daemon-${hostKey}`, needsYou, needsYouTotal: o.total ?? needsYou.length, forAgents: [], forAgentsTotal: 0, forAgentsAtLeast: false, terminalsNotPlaced: 0, projectsNotRead: 0 }
});

const post = (id: string, over: Partial<Post> = {}): Post => ({
  id, hostKey: 'local', projectKey: 'repo:/w/web', windowKey: 'local:local|/w/web', projectName: 'web', title: `post ${id}`, body: null, updatedAt: iso(AT),
  from: { processId: null, name: 'claude', agent: 'claude' }, surface: null, state: 'open', dismissedAt: null, resolved: null, pressed: null,
  readAt: null, cleared: false, answerable: true, kind: 'action', demand: null, key: null, category: null, summary: null, answer: null, round: null,
  snoozedUntil: null, snoozable: true,
  question: { options: [], recommended: [], multiple: false, freeText: true }, ...over
}) as unknown as Post;

const row = (key: string, section: InboxSection, item: Partial<InboxItem> & { kind: InboxItem['kind'] }, over: Partial<InboxEntry> = {}): InboxEntry =>
  ({ key, section, title: `row ${key}`, orb: section === 'needs' ? 'needs' : 'working', phrases: ['as it was'], where: ['Alpha'], since: AT, act: null, open: null,
    item: { key, ...item } as InboxItem, ...over });
const terminal = (id: string, section: InboxSection, over: Partial<InboxEntry> = {}) =>
  row(`thread:${id}`, section, { kind: 'thread', node: { kind: 'process', activityId: id, hostKey: 'local', facts: section === 'needs' ? { activity: 'needs-input' } : {} } as never }, { open: { act: 'open', ref: id } as never, ...over });
const ended = (id: string, outcome: 'asked' | 'finished') =>
  row(`outcome:${id}`, 'review', { kind: 'outcome', daemonProcessId: id, outcome }, { orb: outcome === 'asked' ? 'needs' : 'done' });
const notice = (id: string, section: InboxSection = 'needs') =>
  row(`project-notice:${id}`, section, { kind: 'project-notice', noticeId: id, windowKey: 'local:local|/w/web', action: section === 'needs' }, { phrases: ['needs you', 'claude'] });

const lists = (over: Partial<InboxLists>): InboxLists => ({ needs: [], review: [], working: [], noStatus: [], ...over });
/** The list the window makes of this. */
const listOf = (seen: InboxLists, hosts: PlanHost<AskedAttention>[], over: Partial<NeedsYouSources> = {}): NeedsYouList => needsYouFrom({
  hosts, stopped: new Set(), seen: NOTHING_SEEN, posts: [], hostOf: () => 'local', holds: () => null,
  held: questionsFrom({ posts: (over.posts ?? []).filter(asksUser), surfaces: [], needs: seen.needs, now: AT }), ...over
});
const shown = (seen: Partial<InboxLists>, hosts: PlanHost<AskedAttention>[], over: Partial<NeedsYouSources> = {}) => {
  const all = lists(seen);
  return inboxNeeds(all, listOf(all, hosts, over));
};
const keys = (entries: readonly InboxEntry[]) => entries.map((e) => e.key);

describe('terminals at the same account question', () => {
  it('have one card with the choices, and no row of their own anywhere', () => {
    const prompt = { id: 'q', question: 'This session belongs to another account', detail: [], choices: [{ index: 0, label: 'Exit Claude Code', note: null, title: null, effect: null }] };
    const asks = ['t1', 't2'].map((id) => wait({ kind: 'waiting', title: prompt.question, owner: by(id) }));
    const { lists: now, total } = shown({ needs: [terminal('t1', 'needs'), terminal('t2', 'needs'), terminal('t3', 'needs')] },
      [at('local', [...asks, wait({ kind: 'waiting', owner: by('t3') })])], { accountPrompt: (id) => (id === 't3' ? undefined : prompt) });
    expect(total).toBe(2);
    expect(now.needs).toHaveLength(2);
    const card = now.needs.find((e) => e.account)!;
    expect(card.title).toBe(prompt.question);
    expect(card.phrases).toEqual(['needs you', '2 sessions', 'agent t1, agent t2']);
    expect(card.clear).toMatchObject({ act: 'clear-local' });
    expect([now.review, now.working, now.noStatus]).toEqual([[], [], []]);
  });
});

describe('what the Inbox lists under Needs you', () => {
  it('counts a chat that waits on its card once, as the card, and a permission it asks for as one of its own', () => {
    const chat = (cardAskerId?: string) => row('thread:agent:c1', 'needs', { kind: 'thread', node: { kind: 'agent', provider: 'acp', slotId: 'c1', ownerProcessId: null, facts: { chatBlockedOnUser: true }, ...(cardAskerId ? { cardAskerId } : {}) } as never });
    const from = { processId: 'acp-s1', name: 'demo-agent', agent: 'demo-agent' } as Post['from'];
    const count = (needs: InboxEntry[], posts: Post[]) => {
      const { lists: now, total } = shown({ needs }, [at('local', posts.map((p) => wait({ noticeId: p.id, owner: by('acp-s1') })))], { posts });
      return [total, keys(now.needs).sort()];
    };
    expect(count([chat('acp-s1'), notice('a')], [post('a', { from })])).toEqual([1, ['project-notice:a']]);
    expect(count([chat()], [])).toEqual([1, ['thread:agent:c1']]);
    // It asks for a permission while a card of its stands open that it does not wait on.
    expect(count([chat(), notice('a')], [post('a', { from })])).toEqual([2, ['project-notice:a', 'thread:agent:c1']]);
  });

  it('is the list, longest waiting first, and the badge, the rows and Ctrl+Alt+J agree', () => {
    const seen = lists({ needs: [terminal('t1', 'needs', { since: AT - 5 }), notice('a')] });
    const list = listOf(seen, [at('local', [
      wait({ itemId: 'b1', project: 'web', since: AT - 100, title: 'Which database?' }),
      wait({ kind: 'permission', owner: by('t1'), since: AT - 50 }),
      wait({ noticeId: 'a', since: AT - 10 })
    ])], { posts: [post('a')] });
    const { lists: now, counted, total } = inboxNeeds(seen, list);
    expect(keys(now.needs)).toEqual(['listed:local:b1', 'thread:t1', 'project-notice:a']);
    expect(counted).toBe(now.needs);
    expect(total).toBe(3);
    expect(total).toBe(list.total);
    const walk: string[] = [];
    for (let i = 0, on: string | null = null; i < total; i++) walk.push(on = nextEligible(counted, on)!.key);
    expect(walk).toEqual(keys(now.needs));
  });

  it('keeps the row the window has, with what can be done there', () => {
    const own = terminal('t1', 'needs', { clear: { act: 'clear-ask', daemonProcessId: 't1', ask: 3 }, ignore: { act: 'ignore', daemonProcessId: 't1', ignored: true } });
    const [r] = shown({ needs: [own] }, [at('local', [wait({ kind: 'permission', owner: by('t1') })])]).lists.needs;
    expect(r).toBe(own);
  });

  it('keeps it too for a terminal whose own card is listed beside its prompt', () => {
    const own = terminal('t1', 'needs', { ignore: { act: 'ignore', daemonProcessId: 't1', ignored: true } });
    const away = row('unplaced:t2', 'needs', { kind: 'unplaced', daemonProcessId: 't2', ask: null });
    const now = shown({ needs: [own, away, notice('a'), notice('b')] },
      [at('local', [wait({ noticeId: 'a', owner: by('t1') }), wait({ kind: 'permission', owner: by('t1'), since: AT + 1 }),
        wait({ noticeId: 'b', owner: by('t2'), since: AT + 2 }), wait({ kind: 'permission', owner: by('t2'), since: AT + 3 })])],
      { posts: [post('a', { from: by('t1') }), post('b', { from: by('t2') })] });
    expect(keys(now.lists.needs)).toEqual(['project-notice:a', 'thread:t1', 'project-notice:b', 'unplaced:t2']);
    expect(now.lists.needs[1].ignore).toEqual(own.ignore);
    expect(now.total).toBe(4);
  });

  it('keeps the row of a terminal another window holds, on no desktop here, when it waits beside its question', () => {
    const own = row('return:i', 'needs', { kind: 'return', interruptionId: 'i', reason: 'held-elsewhere', daemonProcessId: 't1' }, { act: { act: 'take-over', interruptionId: 'i' } });
    const now = shown({ needs: [own] }, [at('local', [wait({ noticeId: 'a', owner: by('t1') }), wait({ kind: 'waiting', owner: by('t1'), since: AT + 1 })])],
      { posts: [post('a', { from: by('t1') })] });
    expect(keys(now.lists.needs)).toEqual(['project-notice:a', 'return:i']);
    expect(now.lists.needs[1].act).toEqual(own.act);
    expect(now.total).toBe(2);
  });

  it('keeps Take over for a terminal that was waiting before another window took it', () => {
    const taken = row('return:i', 'needs', { kind: 'return', interruptionId: 'i', reason: 'held-elsewhere', daemonProcessId: 't1' });
    const needs = [terminal('t1', 'needs', { since: AT - 5 }), taken];
    const waits = wait({ kind: 'waiting', owner: by('t1'), since: AT - 5 });
    expect(keys(shown({ needs }, [at('local', [waits])]).lists.needs)).toEqual(['return:i']);
    const beside = shown({ needs }, [at('local', [wait({ noticeId: 'a', owner: by('t1'), since: AT - 9 }), waits])], { posts: [post('a', { from: by('t1') })] });
    expect(keys(beside.lists.needs)).toEqual(['project-notice:a', 'return:i']);
  });

  it('has a row for each of two questions on one card', () => {
    const surface = { id: 's1' } as Post['surface'];
    const own = row('surface:t1:s1', 'needs', { kind: 'surface', ownerProcessId: 't1', surfaceId: 's1' });
    const now = shown({ needs: [own] }, [at('local', [wait({ noticeId: 'a' }), wait({ noticeId: 'b', since: AT + 1 })])],
      { posts: [post('a', { surface, from: by('t1') }), post('b', { surface, from: by('t1') })] }).lists;
    expect(keys(now.needs)).toEqual(['surface:t1:s1', 'project-notice:b']);
  });

  it('has a row for what only its daemon knows: what it is, where, and how to get there', () => {
    const [r] = shown({}, [at('local', [wait({ itemId: 'b1', project: 'web', title: 'Which database?' })])]).lists.needs;
    expect(r).toMatchObject({ title: 'Which database?', phrases: ['question in a plan'], where: ['web'], orb: 'needs', section: 'needs' });
    expect(r.act).toMatchObject({ act: 'open-listed' });
  });

  it('says which are a guess, and which are the last word of a host that is silent now', () => {
    const phrases = (hosts: PlanHost<AskedAttention>[]) => shown({}, hosts).lists.needs[0].phrases.join(', ');
    expect(phrases([at('local', [wait({ kind: 'waiting', owner: by('t1'), guess: true })])])).toContain('a guess');
    expect(phrases([at('cellar', [wait({ itemId: 'b1' })], { error: 'no answer' })])).toContain('does not answer');
  });

  it('counts those a host does not list, and knows that they have no row', () => {
    const { lists: now, counted, total } = shown({}, [at('local', [wait({ itemId: 'b1' })], { total: 7 })]);
    expect([now.needs.length, counted.length, total]).toEqual([1, 1, 7]);
  });

  it('is what the window sees where nobody keeps a list', () => {
    const seen = lists({ needs: [terminal('t1', 'needs'), notice('a')], review: [ended('t2', 'finished')] });
    const now = inboxNeeds(seen, null);
    expect(now.lists).toBe(seen);
    expect(keys(now.counted)).toEqual(['thread:t1', 'project-notice:a']);
    expect(now.total).toBe(2);
  });
});

describe('every row can be put away', () => {
  const surface = row('surface:t3:s1', 'needs', { kind: 'surface', ownerProcessId: 't3', surfaceId: 's1' });
  const hosts = [at('local', [
    wait({ itemId: 'b1', project: 'web', title: 'Which database?' }), wait({ kind: 'waiting', owner: by('t1'), title: 'Import them?' }),
    wait({ surfaceId: 's1', owner: by('t3') }), wait({ noticeId: 'a' }), wait({ kind: 'outage', noticeId: 'n9' })
  ], { total: 7 })];
  const seen = { needs: [surface], working: [terminal('t1', 'working')] };

  it('and what has no way of its own is hidden here', () => {
    for (const r of shown(seen, hosts, { posts: [post('a')] }).lists.needs) expect(r.clear ?? r.dismiss, r.key).toBeTruthy();
  });

  it('then it is in no count, is told of, and its terminal keeps its row', () => {
    const before = shown(seen, hosts, { posts: [post('a')] });
    const away = before.lists.needs.flatMap((r) => (r.clear?.act === 'clear-local' ? [r.clear.askKey] : []));
    expect(away).toHaveLength(4);
    const list = listOf(lists(seen), hosts, { posts: [post('a')], isHidden: (k) => away.includes(k) });
    expect(list.hidden.map(waitKey).sort()).toEqual([...away].sort());
    const now = inboxNeeds(lists(seen), list);
    expect(keys(now.lists.needs)).toEqual(['project-notice:a']);
    // The two that the host counts and does not list still count.
    expect(now.total).toBe(3);
    expect(keys(now.lists.working)).toEqual(['thread:t1']);
  });

  it('and is not told of a second time: not on the card of its silent host, not as a turn to review', () => {
    const host = row('host:cellar', 'review', { kind: 'host', hostKey: 'cellar' }, { foldedNeeds: 1, foldedTerminals: ['t1'] });
    const all = lists({ review: [host, ended('t2', 'asked'), ended('t3', 'finished')] });
    const from = [at('cellar', [wait({ kind: 'waiting', owner: by('t1') })], { error: 'no answer' }), at('local', [wait({ owner: by('t2') })])];
    const now = inboxNeeds(all, listOf(all, from, { isHidden: () => true }));
    expect([now.total, keys(now.lists.review)]).toEqual([0, ['host:cellar', 'outcome:t3']]);
    expect(now.lists.review[0].foldedNeeds).toBeUndefined();
  });

  it('asked anew it shows again', () => {
    const [first] = shown({}, [at('local', [wait({ itemId: 'b1' })])]).lists.needs;
    const key = first.clear?.act === 'clear-local' ? first.clear.askKey : '';
    const again = (over: Partial<AttentionItem>) => listOf(lists({}), [at('local', [wait({ itemId: 'b1', ...over })])], { isHidden: (k) => k === key }).total;
    expect([again({}), again({ since: AT + 1 }), again({ title: 'Which region?' })]).toEqual([0, 1, 1]);
  });
});

describe('a terminal stands in one section', () => {
  it('leaves Working when its daemon says it waits, and keeps its name and where it is', () => {
    const now = shown({ working: [terminal('t1', 'working', { title: 'Ship the migration' }), terminal('t2', 'working')] },
      [at('local', [wait({ kind: 'waiting', owner: by('t1'), title: 'Run it on staging?' })])]).lists;
    expect(keys(now.working)).toEqual(['thread:t2']);
    expect(now.needs).toHaveLength(1);
    expect(now.needs[0]).toMatchObject({ title: 'Ship the migration', where: ['Alpha'], open: { act: 'open' } });
    expect(now.needs[0].phrases[0]).toBe('Run it on staging?');
  });

  it('leaves the others when another window holds it, whatever it does there', () => {
    const taken = row('return:i', 'needs', { kind: 'return', interruptionId: 'i', reason: 'held-elsewhere', daemonProcessId: 't1' });
    const now = shown({ needs: [taken], working: [terminal('t1', 'working'), terminal('t2', 'working')], review: [ended('t1', 'finished')], noStatus: [terminal('t1', 'no-status')] },
      [at('local', [])]).lists;
    expect([now.needs, now.working, now.review, now.noStatus].map(keys)).toEqual([['return:i'], ['thread:t2'], [], []]);
  });

  it('stands under To review, not counted, when another window holds it and its own question is listed: Take over stays', () => {
    const taken = row('return:i', 'needs', { kind: 'return', interruptionId: 'i', reason: 'held-elsewhere', daemonProcessId: 't1' }, { act: { act: 'take-over', interruptionId: 'i' } });
    const posts = [post('a', { from: by('t1') as never })];
    const { lists: now, counted, total } = shown({ needs: [taken], working: [terminal('t1', 'working'), terminal('t2', 'working')] },
      [at('local', [wait({ noticeId: 'a', owner: by('t1') })])], { posts });
    expect([now.needs, now.review, now.working].map(keys)).toEqual([['project-notice:a'], ['return:i'], ['thread:t2']]);
    expect(now.review[0]).toMatchObject({ section: 'review', act: { act: 'take-over' } });
    expect([counted.length, total]).toEqual([1, 1]);
    // With the question put away it is what waits again.
    const after = shown({ needs: [taken] }, [at('local', [wait({ noticeId: 'a', owner: by('t1') })])], { posts: [post('a', { from: by('t1') as never, cleared: true })] });
    expect([after.lists.needs, after.lists.review].map(keys)).toEqual([['return:i'], []]);
  });

  it('leaves No status too', () => {
    const now = shown({ noStatus: [terminal('t1', 'no-status')] }, [at('local', [wait({ kind: 'waiting', owner: by('t1') })])]).lists;
    expect([now.needs.length, now.noStatus.length]).toEqual([1, 0]);
  });

  it('a turn that ended on a question moves from To review with its own row; one that just finished stays', () => {
    const now = shown({ review: [ended('t1', 'asked'), ended('t2', 'finished')] }, [at('local', [wait({ owner: by('t1') })])]).lists;
    expect(keys(now.needs)).toEqual(['outcome:t1']);
    expect(now.needs[0].section).toBe('needs');
    expect(keys(now.review)).toEqual(['outcome:t2']);
  });

  it('stays in Working while a card of its agent waits: that is about the card', () => {
    const now = shown({ working: [terminal('t1', 'working')], needs: [notice('a')] },
      [at('local', [wait({ noticeId: 'a', owner: by('t1') })])], { posts: [post('a', { from: { ...by('t1') } as never })] }).lists;
    expect(keys(now.needs)).toEqual(['project-notice:a']);
    expect(keys(now.working)).toEqual(['thread:t1']);
  });
});

describe('a message', () => {
  it('that wants something done and asks nothing stays in the Inbox, under To review, and is not counted', () => {
    const crashed = notice('n1');
    const { lists: now, total } = shown({ needs: [crashed], review: [{ ...ended('t2', 'finished'), since: AT - 10 }] }, [at('local', [])],
      { posts: [post('n1', { question: null, title: 'The nightly crashed', from: by('t1') })] });
    expect(total).toBe(0);
    expect(now.needs).toEqual([]);
    expect(keys(now.review)).toEqual(['project-notice:n1', 'outcome:t2']);
    expect(now.review[0]).toMatchObject({ section: 'review', orb: 'unv', title: crashed.title });
    expect(now.review[0].phrases).toEqual(['something to do', 'claude']);
  });

  it('that asks nothing stays on the side panel\'s list of messages, read or not, until it is dismissed', () => {
    const crashed = post('n1', { question: null, title: 'The nightly crashed', from: by('t1') });
    expect(asksUser(crashed)).toBe(false);
    // Its reply box makes it no question for the panel; one in plain words is, opened or not.
    expect(putsQuestion({ ...crashed, answerable: true })).toBe(false);
    expect(putsQuestion({ ...crashed, kind: 'update', title: 'Shall I merge it?', answerable: true, readAt: iso(AT) })).toBe(true);
    expect(isCurrent(crashed)).toBe(true);
    expect(isCurrent({ ...crashed, readAt: iso(AT) })).toBe(true);
    // Clear takes it off the Inbox, not off its project's messages.
    expect(isCurrent({ ...crashed, readAt: iso(AT), cleared: true })).toBe(true);
    expect(isCurrent({ ...crashed, readAt: iso(AT), dismissedAt: iso(AT) })).toBe(false);
  });

  it('of BeagleTerm\'s own, or whose poster leaves the choice to the user, counts on a host without a list', () => {
    const tooOld: PlanHost<AskedAttention> = { ...at('cellar', []), result: null, error: 'too old', unsupported: true };
    const there = { hostKey: 'cellar', question: null, answerable: false };
    const now = shown({ needs: [notice('ours'), notice('choice'), notice('task')] }, [at('local', []), tooOld], { posts: [
      post('ours', { ...there, title: 'Trust this folder', category: 'beagleterm.trust' }), post('choice', { ...there, title: 'Deploy', demand: 'decide' }),
      post('task', { ...there, title: 'The nightly crashed', answerable: true })
    ] });
    expect(keys(now.lists.needs).sort()).toEqual(['project-notice:choice', 'project-notice:ours']);
    expect(keys(now.lists.review)).toEqual(['project-notice:task']);
    expect(now.total).toBe(2);
  });

  it('of BeagleTerm\'s own is judged as its daemon does (NeedsYou.OfOurs)', () => {
    const ours = (key: string, over: Partial<Post>) => asksUser(post('n', { question: null, answerable: false, kind: 'update', key: `beagleterm.server.${key}`, category: 'beagleterm.server', ...over }));
    const read = { readAt: iso(AT) };
    // Something was dropped once: over when it is read here.
    expect(ours('busy.input', { demand: 'blocked' })).toBe(false);
    // These end when their daemon takes them back, not by being read.
    expect([ours('addon.state.x', { demand: 'outcome' }), ours('addon.state.x', { demand: 'outcome', ...read })]).toEqual([true, true]);
    expect([ours('prompt.p1', { demand: 'blocked' }), ours('prompt.p1', { demand: 'blocked', ...read })]).toEqual([true, true]);
    // Any other counts until it is read.
    expect([ours('mail.given-up', { demand: 'blocked' }), ours('mail.given-up', { demand: 'blocked', ...read })]).toEqual([true, false]);
    expect(ours('upgraded', { demand: 'ambient' })).toBe(false);
  });

  it('that asks in plain words stays when it is opened, with a reply box or without, until it is put away', () => {
    for (const over of [{ answerable: true }, { answerable: false }]) {
      const asked = post('n1', { question: null, kind: 'update', title: 'Shall I merge it?', ...over });
      const opened = asRead(asked, iso(AT));
      expect([opened.cleared, asksUser(opened), isCurrent(opened)]).toEqual([false, true, true]);
      expect(asRead(opened, iso(AT), true).cleared).toBe(true);
    }
    expect(asRead(post('n2', { question: null, kind: 'update', title: 'Merged it', answerable: false }), iso(AT)).cleared).toBe(true);
  });

  it('about a broken add-on stays when it is opened, until it is put away or taken back', () => {
    const own = (key: string, over: Partial<Post> = {}) => post('n', { question: null, answerable: false, kind: 'update', key: `beagleterm.server.${key}`, category: 'beagleterm.server', demand: 'outcome', ...over });
    expect(asRead(own('addon.state.x'), iso(AT)).cleared).toBe(false);
    expect(asRead(own('addon.state.x'), iso(AT), true).cleared).toBe(true);
    expect(asRead(own('addon.state.x', { state: 'withdrawn' }), iso(AT)).cleared).toBe(true);
    // What only informs is done with once it was read.
    expect(asRead(own('upgraded'), iso(AT)).cleared).toBe(true);
  });

  it('that asks though it was listed under To review comes to Needs you, once', () => {
    const now = shown({ review: [notice('a', 'review')] }, [at('local', [wait({ noticeId: 'a' })])], { posts: [post('a')] }).lists;
    expect(keys(now.needs)).toEqual(['project-notice:a']);
    expect(now.review).toEqual([]);
  });

  it('that asks and has no row of the window\'s own gets one, to open and to put away', () => {
    const [r] = shown({}, [at('local', [wait({ noticeId: 'a' })])], { posts: [post('a')] }).lists.needs;
    expect(r).toMatchObject({ key: 'project-notice:a', open: { act: 'open-notices', noticeId: 'a' }, clear: { act: 'read-notice', noticeId: 'a' } });
  });

  it('that was put away is gone at once, also while its daemon\'s last list has it', () => {
    const { lists: now, total } = shown({}, [at('local', [wait({ noticeId: 'a' })])], { posts: [post('a', { cleared: true })] });
    expect([now.needs.length, now.review.length, total]).toEqual([0, 0, 0]);
  });
});

describe('a card of a host without posts', () => {
  it('keeps its row, and gets a plain one when the window has none', () => {
    const surface = { id: 's1', ownerProcessId: 't1', title: 'Review the plan' } as Surface;
    const own = row('surface:t1:s1', 'needs', { kind: 'surface', ownerProcessId: 't1', surfaceId: 's1' });
    const hosts = [at('local', [wait({ kind: 'decision', surfaceId: 's1', owner: by('t1') })])];
    const held = questionsFrom({ posts: [], surfaces: [{ surface, since: iso(AT) }], needs: [], now: AT });
    expect(shown({ needs: [own] }, hosts, { held }).lists.needs.map((e) => [e.key, e.item.kind])).toEqual([['surface:t1:s1', 'surface']]);
    expect(shown({}, hosts, { held }).lists.needs.map((e) => [e.key, e.item.kind])).toEqual([['surface:t1:s1', 'listed']]);
  });
});

describe('a host that is silent', () => {
  const card = row('host:cellar', 'review', { kind: 'host', hostKey: 'cellar' }, { foldedNeeds: 2, foldedTerminals: ['t8', 't9'] });

  const listing = (...ids: string[]) => [at('cellar', ids.map((id) => wait({ kind: 'waiting', owner: by(id) })), { error: 'no answer' })];

  it('is not said to have some waiting there when they are listed', () => {
    const now = shown({ review: [card] }, listing('t8', 't9')).lists;
    expect(now.needs).toHaveLength(2);
    expect(now.review[0].foldedNeeds).toBeUndefined();
  });

  it('says how many wait there that it had not listed when it went silent', () => {
    expect(shown({ review: [card] }, listing('t9')).lists.review[0].foldedNeeds).toBe(1);
  });

  it('nor one whose wait stands here as its question', () => {
    const p = post('a', { hostKey: 'cellar', from: by('t9') as never });
    const now = shown({ review: [{ ...card, foldedNeeds: 1, foldedTerminals: ['t9'] }] },
      [at('cellar', [wait({ noticeId: 'a', owner: by('t9') })], { error: 'no answer' })], { posts: [p] });
    expect(keys(now.lists.needs)).toEqual(['project-notice:a']);
    expect(now.lists.review[0].foldedNeeds).toBeUndefined();
  });

  it('is told the same on the card of a question about that host', () => {
    const asks = row('auth:r1', 'needs', { kind: 'request', request: 'credential', requestId: 'r1', hostKey: 'cellar' }, { foldedNeeds: 1, foldedTerminals: ['t9'] });
    const now = shown({ needs: [asks] }, listing('t9'));
    expect(now.lists.needs.find((e) => e.key === 'auth:r1')!.foldedNeeds).toBeUndefined();
    expect(now.counted).toBe(now.lists.needs);
  });

  it('says so while its last word is not known', () => {
    expect(shown({ review: [card] }, [at('local', [])]).lists.review[0].foldedNeeds).toBe(2);
  });
});
