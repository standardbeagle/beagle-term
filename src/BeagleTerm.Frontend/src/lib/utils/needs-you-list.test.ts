import { describe, expect, it } from 'vitest';
import type { Post } from '$lib/stores/post-model';
import type { Surface } from '$lib/stores/surfaces.svelte';
import type { AttentionItem, PlanHost } from '$lib/types/project-plan';
import { scenes } from '$lib/components/plan/plan-fixtures';
import type { InboxEntry } from './inbox-items';
import type { ProjectPrompt } from '$lib/types/project-summary';
import { heldSignature, idsOf, look, needsYouFrom, NOTHING_SEEN, ownOrRead, waitKey, withNeedsYou, type AskedAttention, type NeedsYouSources, type Seen } from './needs-you-list';
import { mergeOverviews } from './project-plan';
import type { QuestionItem } from './questions';

const AT = 1_000_000;
/** The number of the ask every answer here came to. */
const ASK = 2;
const iso = (ms: number) => new Date(ms).toISOString();

const item = (over: Partial<AttentionItem>): AttentionItem => ({
  kind: 'question', title: 'Which one?', since: AT - 500, key: null, project: null, guess: false, noticeId: null, surfaceId: null, itemId: null,
  number: null, url: null, readAt: null, owner: null, ...over
});
const at = (hostKey: string, needsYou: AttentionItem[], o: { total?: number; error?: string } = {}): PlanHost<AskedAttention> => ({
  hostKey, label: hostKey, kind: 'ssh', error: o.error ?? null, unsupported: false,
  result: { ask: ASK, at: AT, daemonInstanceId: `daemon-${hostKey}`, needsYou, needsYouTotal: o.total ?? needsYou.length, forAgents: [], forAgentsTotal: 0, forAgentsAtLeast: false, terminalsNotPlaced: 0, projectsNotRead: 0 }
});
const tooOld = (hostKey: string): PlanHost<AskedAttention> => ({ hostKey, label: hostKey, kind: 'ssh', result: null, error: 'too old', unsupported: true });

const post = (id: string, over: Partial<Post> = {}): Post => ({
  id, hostKey: 'local', projectKey: 'repo:/w/web', windowKey: 'local:local|/w/web', projectName: 'web', title: `post ${id}`, updatedAt: iso(AT - 500),
  from: { processId: null, name: 'agent', agent: 'claude' }, surface: null, state: 'open', dismissedAt: null, resolved: null, pressed: null,
  readAt: null, answerable: true, ...over
}) as unknown as Post;
const heldPost = (p: Post): QuestionItem => ({
  kind: 'post', key: `post:${p.hostKey}:${p.id}`, since: Date.parse(p.updatedAt), title: p.title ?? '', asker: null, where: null, group: null, post: p
});
const heldSurface = (id: string, owner: string, since = AT - 500): QuestionItem => ({
  kind: 'surface', key: `surface:${owner}:${id}`, since, title: id, asker: null, where: null, group: null, surface: { id, ownerProcessId: owner } as Surface
});
function thread(id: string, o: { since?: number; hostKey?: string | null; facts?: object; node?: object } = {}): QuestionItem {
  const node = { kind: 'process', activityId: id, hostKey: o.hostKey === undefined ? 'local' : o.hostKey, facts: o.facts ?? {}, ...o.node };
  return {
    kind: 'thread', key: `thread:${id}`, since: o.since ?? AT * 2, title: `Allow ${id}?`, asker: null, where: 'Desktop 1', group: null,
    entry: { key: `thread:${id}`, since: o.since, item: { kind: 'thread', key: id, node } } as unknown as InboxEntry
  };
}
const dialog: QuestionItem = {
  kind: 'request', key: 'auth:r1', since: AT - 900, title: 'Password for cellar', asker: null, where: null, group: null,
  entry: { key: 'auth:r1', since: AT - 900, item: { kind: 'request' } } as unknown as InboxEntry
};

const none: Parameters<typeof idsOf>[0] = { prompts: [], posts: [], surfaces: [], held: [], turns: [] };
const from = (o: Partial<NeedsYouSources>) => needsYouFrom({ hosts: [], stopped: new Set(), seen: NOTHING_SEEN, posts: [], held: [], hostOf: () => null, holds: () => null, ...o });
const cameUp = (key: string, asks: number): Seen => ({ since: new Map([[key, asks]]), ended: new Map() });
const keys = (o: Partial<NeedsYouSources>) => from(o).waits.map((w) => w.question.key);

