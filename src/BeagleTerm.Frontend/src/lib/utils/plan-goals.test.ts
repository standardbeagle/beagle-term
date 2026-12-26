import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import {
  DAY, FAST_START, HOUR, LOCAL, NOW, ORCHARD, PASSKEYS, SECOND, SIGN_IN, finish, goalAnswers, host, piece, planned, project, range, scenes, stage
} from '$lib/components/plan/plan-fixtures';
import { resolveFormats, useFormats } from './formats.svelte';
import {
  behindWords, dayText, goalGroups, goalProgress, goalRisk, goalsMatching, goalsOfMove, goalWhen, mergeGoals, progressWords, wholeProjects, type GoalGroup, type PieceOf
} from './plan-goals';
import { mergeOverviews } from './project-plan';
import type { Goal, GoalsResult } from '$lib/types/project-goals';
import type { BacklogPlan, PlannedItem, WorkPiece } from '$lib/types/project-plan';

const US = { locale: 'en-US', timeZone: 'UTC', hourCycle: 'h23', firstDay: 7 } as const;
beforeEach(() => useFormats(US));
afterEach(() => useFormats(resolveFormats()));

const goal = (id: string, o: Partial<Goal> = {}): Goal => ({ id, title: id, state: 'open', revision: 1, changedAt: 1, createdAt: 1, ...o });
const answer = (goals: Goal[], pieces: Record<string, string[]> = {}): GoalsResult => ({
  at: NOW, daemonInstanceId: 'd', store: 'ok', text: null, suggestions: [],
  goals: goals.map((g) => ({
    goal: g, dueBy: g.dueOn ? Date.parse(`${g.dueOn}T00:00:00Z`) + DAY : null, overdue: false,
    pieces: (pieces[g.id] ?? []).map((p) => ({ project: ORCHARD, piece: p, choice: null })), piecesTotal: (pieces[g.id] ?? []).length
  }))
});
const under = (g: Goal, id: string, o: Partial<WorkPiece> = {}) =>
  piece(id, id, { goal: { id: g.id, title: g.title, state: g.state, dueOn: g.dueOn ?? null }, finish: finish(), ...o });
/** The window's one project with these pieces, as the overview makes it. */
const inOrchard = (pieces: WorkPiece[], o = {}) => {
  const base = scenes.normal().overview[0].result!;
  return mergeOverviews([host({ ...base, projects: [project(ORCHARD, 'orchard-api', pieces, o)] })])!.projects[0];
};
const openOf = (pieces: WorkPiece[]): PieceOf[] => { const p = inOrchard(pieces); return p.pieces.map((x) => ({ project: p, piece: x })); };
const groupOf = (g: Goal, open: WorkPiece[], names: string[] = open.map((p) => p.id)): GoalGroup =>
  goalGroups(mergeGoals([host(answer([g], { [g.id]: names }))]), openOf(open)).open[0];
const whole = new Set([ORCHARD]);

