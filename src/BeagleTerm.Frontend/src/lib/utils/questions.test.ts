import { describe, it, expect } from 'vitest';
import { questionsFrom } from './questions';
import type { Post } from '$lib/stores/post-model';
import type { Surface } from '$lib/stores/surfaces.svelte';
import type { InboxEntry } from './inbox-items';

const at = (time: string) => Date.parse(`2026-12-08T${time}:00Z`);

function post(id: string, over: Partial<Post> = {}): Post {
  return {
    id, hostKey: 'local', windowKey: 'folder:/w/bt', projectName: 'bt', title: `post ${id}`, body: null,
    updatedAt: '2026-12-08T10:05:00Z', from: { processId: null, name: 'claude', agent: 'claude' }, surface: null, ...over
  } as unknown as Post;
}

const surface = (id: string, owner = 'p-owner'): Surface =>
  ({ id, ownerProcessId: owner, title: `surface ${id}`, emitter: { name: 'codex' } }) as unknown as Surface;

function entry(key: string, item: Partial<InboxEntry['item']>, over: Partial<InboxEntry> = {}): InboxEntry {
  return { key, item: { key, ...item }, section: 'needs', title: key, orb: 'needs', phrases: [], where: ['Desktop 1'], act: null, open: null, ...over } as InboxEntry;
}
const noticeRow = (p: Post) => entry(`project-notice:${p.id}`, { kind: 'project-notice', windowKey: p.windowKey, noticeId: p.id, action: true } as never);

describe('questionsFrom', () => {
  it('is one item for every row of Needs you, oldest first', () => {
    const p = post('a');
    const needs = [
      noticeRow(p),
      entry('surface:p-owner:s1', { kind: 'surface', ownerProcessId: 'p-owner', surfaceId: 's1' }, { since: at('10:01') }),
      entry('auth:r1', { kind: 'request', request: 'credential', requestId: 'r1', hostKey: null }, { since: at('10:03') }),
      entry('t1', { kind: 'thread' }, { since: at('10:00') }),
      entry('host:far', { kind: 'host', hostKey: 'far' }, { since: at('10:04'), orb: 'off' }),
      entry('outcome:dp', { kind: 'outcome', daemonProcessId: 'dp', outcome: 'asked' }, { since: at('10:06') })
    ];
    const items = questionsFrom({ needs, posts: [p, post('b')], surfaces: [surface('s1')], now: at('11:00') });
    expect(items).toHaveLength(needs.length);
    expect(items.map((q) => q.kind)).toEqual(['thread', 'surface', 'request', 'thread', 'post', 'thread']);
  });

  it('a panel that is a post opens as the post; on a host from before posts, as the panel', () => {
    const p = post('a', { surface: { id: 's1' } as Post['surface'] });
    const row = (notice?: { windowKey: string; noticeId: string }) =>
      entry('surface:p-owner:s1', { kind: 'surface', ownerProcessId: 'p-owner', surfaceId: 's1', notice } as never);
    const of = (e: InboxEntry) => questionsFrom({ needs: [e], posts: [p], surfaces: [surface('s1')], now: 0 }).map((q) => q.key);
    expect(of(row({ windowKey: p.windowKey, noticeId: 'a' }))).toEqual(['post:local:a']);
    expect(of(row())).toEqual(['surface:p-owner:s1']);
  });
});