describe('needsYouFrom: terminals at the same account question', () => {
  const ask = (id: string, ...labels: string[]): ProjectPrompt => ({
    id: `q-${id}`, question: 'This session belongs to another account', detail: ['Started as    another account', `Logged in as  ${id}`],
    choices: labels.map((label, index) => ({ index, label, note: null, title: null, effect: null }))
  });
  const prompts: Record<string, ProjectPrompt> = {
    t1: ask('t1', 'Exit Claude Code', 'Change login'), t2: ask('t2', 'Exit Claude Code', 'Change login'), t3: ask('t3', 'Exit Claude Code')
  };
  const waiting = (id: string, since: number) => item({ kind: 'waiting', title: prompts[id]?.question ?? 'Go on?', since, owner: { processId: id, name: `agent ${id}`, agent: 'claude' } });
  const list = (over: Partial<NeedsYouSources> = {}) => from({
    hosts: [at('local', [waiting('t2', AT - 20), waiting('t1', AT - 40), waiting('t4', AT - 30)]), at('ssh:b', [waiting('t3', AT - 10)])],
    accountPrompt: (id) => prompts[id], ...over
  });

  it('are one wait, as long as the first waits, with what is true of all; other choices are another', () => {
    const { waits, total } = list();
    expect(total).toBe(3);
    expect(waits.map((w) => w.account?.terminals.map((t) => t.processId))).toEqual([['t1', 't2'], undefined, ['t3']]);
    expect(waits[0].question.since).toBe(AT - 40);
    expect(waits[0].account!.prompt.detail).toEqual(['Started as    another account']);
    expect(waits[0].account!.prompt.id).toBe('q-t1 q-t2');
  });

  it('are put away together', () => {
    const key = waitKey(list().waits[0]);
    const { waits, total, hidden } = list({ isHidden: (k) => k === key });
    expect([total, waits.length, hidden[0].account!.terminals.length]).toEqual([2, 2, 2]);
    // One more comes to the question: nobody put that one away.
    const later = list({ isHidden: (k) => k === key, accountPrompt: (id) => (id === 't4' ? ask('t4', 'Exit Claude Code', 'Change login') : prompts[id]) });
    expect(later.hidden).toEqual([]);
    expect(later.waits[0].account!.terminals).toHaveLength(3);
  });
});

describe('needsYouFrom: the daemon decides', () => {
  it('counts what a daemon lists and the window does not see: a question in a plan, an outage', () => {
    const list = from({ hosts: [at('local', [item({ itemId: 'b1', key: 'repo:/w/web', project: 'web' }), item({ kind: 'outage', noticeId: 'n9' })])] });
    expect(list.total).toBe(2);
    expect(list.waits.map((w) => w.question.kind)).toEqual(['listed', 'listed']);
    expect(list.waits.find((w) => w.item.itemId === 'b1')!.item.projectKey).toBe('local:local|/w/web');
  });

  it('does not count what its daemon was asked about and leaves out', () => {
    const p = post('a');
    expect(keys({ hosts: [at('local', [])], posts: [p], held: [heldPost(p), thread('t1', { since: AT - 1 })] })).toEqual([]);
  });

  it('counts one wait once, under the key the window has for it', () => {
    const p = post('a');
    const hosts = [at('local', [
      item({ noticeId: 'a' }), item({ surfaceId: 's1', owner: { processId: 't2', name: 'x', agent: null } }),
      item({ kind: 'permission', owner: { processId: 't1', name: 'y', agent: 'claude' } })
    ])];
    const held = [heldPost(p), heldSurface('s1', 't2'), thread('t1', { since: AT - 5 })];
    expect(keys({ hosts, posts: [p], held }).sort()).toEqual(['post:local:a', 'surface:t2:s1', 'thread:t1']);
  });

  it('counts a prompt beside the card of the same terminal, as the daemon does', () => {
    const p = post('a', { from: { processId: 't1', name: 'x', agent: null } });
    const hosts = [at('local', [item({ noticeId: 'a' }), item({ kind: 'permission', owner: { processId: 't1', name: 'x', agent: null } })])];
    expect(from({ hosts, posts: [p], held: [heldPost(p)] }).total).toBe(2);
  });

  it('adds those a host counts and does not list', () => {
    expect(from({ hosts: [at('local', [item({ itemId: 'b1' })], { total: 5 })] }).total).toBe(5);
  });

  it('keeps the last word of a host that is silent now, marked as old', () => {
    const [w] = from({ hosts: [at('cellar', [item({ itemId: 'b1' })], { error: 'no answer' })] }).waits;
    expect(w.item.old).toBe(true);
  });
});

