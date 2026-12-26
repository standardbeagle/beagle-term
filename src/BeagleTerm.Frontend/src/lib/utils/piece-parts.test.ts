import { describe, expect, it } from 'vitest';
import { LOCAL, SECOND, piece } from '$lib/components/plan/plan-fixtures';
import { canTakeOut, correctionWords, hostsTo, isPlaceable, partsOf, placesFor, stepBack, stepsOut, stepsTo, stepsWithTask, undoStep, untold } from './piece-parts';
import { mergePieces, piecesFrom, type PlanPiece } from './project-plan';
import type { WorkCorrection, WorkPiece } from '$lib/types/project-plan';

const agent = (processId: string, by = 'branch', kind: string | null = 'claude') => ({ processId, name: processId, agent: kind, state: 'working', startedAt: 1, by });
const item = (id: string, state: string, processId: string | null = null) => ({ id, title: `Item ${id}`, state, priority: 'normal', by: 'terminal', processId });
const said = (part: string, at: string, belongs: boolean, n: number): WorkCorrection => ({ part, piece: at, belongs, at: n, version: `v${n}` });
const on = (hostKey: string, pieces: WorkPiece[], old = false) => piecesFrom(pieces, { hostKey, hostLabel: hostKey, ...(old ? { old: true as const } : {}) });
const projectOf = (pieces: PlanPiece[], piecesTotal = pieces.length) => ({ key: 'k', piecesTotal, parts: [{ hostKey: LOCAL, hostLabel: '', key: 'here' }, { hostKey: SECOND, hostLabel: '', key: 'there' }], pieces });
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
    const [alone, put] = on(LOCAL, [piece('terminal:t1', 'T', { terminals: [agent('t1', 'itself')] }), piece('item:a', 'A', { backlog: [item('a', 'queued')], terminals: [agent('t2', 'user')], corrections: [said('terminal:t2', 'item:a', true, 1)] })]);
    expect(partsOf(alone).map((x) => canTakeOut(alone, x))).toEqual([false]);
    expect(partsOf(put).map((x) => canTakeOut(put, x))).toEqual([false, true]);
  });

  it('cannot be taken out of the piece they are by themselves since the user took them out of another', () => {
    const [own] = on(LOCAL, [piece('terminal:t1', 'T', { terminals: [agent('t1', 'user')], corrections: [said('terminal:t1', 'branch:x', false, 1)] })]);
    expect(partsOf(own).map((x) => canTakeOut(own, x))).toEqual([false]);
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

  it('goes for a pull request only to the hosts that list it, and for where it goes to those too that have it elsewhere', () => {
    const moved = said('pr:4', 'branch:y', true, 2);
    const [x, y] = mergePieces([
      on(LOCAL, [piece('branch:x', 'X'), piece('branch:y', 'Y', { pullRequests: [{ number: 4, by: 'user' }], corrections: [moved] })]),
      on(SECOND, [piece('branch:x', 'X', { pullRequests: [PR] })])
    ]);
    const project = projectOf([x, y]);
    const [part] = partsOf(x);
    expect(part.hosts.map((h) => h.hostKey)).toEqual([SECOND]);
    expect(stepsOut(project, x, part).map((s) => [s.hostKey, s.seen])).toEqual([[SECOND, null]]);
    expect(hostsTo(project, part).map((h) => h.hostKey)).toEqual([SECOND, LOCAL]);
    expect(stepsTo(project, x, part, 'branch:z').map((s) => [s.hostKey, s.seen])).toEqual([[SECOND, null], [LOCAL, 'v2']]);
  });

  it('knows a running item\'s piece by the item, as its host records it', () => {
    const [p] = on(LOCAL, [piece('terminal:t1', 'T', { backlog: [item('a', 'running', 't1')], terminals: [agent('t1', 'itself')], corrections: [said('task:k', 'item:a', false, 7)] })]);
    const project = projectOf([p]);
    expect(stepsWithTask(project, p, { id: 'k', title: 'K' })[0].seen).toBe('v7');
    expect(correctionWords(project, p, p.corrections[0])).toBe('Task k: you said it does not belong here.');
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

  it('puts a task on the hosts that have where it goes, and takes it out on those that have where it was', () => {
    const tasks = [{ id: 'k', title: 'K', status: null, by: 'backlog' }];
    const moves = (here: WorkPiece[], there: WorkPiece[], old = false) => {
      const pieces = mergePieces([on(LOCAL, here, old), on(SECOND, there)]);
      const project = projectOf(pieces);
      const [x, y] = ['branch:x', 'branch:y'].map((id) => pieces.find((p) => p.id === id)!);
      const [part] = partsOf(x);
      return { offered: placesFor(project, x, part).map((p) => p.id), steps: stepsTo(project, x, part, 'branch:y').map((s) => [s.hostKey, s.piece, s.belongs]), told: hostsTo(project, part, y).map((h) => h.hostKey).sort() };
    };
    const [x, y] = [piece('branch:x', 'X', { tasks }), piece('branch:y', 'Y')];
    expect(moves([x, y], [x])).toEqual({ offered: ['branch:y'], steps: [[LOCAL, 'branch:y', true], [LOCAL, 'branch:x', false], [SECOND, 'branch:x', false]], told: [LOCAL, SECOND].sort() });
    expect(moves([y], [x])).toEqual({ offered: ['branch:y'], steps: [[LOCAL, 'branch:y', true], [SECOND, 'branch:x', false]], told: [LOCAL, SECOND].sort() });
    // Only a silent host has it: there is nowhere to put the task, so it stays.
    expect(moves([y], [x], true)).toMatchObject({ offered: [], steps: [] });
    // Only a silent host has it where it is: put elsewhere now, it would be in both.
    expect(moves([x], [y], true)).toMatchObject({ offered: ['branch:y'], steps: [] });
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
  const step = { hostKey: LOCAL, hostLabel: '', project: 'here', piece: 'branch:x', part: 'pr:4', belongs: true, seen: null };
  const about = { hostKey: LOCAL, hostLabel: '', project: 'here', part: 'pr:4', belongs: null };
  const [out, put] = [said('pr:4', 'branch:x', false, 1), said('pr:4', 'branch:z', true, 2)];
  const now = said('pr:4', 'branch:x', true, 3);

  it('takes the new word back and puts back all it replaced, in one request', () => {
    expect(undoStep(step, { set: now, removed: [] }, [])).toEqual({ ...about, piece: 'branch:x', seen: 'v3', again: [] });
    expect(undoStep(step, { set: now, removed: [out, put] }, [out, put])).toEqual({ ...about, piece: 'branch:x', seen: 'v3', again: [out, put] });
  });
  it('puts back what was taken back', () => expect(undoStep(step, { set: null, removed: [put] }, [put])).toEqual({ ...about, piece: 'branch:z', seen: null, again: [put] }));
  it('is none where nothing was written', () => {
    expect(undoStep(step, { set: out, removed: [] }, [out])).toBeNull();
    expect(undoStep(step, { set: null, removed: [] }, [])).toBeNull();
  });
});

describe('what the user said', () => {
  it('is a sentence on every piece it shows on', () => {
    const cs = [said('pr:4', 'branch:x', false, 1), said('pr:4', 'branch:gone', true, 2)];
    const [x, alone] = on(LOCAL, [piece('branch:x', 'X', { corrections: cs }), piece('pr:4', 'Fix it', { pullRequests: [{ number: 4, by: 'itself' }], corrections: cs })]);
    const project = projectOf([x, alone]);
    expect(correctionWords(project, x, cs[0])).toBe('Pull request #4: you said it does not belong here.');
    expect(correctionWords(project, alone, cs[0])).toBe('Pull request #4: you said it does not belong to “X”.');
    expect(correctionWords(project, alone, cs[1])).toBe('Pull request #4: you put it with the branch gone, which does not hold now.');
    const lost = said('pr:4', 'item:z', false, 3);
    expect(correctionWords(project, x, lost)).toBe('Pull request #4: you said it does not belong to work that has ended.');
    expect(correctionWords(projectOf([x, alone], 30), x, lost)).toBe('Pull request #4: you said it does not belong to work that is not listed here.');
    expect(stepBack(project, x.corrections[0])).toMatchObject({ project: 'here', piece: 'branch:x', belongs: null, seen: 'v1' });
  });
});
