import { describe, expect, it } from 'vitest';
import { goalAnswers, PASSKEYS_GOAL, SIGN_IN, SUGGESTS } from '$lib/components/plan/plan-fixtures';
import { parseBehind, parseGoalChange, parseGoalHistory, parseGoalLink, parseGoalRecord, parseGoalRefusal, parseGoals } from './project-goals-parse';

/** What goes over the wire: a daemon leaves out what is null. */
const sent = (v: unknown): unknown => JSON.parse(JSON.stringify(v, (_, x) => (x === null ? undefined : x)));

describe('project.goals', () => {
  it('reads what a daemon sends, with everything it left out as unknown or none', () => {
    expect(parseGoals(sent(goalAnswers.normal))).toEqual(goalAnswers.normal);
    expect(parseGoals(sent(goalAnswers.none))).toEqual(goalAnswers.none);
  });

  it('keeps why the goals cannot be read, and never takes a missing word for none', () => {
    expect(parseGoals(sent(goalAnswers.unavailable))).toMatchObject({ store: 'unavailable', text: 'The goals on this host could not be read.' });
    expect(parseGoals({})).toMatchObject({ store: 'unavailable', text: null, goals: [], suggestions: [] });
  });

  it('has null, not zero, where a day, a choice or an end is left out', () => {
    const g = parseGoals({ store: 'ok', goals: [{ goal: { id: 'g', title: 'A', state: 'open', revision: 1, changedAt: 1, createdAt: 1 }, pieces: [{ project: 'p', piece: 'branch:x' }] }] }).goals[0];
    expect(g).toMatchObject({ dueBy: null, overdue: false, piecesTotal: 1, pieces: [{ choice: null }] });
    expect(g.goal.dueOn).toBeUndefined();
    expect(g.goal.deleted).toBeUndefined();
  });

  it('leaves out an entry without what identifies it, and keeps the others', () => {
    const r = parseGoals({ store: 'ok', goals: [{ goal: { title: 'no id', revision: 1 } }, null, { goal: SIGN_IN, pieces: [{ project: 'p' }, 7] }], suggestions: [{ id: 's' }, SUGGESTS] });
    expect(r.goals).toHaveLength(1);
    expect(r.goals[0].pieces).toEqual([]);
    expect(r.suggestions).toEqual([SUGGESTS]);
  });
});

describe('a record', () => {
  it('stays whole, with what a newer BeagleTerm wrote in it', () => {
    expect(parseGoalRecord({ ...SIGN_IN, colour: 'green' })).toEqual({ ...SIGN_IN, colour: 'green' });
    expect(parseGoalLink({ ...PASSKEYS_GOAL, colour: 'green' })).toEqual({ ...PASSKEYS_GOAL, colour: 'green' });
  });

  it('of a piece that was taken off its goal has no goal', () => {
    expect(parseGoalLink({ ...PASSKEYS_GOAL, goalId: null })!.goalId).toBeNull();
    expect(parseGoalLink(sent({ ...PASSKEYS_GOAL, goalId: null }))!.goalId).toBeNull();
  });
});

describe('the other answers', () => {
  it('has what a change wrote', () => {
    expect(parseGoalChange({ hostKey: 'local', goals: [SIGN_IN], links: [PASSKEYS_GOAL] })).toEqual({ goals: [SIGN_IN], links: [PASSKEYS_GOAL] });
    expect(parseGoalChange(undefined)).toEqual({ goals: [], links: [] });
  });

  it('has what a merge replaced', () => {
    expect(parseGoalHistory({ kept: 20, versions: [SIGN_IN], links: [] })).toEqual({ kept: 20, versions: [SIGN_IN], links: [] });
  });

  it('says of a refusal what it is now', () => {
    expect(parseGoalRefusal({ error: 'x', code: 'changed', goal: SIGN_IN })).toEqual({ reason: 'changed', goal: SIGN_IN, link: null });
    expect(parseGoalRefusal({ error: 'x', code: 'changed', link: PASSKEYS_GOAL })).toEqual({ reason: 'changed', goal: null, link: PASSKEYS_GOAL });
    expect(parseGoalRefusal(undefined)).toEqual({ reason: 'failed', goal: null, link: null });
  });

  it('names who has not got the last changes yet', () => {
    expect(parseBehind({ behind: [{ hostKey: 'dev@cellar:22', label: 'cellar', connected: false }, { label: 'x' }, { hostKey: 'dev@attic:22' }] }))
      .toEqual([{ hostKey: 'dev@cellar:22', label: 'cellar', connected: false }, { hostKey: 'dev@attic:22', label: 'dev@attic:22', connected: false }]);
    expect(parseBehind({})).toEqual([]);
  });
});
