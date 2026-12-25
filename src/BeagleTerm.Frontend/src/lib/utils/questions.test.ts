import { describe, it, expect } from 'vitest';
import { questionsFrom, questionCountText, isQuestionEntry } from './questions';
import type { Post } from '$lib/stores/post-model';
import type { Surface } from '$lib/stores/surfaces.svelte';
import type { InboxEntry } from './inbox-items';

function post(over: Partial<Post> & { id: string }): Post {
  return {
    hostKey: 'local',
    projectName: 'bt',
    title: `post ${over.id}`,
    body: null,
    updatedAt: '2026-12-08T10:00:00Z',
    from: { processId: null, name: 'claude', agent: 'claude' },
    surface: null,
    ...over
  } as unknown as Post;
}

function surface(id: string, owner = 'p-owner'): Surface {
  return { id, ownerProcessId: owner, title: `surface ${id}`, emitter: { name: 'codex' } } as unknown as Surface;
}

function entry(over: Partial<InboxEntry> & { key: string; item: InboxEntry['item'] }): InboxEntry {
  return { section: 'needs', title: over.key, orb: 'needs', phrases: [], where: ['Desktop 1'], act: null, open: null, ...over } as InboxEntry;
}

const thread = (key: string, activityId: string, orb: InboxEntry['orb'] = 'needs') =>
  entry({ key, orb, item: { kind: 'thread', key, node: { kind: 'process', activityId } as never } });

