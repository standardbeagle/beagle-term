import { beforeEach, describe, expect, it, vi } from 'vitest';

const asked: Array<{ type: string; payload: Record<string, unknown> }> = [];
let answer: (type: string) => Promise<unknown>;
vi.mock('./rpc', () => ({ tryRequest: (type: string, payload: Record<string, unknown>) => { asked.push({ type, payload }); return answer(type); } }));
vi.mock('./host-routes', () => ({ hostRoutes: { reaches: (h: string) => h !== 'away', idOf: (h: string) => `sm-${h}` } }));

const { branchesStore } = await import('./branches.svelte');
const settle = () => new Promise((r) => setTimeout(r));
const branch = { name: 'bl/a', tip: 'abc', standing: 'leftover', commits: 2, uncommitted: 0, requestTold: true, request: null };
const listed = (...branches: unknown[]) => ({ ok: true, value: { branches, problem: null } });

beforeEach(() => { asked.length = 0; branchesStore.reset(); answer = async () => listed(branch); });

describe('the branches of a project', () => {
  it('are what the host answered, and one it says something unknown of is not called safe', async () => {
    answer = async () => listed(branch, { ...branch, name: 'b', standing: 'folded', request: { number: 7, state: 'closed' } }, { name: 'no tip' }, null);
    await branchesStore.load('box', 'p');
    expect(asked).toEqual([{ type: 'backlog:branches', payload: { sessionManagerId: 'sm-box', project: 'p' } }]);
    const { branches } = branchesStore.of('box', 'p')!;
    expect(branches.map((b) => [b.name, b.standing, b.request?.number ?? null])).toEqual([['bl/a', 'leftover', null], ['b', 'untold', 7]]);
    expect(branchesStore.of('local', 'p')).toBeNull();
  });

  it('keep the last list when they cannot be read again, and say why', async () => {
    await branchesStore.load('box', 'p');
    answer = async () => ({ ok: false, error: new Error('git did not answer') });
    await branchesStore.load('box', 'p');
    expect(branchesStore.error('box', 'p')).toBe('git did not answer');
    expect(branchesStore.of('box', 'p')!.branches).toHaveLength(1);
    await branchesStore.load('away', 'p');
    expect(branchesStore.error('away', 'p')).toBe('That host is not connected');
  });

  it('are those of the last question, whichever answer comes last', async () => {
    const first = Promise.withResolvers<unknown>();
    answer = () => first.promise;
    const old = branchesStore.load('box', 'p');
    answer = async () => listed();
    await branchesStore.load('box', 'p');
    first.resolve(listed(branch));
    await old;
    expect(branchesStore.of('box', 'p')!.branches).toEqual([]);
  });

  it('are dropped at the commit the user saw, with the reason, and read again', async () => {
    await branchesStore.load('box', 'p');
    const [b] = branchesStore.of('box', 'p')!.branches;
    asked.length = 0;
    expect(await branchesStore.drop('box', 'p', b, 'main has it')).toBeNull();
    await settle();
    expect(asked[0]).toEqual({ type: 'backlog:dropBranch', payload: { sessionManagerId: 'sm-box', project: 'p', branch: 'bl/a', tip: 'abc', reason: 'main has it' } });
    expect(asked[1].type).toBe('backlog:branches');
    asked.length = 0;
    expect(await branchesStore.settleAll('box', 'p')).toBeNull();
    expect(asked[0]).toEqual({ type: 'backlog:settleBranches', payload: { sessionManagerId: 'sm-box', project: 'p' } });
    answer = async () => ({ ok: false, error: new Error('An agent is at work on it') });
    expect(await branchesStore.merge('box', 'p', b)).toBe('An agent is at work on it');
  });
});