describe('needsYouFrom: what the window adds', () => {
  it('its own dialogs, a chat\'s question and a terminal another window holds', () => {
    const held = [dialog, thread('c1', { since: AT - 1, node: { kind: 'agent' } }), thread('t1', { since: AT - 1, facts: { interruption: 'held-elsewhere' } })];
    const list = from({ hosts: [at('local', [])], held });
    expect(list.total).toBe(3);
    expect(list.waits.map((w) => w.item.heldKey)).toEqual(list.waits.map((w) => w.question.key));
  });

  it('a question that came after the daemon was asked, until it is asked again', () => {
    const p = post('new', { updatedAt: iso(AT + 5) });
    const shown = (asks: number) => keys({ hosts: [at('local', [])], posts: [p], held: [heldPost(p)], seen: cameUp('post:local:new', asks) });
    expect(shown(ASK)).toEqual(['post:local:new']);
    expect(shown(ASK - 1)).toEqual([]);
  });

  it('a terminal that waits for a secret\'s consent, which its daemon does not know of', () => {
    expect(keys({ hosts: [at('local', [])], held: [thread('t1')], holds: (id) => (id === 't1' ? 'q1' : null) })).toEqual(['thread:t1']);
  });

  it('a prompt beside the consent its terminal waits for', () => {
    const hosts = [at('local', [item({ kind: 'permission', owner: { processId: 't1', name: 'x', agent: null } })])];
    expect(keys({ hosts, held: [thread('t1')], holds: () => 'q1' }).sort()).toEqual(['listed:local:t1', 'thread:t1']);
  });

  it('one question about a host once, however many of its terminals wait for the answer', () => {
    const held = [thread('t1'), thread('t2'), thread('t3')];
    expect(keys({ hosts: [at('local', [])], held, holds: (id) => (id === 't3' ? 'q2' : 'q1') })).toEqual(['thread:t1', 'thread:t3']);
  });

  it('a terminal another window holds beside a question about its host', () => {
    const held = [thread('t1'), thread('t2', { facts: { interruption: 'held-elsewhere' } })];
    expect(keys({ hosts: [at('local', [])], held, holds: () => 'q1' })).toEqual(['thread:t1', 'thread:t2']);
  });

  it('counts a terminal once that another window holds and that is at a prompt', () => {
    const held = [thread('t1', { facts: { interruption: 'held-elsewhere' } })];
    const hosts = [at('local', [item({ kind: 'permission', owner: { processId: 't1', name: 'x', agent: null } })])];
    expect(keys({ hosts, held })).toEqual(['thread:t1']);
  });

  it('counts it once too when no desktop here shows it', () => {
    const entry = { key: 'return:i1', since: AT, item: { kind: 'return', key: 'return:i1', interruptionId: 'i1', reason: 'held-elsewhere', daemonProcessId: 't1' } } as unknown as InboxEntry;
    const held: QuestionItem[] = [{ kind: 'thread', key: 'return:i1', since: AT, title: 'x', asker: null, where: null, group: null, entry }];
    const hosts = [at('local', [item({ kind: 'permission', owner: { processId: 't1', name: 'x', agent: null } })])];
    expect(keys({ hosts, held })).toEqual(['return:i1']);
    // Nor twice when its host lists it among the terminals on no desktop as well.
    // The one that stands is the one that offers to take it over, also when it waited before that.
    expect(keys({ hosts, held: [thread('t1', { since: AT - 1 }), ...held] })).toEqual(['return:i1']);
    expect(keys({ hosts: [tooOld('local')], held: [thread('t1', { since: AT - 1 }), ...held], hostOf: () => 'local' })).toEqual(['return:i1']);
    expect(keys({ hosts: [tooOld('local')], held: [...held, thread('t1', { since: AT + 1 })], hostOf: () => 'local' })).toEqual(['return:i1']);
    // Another window holds it whatever its daemon lists.
    expect(keys({ hosts: [at('local', [])], held })).toEqual(['return:i1']);
  });

  it('everything of a host without a list, and before any host has answered', () => {
    const p = post('a', { hostKey: 'cellar' });
    const held = [heldPost(p), thread('t1', { since: AT - 1 })];
    expect(keys({ hosts: [at('local', []), tooOld('cellar')], posts: [p], held })).toEqual(['post:cellar:a']);
    expect(keys({ posts: [p], held })).toHaveLength(2);
  });

  it('asks the window where a surface\'s terminal runs', () => {
    const held = [heldSurface('s1', 't9')];
    expect(keys({ hosts: [at('local', [])], held, hostOf: () => 'local' })).toEqual([]);
    expect(keys({ hosts: [at('local', []), tooOld('cellar')], held, hostOf: () => 'cellar' })).toEqual(['surface:t9:s1']);
  });
});

