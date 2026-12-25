import { describe, expect, it } from 'vitest';
import { LOCAL, SECOND, piece } from '$lib/components/plan/plan-fixtures';
import { canTakeOut, correctionWords, isPlaceable, partsOf, placesFor, stepBack, stepsOut, stepsTo, stepsWithTask, undoSteps, untold, type CorrectStep } from './piece-parts';
import { mergePieces, piecesFrom, type PlanPiece } from './project-plan';
import type { WorkCorrection, WorkPiece } from '$lib/types/project-plan';

const agent = (processId: string, by = 'branch', kind: string | null = 'claude') => ({ processId, name: processId, agent: kind, state: 'working', startedAt: 1, by });
const item = (id: string, state: string, processId: string | null = null) => ({ id, title: `Item ${id}`, state, priority: 'normal', by: 'terminal', processId });
const said = (part: string, at: string, belongs: boolean, n: number): WorkCorrection => ({ part, piece: at, belongs, at: n, version: `v${n}` });
const on = (hostKey: string, pieces: WorkPiece[], old = false) => piecesFrom(pieces, { hostKey, hostLabel: hostKey, ...(old ? { old: true as const } : {}) });
const projectOf = (pieces: PlanPiece[]) => ({ key: 'k', parts: [{ hostKey: LOCAL, hostLabel: '', key: 'here' }, { hostKey: SECOND, hostLabel: '', key: 'there' }], pieces });
const PR = { number: 4, by: 'branch' };

describe('the parts of a piece', () => {
  it('are what the daemon lets the user move: no shell, no ended item, and a running item once, with its terminal', () => {
    const [p] = on(LOCAL, [piece('branch:x', 'X', {
      pullRequests: [PR], terminals: [agent('t1'), agent('t2'), agent('sh', 'branch', null)], backlog: [item('a', 'running', 't1'), item('b', 'finished')],
      tasks: [{ id: 'k1', title: null, status: null, by: 'backlog' }]
    })]);
    expect(partsOf(p).map((x) => x.id)).toEqual(['pr:4', 'item:a', 'terminal:t2', 'task:k1']);
  });

  it('of the same id on another host are told apart by the host', () => {
    const [p] = mergePieces([on(LOCAL, [piece('branch:x', 'X', { backlog: [item('a', 'running', 't1')] })]), on(SECOND, [piece('branch:x', 'X', { terminals: [agent('t1')] })])]);
    expect(partsOf(p).map((x) => [x.id, x.hosts.map((h) => h.hostKey)])).toEqual([['item:a', [LOCAL]], ['terminal:t1', [SECOND]]]);
  });

  it('cannot be taken out of a piece that is about them, unless the user put them there', () => {
    const [alone, put] = on(LOCAL, [piece('terminal:t1', 'T', { terminals: [agent('t1', 'itself')] }), piece('item:a', 'A', { backlog: [item('a', 'queued')], terminals: [agent('t2', 'user')] })]);
    expect(partsOf(alone).map((x) => canTakeOut(alone, x))).toEqual([false]);
    expect(partsOf(put).map((x) => canTakeOut(put, x))).toEqual([false, true]);
  });
});