describe('one goal on several hosts', () => {
  const far = { hostKey: SECOND, label: 'cellar', kind: 'ssh' };

  it('is shown once, as its newest copy has it, with the pieces of all', () => {
    const [g, ...more] = mergeGoals([host(answer([goal('a', { title: 'Old name' })], { a: ['branch:x'] })), host(answer([goal('a', { title: 'New name', revision: 2 })], { a: ['branch:x', 'branch:y'] }), far)]);
    expect(more).toEqual([]);
    expect(g).toMatchObject({ goal: { title: 'New name' }, hostKey: SECOND, pieces: [{ piece: 'branch:x' }, { piece: 'branch:y' }] });
    expect(g.onHosts.map((h) => h.hostKey)).toEqual([LOCAL, SECOND]);
  });

  it('takes the later change where both count the same', () => {
    expect(mergeGoals([host(answer([goal('a', { title: 'Later', changedAt: 9 })])), host(answer([goal('a', { title: 'Before', changedAt: 5 })]), far)])[0].goal.title).toBe('Later');
  });

  it('goes by the day, those without one after them, then by name', () => {
    const list = [goal('z'), goal('b', { dueOn: '2026-04-01' }), goal('a'), goal('c', { dueOn: '2026-03-20' })];
    expect(mergeGoals([host(answer(list))]).map((g) => g.goal.id)).toEqual(['c', 'b', 'a', 'z']);
  });

  it('is as the window has just made it until an answer is as new', () => {
    const at = (g: Goal) => new Map([[g.id, { goal: g, hostKey: LOCAL }]]);
    const hosts = [host(answer([goal('a', { dueOn: '2026-03-20' })]))];
    const moved = mergeGoals(hosts, at(goal('a', { revision: 2, dueOn: '2026-03-25' })))[0];
    expect(moved).toMatchObject({ goal: { dueOn: '2026-03-25' }, dueBy: Date.UTC(2026, 2, 26) });
    expect(mergeGoals(hosts, at(goal('a', { revision: 2, deleted: true })))).toEqual([]);
    expect(mergeGoals([host(answer([goal('a', { revision: 3, title: 'Newer' })]))], at(goal('a', { revision: 2, deleted: true })))[0].goal.title).toBe('Newer');
    expect(mergeGoals([], at(goal('new')))).toMatchObject([{ goal: { id: 'new' }, pieces: [] }]);
  });
});

describe('a goal that one host has not heard the end of', () => {
  it('is gone by the newer record, whichever host tells it', () => {
    const far = { hostKey: SECOND, label: 'cellar', kind: 'ssh' };
    const [older, gone] = [answer([goal('a')]), answer([goal('a', { revision: 2, deleted: true })])];
    expect(mergeGoals([host(gone), host(older, far)])).toEqual([]);
    expect(mergeGoals([host(older), host(gone, far)])).toEqual([]);
    expect(mergeGoals([host(answer([goal('a', { revision: 3 })])), host(gone, far)])).toHaveLength(1);
  });
});

describe('the pieces under their goals', () => {
  it('has the open goals, the done ones, and what is under none', () => {
    const g = goalGroups(mergeGoals([host(goalAnswers.normal)]), openOf([PASSKEYS, piece('branch:other', 'Other')]));
    expect(g.open.map((x) => [x.goal.goal.id, x.open.map((p) => p.piece.id)])).toEqual([[SIGN_IN.id, [PASSKEYS.id]]]);
    expect(g.done.map((x) => x.goal.goal.id)).toEqual([FAST_START.id]);
    expect(g.none.map((p) => p.piece.id)).toEqual(['branch:other']);
  });

  it('never puts a piece under no goal because the list of goals is older', () => {
    const g = goalGroups([], openOf([PASSKEYS]));
    expect(g.none).toEqual([]);
    expect(g.open[0].goal.goal).toMatchObject({ id: SIGN_IN.id, title: SIGN_IN.title, revision: 0 });
  });
});