describe('needsYouFrom: a question that is over', () => {
  const listed = [at('local', [item({ noticeId: 'a' })])];
  it.each<[string, Partial<Post>]>([
    ['answered', { state: 'answered', answerable: false }],
    ['dismissed', { dismissedAt: iso(AT) }],
    ['put away with its X', { cleared: true }],
    ['resolved', { resolved: { reason: 'answered', at: iso(AT) } }],
    ['answered for a host that is away', { answerWaits: true }]
  ])('%s: it goes at once, before its daemon is asked again', (_, over) => {
    expect(keys({ hosts: listed, posts: [post('a', over)] })).toEqual([]);
  });

  it('stays while the window does not hold it', () => {
    expect(keys({ hosts: listed })).toHaveLength(1);
  });

  // A dismissed notice, an answered prompt, an allowed consent and a read turn leave the window's stores without a trace.
  it.each<[string, AttentionItem, string[]]>([
    ['a notice', item({ kind: 'outage', noticeId: 'a' }), idsOf({ ...none, posts: [post('a')] })],
    ['a prompt', item({ kind: 'permission', owner: { processId: 't1', name: 'x', agent: null } }), idsOf({ ...none, prompts: ['t1'], held: [thread('t1')] })],
    ['a consent', item({ kind: 'decision', surfaceId: 's1', owner: { processId: 't1', name: 'x', agent: null } }), idsOf({ ...none, surfaces: [{ id: 's1', ownerProcessId: 't1' }] })],
    ['a turn that ended on a question', item({ owner: { processId: 't1', name: 'x', agent: null } }), idsOf({ ...none, turns: [{ daemonProcessId: 't1' }] })]
  ])('%s that was held and is gone does not come back as another entry', (_, entry, ids) => {
    const shown = (seen: Seen) => from({ hosts: [at('local', [entry])], seen }).total;
    const there = look(NOTHING_SEEN, ids, 1);
    expect(shown(there)).toBe(1);
    expect(shown(look(there, [], ASK))).toBe(0);
    // Asked again since, and its daemon still lists it: then it is so.
    expect(shown(look(there, [], ASK - 1))).toBe(1);
    // It came back.
    expect(shown(look(look(there, [], ASK), ids, ASK))).toBe(1);
  });
});

describe('needsYouFrom: a prompt the window stops showing is not over', () => {
  const prompt = item({ kind: 'permission', owner: { processId: 't1', name: 'x', agent: null } });
  const before = look(NOTHING_SEEN, idsOf({ ...none, prompts: ['t1'], held: [thread('t1')] }), 1);

  it('when its host goes silent: the last word stands', () => {
    const seen = look(before, idsOf({ ...none, prompts: ['t1'] }), ASK + 3);
    const { waits } = from({ hosts: [at('cellar', [prompt], { error: 'no answer' })], seen });
    expect(waits.map((w) => [w.item.owner?.processId, w.item.old])).toEqual([['t1', true]]);
  });

  it('when a card of the same terminal takes its row: both count', () => {
    const p = post('a', { from: { processId: 't1', name: 'x', agent: null } });
    const seen = look(before, idsOf({ ...none, prompts: ['t1'], posts: [p], held: [heldPost(p)] }), ASK);
    expect(from({ hosts: [at('local', [prompt])], posts: [p], held: [heldPost(p)], seen }).total).toBe(2);
  });
});