describe('questionsFrom', () => {
  it('collects every source, oldest first', () => {
    const items = questionsFrom({
      posts: [post({ id: 'a', updatedAt: '2026-12-08T10:05:00Z' })],
      surfaces: [{ surface: surface('s1'), since: '2026-12-08T10:01:00Z' }],
      needs: [
        entry({ key: 'auth:r1', since: Date.parse('2026-12-08T10:03:00Z'), item: { kind: 'request', key: 'auth:r1', request: 'credential', requestId: 'r1', hostKey: null } }),
        { ...thread('t1', 'dp-1'), since: Date.parse('2026-12-08T10:00:00Z') }
      ],
      now: Date.parse('2026-12-08T11:00:00Z')
    });

    expect(items.map((q) => q.kind)).toEqual(['thread', 'surface', 'request', 'post']);
  });

  it('counts a surface that is also a post once, as the post', () => {
    const items = questionsFrom({
      posts: [post({ id: 'a', surface: { id: 's1' } as Post['surface'] })],
      surfaces: [{ surface: surface('s1'), since: '' }],
      needs: [],
      now: 0
    });
    expect(items).toHaveLength(1);
    expect(items[0].kind).toBe('post');
  });

  it('counts a waiting terminal on no desktop, unless it also asked through a post', () => {
    const waiting = entry({ key: 'unplaced:dp-7', item: { kind: 'unplaced', key: 'unplaced:dp-7', daemonProcessId: 'dp-7', ask: null } });
    const asked = post({ id: 'a', from: { processId: 'dp-7', name: 'claude', agent: 'claude' } });
    expect(questionsFrom({ posts: [], surfaces: [], needs: [waiting], now: 0 }).map((q) => q.key)).toHaveLength(1);
    expect(questionsFrom({ posts: [asked], surfaces: [], needs: [waiting], now: 0 }).map((q) => q.kind)).toEqual(['post']);
  });

  it('counts a terminal another window holds, on no desktop here, once with the question it asked', () => {
    const held = entry({ key: 'return:i', item: { kind: 'return', key: 'return:i', interruptionId: 'i', reason: 'held-elsewhere', daemonProcessId: 'dp-7' } });
    const from = { processId: 'dp-7', name: 'claude', agent: 'claude' };
    const kinds = (posts: Post[], evidence?: string) => questionsFrom({ posts, surfaces: [], needs: [held], whyWaits: () => evidence, now: 0 }).map((q) => q.kind).sort();
    expect(kinds([])).toEqual(['thread']);
    expect(kinds([post({ id: 'a', from })])).toEqual(['post']);
    expect(kinds([post({ id: 'a', from })], 'Do you want to run rm?')).toEqual(['post', 'thread']);
    expect(kinds([post({ id: 'a', from: { ...from, processId: 'dp-8' } })])).toEqual(['post', 'thread']);
    // The question was put away; the terminal is still held.
    expect(kinds([post({ id: 'a', from, cleared: true })])).toEqual(['thread']);
    expect(kinds([post({ id: 'a', from, cleared: true }), post({ id: 'b', from })])).toEqual(['post']);
  });

  it('leaves out a question the user put away, and does not count its waiting terminal in its place', () => {
    const away = post({ id: 'a', cleared: true, from: { processId: 'dp-1', name: 'claude', agent: 'claude' } });
    expect(questionsFrom({ posts: [away], surfaces: [], needs: [thread('t1', 'dp-1'), thread('t2', 'dp-2')], now: 0 }).map((q) => q.key)).toEqual(['t2']);
  });

  it('counts the prompt of a terminal beside its card, put away or not, unless it waits for that card alone', () => {
    const from = { processId: 'dp-1', name: 'claude', agent: 'claude' };
    const keys = (cleared: boolean, evidence?: string) => questionsFrom({
      posts: [post({ id: 'a', cleared, from })], surfaces: [], needs: [thread('t1', 'dp-1')], whyWaits: () => evidence, now: 0
    }).map((q) => q.key).sort();
    expect(keys(false, 'Do you want to run rm?')).toEqual(['post:local:a', 't1']);
    expect(keys(true, 'Do you want to run rm?')).toEqual(['t1']);
    for (const said of ['Waiting for your answer: post a', 'Waiting for your answer: post a · 2 shells running', 'a question', 'a question · 2 shells running', undefined]) {
      expect(keys(false, said)).toEqual(['post:local:a']);
      expect(keys(true, said)).toEqual([]);
    }
  });

  it('counts a terminal another window holds although no desktop here shows it; other things that came to an end do not ask', () => {
    const came = (reason: string) => entry({ key: `return:${reason}`, item: { kind: 'return', key: `return:${reason}`, interruptionId: 'i', reason } as never });
    expect(isQuestionEntry(came('held-elsewhere'))).toBe(true);
    expect(isQuestionEntry(came('daemon-restarted'))).toBe(false);
  });

  it('drops the needs-input row of a terminal whose question is already listed', () => {
    // An agent that asked through notice_post or an interview also waits at its prompt: one question.
    const items = questionsFrom({
      posts: [post({ id: 'a', from: { processId: 'dp-1', name: 'claude', agent: 'claude' } })],
      surfaces: [{ surface: surface('s2', 'dp-2'), since: '' }],
      needs: [thread('t1', 'dp-1'), thread('t2', 'dp-2'), thread('t3', 'dp-3')],
      now: 0
    });
    expect(items.map((q) => q.key).sort()).toEqual(['post:local:a', 'surface:dp-2:s2', 't3']);
  });

  it('counts a task once whose worker asked', () => {
    const task = (workerActivityId?: string) => entry({ key: 'task:1', item: { kind: 'thread', key: 'task:1', node: { kind: 'task', taskId: '1', workerActivityId } as never } });
    const asked = post({ id: 'a', from: { processId: 'dp-1', name: 'claude', agent: 'claude' } });
    const kinds = (e: InboxEntry) => questionsFrom({ posts: [asked], surfaces: [], needs: [e], now: 0 }).map((q) => q.kind).sort();
    expect(kinds(task('dp-1'))).toEqual(['post']);
    expect(kinds(task('dp-2'))).toEqual(['post', 'thread']);
    expect(kinds(task())).toEqual(['post', 'thread']);
  });

  it('leaves out Needs-you entries that do not ask: host outages, notices, threads not blocked', () => {
    expect(isQuestionEntry(entry({ key: 'h', item: { kind: 'host', key: 'h', hostKey: 'x' } }))).toBe(false);
    expect(isQuestionEntry(entry({ key: 'n', item: { kind: 'notice', key: 'n', notice: 'older-server', hostKey: 'x' } }))).toBe(false);
    expect(isQuestionEntry(thread('t', 'dp', 'working'))).toBe(false);
    expect(isQuestionEntry(thread('t', 'dp'))).toBe(true);
  });

  it('says the count', () => {
    expect(questionCountText(1)).toBe('1 question');
    expect(questionCountText(3)).toBe('3 questions');
  });
});