describe('how far a goal is', () => {
  const a = goal('a', { dueOn: '2026-03-20' });

  it('counts what is no longer open, and what cannot be known', () => {
    const g = groupOf(a, [under(a, 'branch:x')], ['branch:x', 'branch:y', 'item:z']);
    expect(goalProgress(g, whole)).toEqual({ total: 3, closed: 2, unsure: 0 });
    expect(progressWords(goalProgress(g, whole))).toBe('2 of 3 pieces done or dropped');
    expect(goalProgress(g, new Set())).toEqual({ total: 3, closed: 0, unsure: 2 });
    expect(progressWords(goalProgress(g, new Set()))).toBe('0 of 3 pieces done, 2 not known now');
  });

  it('knows a piece by its backlog item and by the choice too', () => {
    const byItem = groupOf(a, [under(a, 'branch:x', { backlog: [{ id: 'i-1', title: 'I', state: 'running', priority: 'normal', by: 'terminal', processId: null }] })], ['item:i-1']);
    expect(goalProgress(byItem, whole)).toEqual({ total: 1, closed: 0, unsure: 0 });
    const byChoice = goalGroups(mergeGoals([host(goalAnswers.normal)]), openOf([{ ...PASSKEYS, id: 'pr:7', goalChoice: 'v-2' }])).open[0];
    expect(goalProgress(byChoice, whole)).toEqual({ total: 1, closed: 0, unsure: 0 });
  });

  it('does not count a piece that is open elsewhere, where an older list still has it', () => {
    const b = goal('b');
    const lists = mergeGoals([host(answer([a, b], { a: ['branch:x', 'branch:y', 'branch:free', 'branch:z'], b: [] }))]);
    const g = goalGroups(lists, openOf([under(a, 'branch:x'), under(b, 'branch:y'), piece('branch:free', 'Free')]));
    const of = (id: string) => goalProgress(g.open.find((x) => x.goal.goal.id === id)!, whole);
    expect(of('a')).toEqual({ total: 2, closed: 1, unsure: 0 });
    expect(of('b')).toEqual({ total: 1, closed: 0, unsure: 0 });
  });

  it('is sure of a project only when all of its hosts told all of its pieces', () => {
    const [p, cut] = [inOrchard([PASSKEYS]), inOrchard([PASSKEYS], { piecesTotal: 9 })];
    expect([...wholeProjects([p], new Set())]).toEqual([ORCHARD]);
    expect([...wholeProjects([p], new Set([LOCAL]))]).toEqual([]);
    expect([...wholeProjects([cut], new Set())]).toEqual([]);
  });

  it('says when the last piece is expected, and on what that rests', () => {
    const g = groupOf(a, [under(a, 'branch:x'), under(a, 'branch:y', { finish: finish({ halfBy: NOW + 5 * HOUR, mostBy: NOW + 7 * HOUR, longer: 9 }) })]);
    expect(goalWhen(g, goalProgress(g, whole), NOW)).toMatchObject({ basis: 'from 9 merged pull requests', tone: 'plain' });
    expect(goalWhen(g, goalProgress(g, whole), NOW).main).toBe('20:20 to 22:20');
    expect(goalRisk(g, NOW)).toBeNull();
  });

  it('never gives a time that hides the pieces without one', () => {
    const g = groupOf(a, [under(a, 'branch:x'), under(a, 'branch:y', { finish: null }), under(a, 'branch:z', { stage: stage('branch', 'waits-for-user') })]);
    const when = goalWhen(g, goalProgress(g, whole), NOW);
    expect(when.main).toBe('2 pieces have no time yet');
    expect(when.basis).toMatch(/^the other /);
    const unlisted = groupOf(a, [under(a, 'branch:x')], ['branch:x', 'branch:gone']);
    expect(goalWhen(unlisted, goalProgress(unlisted, new Set()), NOW).main).toBe('1 piece has no time yet');
  });

  it('says that a day may be missed, by the later end', () => {
    const late = groupOf(goal('a', { dueOn: '2026-03-11' }), [under(a, 'branch:x', { finish: finish({ halfBy: NOW + HOUR, mostBy: NOW + 20 * HOUR }) })]);
    expect(goalRisk(late, NOW)).toBe('May miss its day');
    expect(goalWhen(late, goalProgress(late, whole), NOW).tone).toBe('trouble');
    expect(goalRisk(groupOf(goal('a', { dueOn: '2026-03-01' }), []), NOW)).toBe('Its day is over');
    expect(goalRisk(groupOf(goal('a'), [under(a, 'branch:x')]), NOW)).toBeNull();
  });

  it('says so when nothing is under it, or nothing is open', () => {
    const [none, closed] = [groupOf(a, []), groupOf(a, [], ['branch:x'])];
    expect(progressWords(goalProgress(none, whole))).toBe('Nothing is under it yet');
    expect(goalWhen(none, goalProgress(none, whole), NOW).main).toBe('No time yet');
    expect(progressWords(goalProgress(closed, whole))).toBe('Its one piece is done or dropped');
    expect(progressWords({ total: 3, closed: 3, unsure: 0 })).toBe('All 3 pieces done or dropped');
    expect(goalWhen(closed, goalProgress(closed, whole), NOW).main).toBe('Nothing is open');
  });
});