describe('needsYouFrom: a daemon that was stopped', () => {
  const said = [item({ kind: 'permission', owner: { processId: 't1', name: 'x', agent: null } }), item({ kind: 'outage', noticeId: 'n1' })];

  it('has no terminals any more, but its notices stay', () => {
    const { waits } = from({ hosts: [at('cellar', said, { error: 'no answer' })], stopped: new Set(['daemon-cellar']) });
    expect(waits.map((w) => w.item.noticeId)).toEqual(['n1']);
  });

  it('says nothing of the one that came after it on the same host', () => {
    expect(from({ hosts: [at('cellar', said)], stopped: new Set(['the one before']) }).total).toBe(2);
  });
});

describe('ownOrRead', () => {
  const silent: PlanHost<AskedAttention> = { ...at('cellar', []), result: null, error: 'no answer' };
  const read = [at('local', [item({ noticeId: 'old' })]), at('cellar', [item({ kind: 'outage', noticeId: 'n1' })])];
  const shown = (own: PlanHost<AskedAttention>[]) => from({ hosts: ownOrRead(own, read) }).waits.map((w) => w.item.noticeId);

  it('goes by the pages\' read for a host that has not answered yet, and only for that one', () => {
    expect(shown([])).toEqual(['n1', 'old']);
    expect(shown([at('local', []), silent])).toEqual(['n1']);
    expect(shown([at('local', []), at('cellar', [])])).toEqual([]);
    expect(shown([at('local', []), tooOld('cellar')])).toEqual([]);
  });
});

describe('withNeedsYou', () => {
  const read = mergeOverviews(scenes.normal().overview)!;
  const listOf = (hosts: PlanHost<AskedAttention>[], held: QuestionItem[] = []) => from({ hosts, held });
  const ofScene = () => scenes.normal().overview.map((h) => ({ ...h, result: h.result && { ...h.result.attention, ask: ASK } }));

  it('gives the page the same number as the bar', () => {
    const list = listOf(ofScene(), [dialog]);
    const page = withNeedsYou(read, list);
    expect(page.needsYouTotal).toBe(list.total);
    expect(page.needsYou).toHaveLength(list.waits.length);
    expect(list.total).toBe(read.needsYouTotal + 1);
  });

  it('counts per project from the same list', () => {
    const page = withNeedsYou(read, listOf(ofScene().map((h) => ({ ...h, result: h.result && { ...h.result, needsYou: [], needsYouTotal: 0 } }))));
    expect(page.projects.every((p) => p.counts.needsYou === 0)).toBe(true);
  });

  it('counts a wait in a terminal that works on a project\'s piece for that project too, as the daemon does', () => {
    const p = read.projects.find((x) => x.pieces.some((y) => y.terminals.length > 0))!;
    const owner = p.pieces.flatMap((y) => y.terminals)[0];
    const page = withNeedsYou(read, listOf([at('local', [item({ kind: 'waiting', key: 'repo:/elsewhere', owner: { processId: owner.processId, name: owner.name, agent: null } })])]));
    expect(page.projects.find((x) => x.key === p.key)!.counts.needsYou).toBe(1);
  });

  it('gives the page the bar\'s number before any host has answered too', () => {
    expect(withNeedsYou(read, listOf([], [dialog])).needsYouTotal).toBe(1);
  });
});

describe('heldSignature', () => {
  const sign = (posts: Post[], held: QuestionItem[] = []) => heldSignature(idsOf({ ...none, posts, held }), posts);

  it('changes with an answer, a read and a new prompt, and not with the order', () => {
    const [a, b] = [post('a'), post('b')];
    const before = sign([a, b]);
    expect(sign([b, a])).toBe(before);
    expect(sign([post('a', { answerable: false, state: 'answered' }), b])).not.toBe(before);
    expect(sign([post('a', { readAt: iso(AT) }), b])).not.toBe(before);
    // Put away after it was read: nothing else about it changes.
    expect(sign([post('a', { readAt: iso(AT), cleared: true }), b])).not.toBe(sign([post('a', { readAt: iso(AT) }), b]));
    expect(sign([a, b], [thread('t1')])).not.toBe(before);
  });

  it('is not touched by a notice that only tells something', () => {
    const news = (at: number) => post('n', { answerable: false, kind: 'update', demand: null, updatedAt: iso(at) });
    expect(sign([post('a'), news(AT)])).toBe(sign([post('a')]));
    expect(sign([news(AT)])).toBe(sign([news(AT + 1)]));
  });
});
