import { describe, expect, it } from 'vitest';
import { parsePost, planRoundOf, type Post } from './post-model';

const round = { protocol: 'question', id: 'q_1', state: 'open', questions: [{ id: 'q1', kind: 'text', prompt: 'Keep it?', options: [], required: true }] };
const post = (id: string, over: Record<string, unknown> = {}): Post =>
  parsePost({ id, projectKey: 'repo:/w/web', state: 'open', itemId: 'b1', from: { name: 'BeagleTerm' }, round, ...over }, 'local', 'sm1')!;

describe('the round of a plan', () => {
  it('is the open one that BeagleTerm asks for the item, on its host, also when it was closed for now', () => {
    const ended = post('old', { state: 'withdrawn' });
    // What the item's own agent asks names the item too.
    const agents = post('agent', { from: { processId: 'dp-1', name: 'claude' } });
    const notice = post('note', { round: null });
    const asks = post('asks', { readAt: '2026-12-29T09:00:00Z' });
    const all = [ended, agents, notice, asks];
    expect(planRoundOf(all, 'local', 'b1')?.id).toBe('asks');
    expect(planRoundOf(all, 'cellar', 'b1')).toBeUndefined();
    expect(planRoundOf(all, 'local', 'b2')).toBeUndefined();
    expect(planRoundOf([ended, agents, notice], 'local', 'b1')).toBeUndefined();
  });
});