describe('a goal\'s day', () => {
  it('is the same day wherever it is read', () => {
    for (const timeZone of ['Pacific/Auckland', 'America/Los_Angeles', 'UTC']) {
      useFormats({ ...US, timeZone });
      expect(dayText('2026-03-20', NOW)).toBe('Mar 20');
    }
    expect(dayText('2027-01-02', NOW)).toBe('Jan 2, 2027');
    expect(dayText(undefined, NOW)).toBeNull();
  });
});

describe('what a move does to the goals', () => {
  const a = goal('a', { title: 'Sign-in', dueOn: '2026-03-11' });
  const plan = (...items: PlannedItem[]): BacklogPlan => ({ ...scenes.normal().backlog[0].result!, items });
  const item = (id: string, hours: number | null, o: Partial<PlannedItem> = {}) => planned(id, id, { ends: hours === null ? null : range(NOW + (hours - 1) * HOUR, NOW + hours * HOUR), ...o });
  const queued = (...ids: string[]) => ids.map((id) => under(a, `item:${id}`, { stage: stage('task', 'queued', { done: [] }), finish: null, backlog: [{ id, title: id, state: 'queued', priority: 'normal', by: 'backlog', processId: null }] }));
  const lines = (g: GoalGroup, real: PlannedItem[], next: PlannedItem[]) => goalsOfMove([g], [plan(...real)], [plan(...next)], NOW);

  it('names a day that would be missed and is not now', () => {
    const [l, ...more] = lines(groupOf(a, queued('i')), [item('i', 4)], [item('i', 20, { effect: 'later' })]);
    expect(more).toEqual([]);
    expect(l.tone).toBe('trouble');
    expect(l.text).toMatch(/^Sign-in \(Mar 11\) may miss its day: its last piece is done tomorrow /);
  });

  it('says nothing of a day that is missed either way, or that the move leaves alone', () => {
    const g = groupOf(a, queued('i'));
    expect(lines(g, [item('i', 20)], [item('i', 22, { effect: 'later' })])).toEqual([]);
    expect(lines(g, [item('i', 4)], [item('i', 4), item('other', 30, { effect: 'later' })])).toEqual([]);
  });

  it('says that a day is made again', () => {
    expect(lines(groupOf(a, queued('i')), [item('i', 20)], [item('i', 4, { effect: 'earlier' })])[0]).toMatchObject({ tone: 'plain', text: expect.stringContaining('makes its day again') });
  });

  it('is not certain while a piece has no time', () => {
    const g = groupOf(a, queued('i', 'j'));
    expect(lines(g, [item('i', 4), item('j', null)], [item('i', 5, { effect: 'later' }), item('j', null)])[0].text).toBe('Whether Sign-in (Mar 11) makes its day is not certain: 1 piece of it has no time yet.');
    expect(lines(g, [item('i', 4), item('j', null)], [item('i', 20, { effect: 'later' }), item('j', null)])[0].text).toMatch(/may miss its day: what has a time is done/);
  });

  it('counts an item that is no piece on the page yet', () => {
    expect(lines(groupOf(a, [], ['item:i']), [item('i', 4)], [item('i', 20, { effect: 'later' })])).toHaveLength(1);
  });
});

describe('choosing', () => {
  it('finds the open goals by any of their words', () => {
    const goals = mergeGoals([host(goalAnswers.normal)]);
    expect(goalsMatching(goals, '').map((g) => g.goal.id)).toEqual([SIGN_IN.id]);
    expect(goalsMatching(goals, 'PASS sign')).toHaveLength(1);
    expect(goalsMatching(goals, 'first page')).toEqual([]);
  });

  it('says who has not got a change', () => {
    expect(behindWords([], false)).toBeNull();
    expect(behindWords(['cellar'], false)).toBe('cellar gets it when it is connected again');
    expect(behindWords(['attic', 'cellar'], false)).toBe('attic and cellar get it when they are connected again');
    expect(behindWords(['cellar'], true)).toBe('cellar has not got it yet');
  });
});