describe('what is asked', () => {
  it('goes to every host that knows the piece, by its own key and with what was said there, and not to a silent one', () => {
    const c = said('pr:4', 'branch:y', false, 3);
    const p = mergePieces([on(LOCAL, [piece('branch:x', 'X', { pullRequests: [PR], corrections: [c] })]), on(SECOND, [piece('branch:x', 'X', { pullRequests: [PR] })])])[0];
    expect(stepsOut(projectOf([p]), p, partsOf(p)[0]).map((s) => [s.hostKey, s.project, s.belongs, s.seen])).toEqual([[LOCAL, 'here', false, 'v3'], [SECOND, 'there', false, null]]);
    const half = mergePieces([on(LOCAL, [piece('branch:x', 'X', { pullRequests: [PR] })]), on(SECOND, [piece('branch:x', 'X', { pullRequests: [PR] })], true)])[0];
    const [part] = partsOf(half);
    expect(stepsOut(projectOf([half]), half, part).map((s) => s.hostKey)).toEqual([LOCAL]);
    expect(untold(part.hosts)).toMatch(/^ Not on .+, which gives no answer now\.$/);
  });

  it('takes back the user\'s own word by its version, though something was said of the part before', () => {
    const [p] = on(LOCAL, [piece('branch:x', 'X', { pullRequests: [{ number: 4, by: 'user' }], corrections: [said('pr:4', 'item:a', true, 5), said('pr:4', 'branch:y', false, 3)] })]);
    expect(stepsOut(projectOf([p]), p, partsOf(p)[0])[0].seen).toBe('v5');
  });

  it('puts a task there before it is taken out here, each by what was said of that piece', () => {
    const [p, q] = on(LOCAL, [piece('branch:x', 'X', { tasks: [{ id: 'k', title: 'K', status: null, by: 'backlog' }] }), piece('branch:y', 'Y', { corrections: [said('task:k', 'branch:y', false, 2)] })]);
    expect(stepsTo(projectOf([p, q]), p, partsOf(p)[0], 'branch:y').map((s) => [s.piece, s.belongs, s.seen])).toEqual([['branch:y', true, 'v2'], ['branch:x', false, null]]);
    expect(stepsWithTask(projectOf([p, q]), q, { id: 'k', title: 'K' })).toMatchObject([{ piece: 'branch:y', part: 'task:k', belongs: true, seen: 'v2' }]);
  });

  it('offers work without a branch only where its host has the part too', () => {
    const [here] = on(LOCAL, [piece('branch:x', 'X', { terminals: [agent('t1')] })]);
    const [there, branch] = on(SECOND, [piece('item:a', 'A'), piece('branch:y', 'Y')]);
    expect(placesFor(projectOf([here, there, branch]), here, partsOf(here)[0]).map((x) => x.id)).toEqual(['branch:y']);
  });

  it('knows a branch by its name', () => {
    expect(['feat/one', '', 'two words', 'a:b', 'a\tb'].map(isPlaceable)).toEqual([true, false, false, false, false]);
  });
});

describe('the way back', () => {
  const step: CorrectStep = { hostKey: LOCAL, hostLabel: '', project: 'here', piece: 'branch:x', part: 'pr:4', belongs: true, seen: null };
  const back = (did: { set: WorkCorrection | null; removed: WorkCorrection[] }, known: WorkCorrection[]) => undoSteps(step, did, known).map((s) => [s.piece, s.belongs, s.seen]);
  const [out, put] = [said('pr:4', 'branch:y', false, 1), said('pr:4', 'branch:z', true, 2)];

  it('takes the new word back, then says again what it replaced', () => {
    expect(back({ set: said('pr:4', 'branch:x', true, 3), removed: [] }, [])).toEqual([['branch:x', null, 'v3']]);
    expect(back({ set: said('pr:4', 'branch:x', true, 3), removed: [put] }, [out, put])).toEqual([['branch:x', null, 'v3'], ['branch:z', true, 'v1']]);
  });
  it('says again what was taken back', () => expect(back({ set: null, removed: [put] }, [out, put])).toEqual([['branch:z', true, 'v1']]));
  it('is none where the same was said before', () => expect(back({ set: out, removed: [] }, [out])).toEqual([]));
});

describe('what the user said', () => {
  it('is a sentence on every piece it shows on', () => {
    const cs = [said('pr:4', 'branch:x', false, 1), said('pr:4', 'branch:gone', true, 2)];
    const [x, alone] = on(LOCAL, [piece('branch:x', 'X', { corrections: cs }), piece('pr:4', 'Fix it', { pullRequests: [{ number: 4, by: 'itself' }], corrections: cs })]);
    const project = projectOf([x, alone]);
    expect(correctionWords(project, x, cs[0])).toBe('Pull request #4: you said it does not belong here.');
    expect(correctionWords(project, alone, cs[0])).toBe('Pull request #4: you said it does not belong to “X”.');
    expect(correctionWords(project, alone, cs[1])).toBe('Pull request #4: you put it with the branch gone, which does not hold now.');
    expect(stepBack(project, x.corrections[0])).toMatchObject({ project: 'here', piece: 'branch:x', belongs: null, seen: 'v1' });
  });
});
