import { describe, it, expect } from 'vitest';
import type { Plan, Texts } from './history-edit';
import { suggest, takeAll } from './history-suggest';

const hashOf = (i: number): string => String(i + 1).repeat(40);

/** Commits by their whole messages, oldest first. */
function branch(...messages: string[]) {
  const commits = messages.map((m, i) => ({ hash: hashOf(i), subject: m.split('\n')[0] }));
  const plan: Plan = { steps: commits.map((c) => [c.hash]), dropped: [], messages: {} };
  const textsFor = (p: Plan): Texts => {
    const message = (hash: string) => p.messages[hash] ?? messages[commits.findIndex((c) => c.hash === hash)];
    return { message, subject: (hash) => message(hash).split('\n')[0] };
  };
  return { commits, plan, textsFor, all: (p = plan) => suggest(p, commits, textsFor(p)) };
}
const [one, two, three, four] = [0, 1, 2, 3].map(hashOf);

describe('suggestions from titles', () => {
  it('folds a fixup into the commit it names, not the one below it', () => {
    const [s, ...more] = branch('Add filter', 'Sort list', 'fixup! Add filter').all();
    expect(more).toEqual([]);
    expect(s).toMatchObject({ hash: three, target: one, text: 'Fold “fixup! Add filter” into “Add filter”' });
    expect(s.edit.plan).toMatchObject({ steps: [[one, three], [two]], messages: {} });
  });

  it('finds the commit as git does: whole title, then hash, then how a title begins', () => {
    const into = (...m: string[]) => branch(...m).all()[0]?.target;
    expect(into('Add filter bar', 'Add filter', 'fixup! Add filter')).toBe(two);
    expect(into('Add filter', 'Sort', `fixup! ${two.slice(0, 8)}`)).toBe(two);
    expect(into('Sort', 'Add filter bar', 'fixup! Add filter')).toBe(two);
    expect(into('Add filter', 'fixup! Add filter', 'fixup! fixup! Add filter')).toBe(one);
  });

  it('offers nothing for a commit that is not there, or is newer', () => {
    expect(branch('Sort', 'fixup! Add filter', 'Add filter', 'fixup! ').all()).toEqual([]);
  });

  it('joins the messages for squash!, and takes the new one for amend!', () => {
    const message = (m: string) => branch('Add filter\n\nWhy.', m).all()[0].edit.plan.messages[one];
    expect(message('squash! Add filter\n\nAlso dates.')).toBe('Add filter\n\nWhy.\n\nAlso dates.');
    expect(message('squash! Add filter')).toBeUndefined();
    expect(message('amend! Add filter\n\nAdd filter bar\n\nBetter.')).toBe('Add filter bar\n\nBetter.');
  });

  it('goes by the title the draft has now, and ends when it is done', () => {
    const b = branch('Add filter', 'Sort', 'fixup! Add filter');
    expect(b.all({ ...b.plan, messages: { [three]: 'Filter by date' } })).toEqual([]);
    expect(b.all(b.all()[0].edit.plan)).toEqual([]);
    expect(b.all({ ...b.plan, steps: [[two], [three]], dropped: [one] })).toEqual([]);
  });
});

describe('suggestions from reverts', () => {
  const revert = (hash: string) => `Revert "x"\n\nThis reverts commit ${hash}.`;

  it('drops a commit together with the one that reverts it', () => {
    const [s] = branch('Try cache', 'Sort', revert(one)).all();
    expect(s.target).toBeNull();
    expect(s.edit.plan).toMatchObject({ steps: [[two]], dropped: [one, three] });
  });

  it('offers nothing when the other one is not on the branch, or has something folded in', () => {
    expect(branch('Sort', revert('f'.repeat(40))).all()).toEqual([]);
    const b = branch('Try cache', 'Sort', revert(one));
    expect(b.all({ ...b.plan, steps: [[one, two], [three]] })).toEqual([]);
  });
});

describe('takeAll', () => {
  it('is one edit, and leaves out what no longer fits', () => {
    const b = branch('Add filter', 'fixup! Add filter', 'Sort', 'fixup! Add filter');
    expect(takeAll(b.plan, b.commits, b.textsFor)).toMatchObject({ name: 'Took 2 suggestions', plan: { steps: [[one, two, four], [three]] } });
    // Reverted, and then reverted again: only one pair can go.
    const again = branch('Try cache', `Revert\n\nThis reverts commit ${one}.`, `Reapply\n\nThis reverts commit ${two}.`);
    expect(again.all()).toHaveLength(2);
    expect(takeAll(again.plan, again.commits, again.textsFor)).toMatchObject({ name: 'Took 1 suggestion', plan: { steps: [[three]] } });
    expect(takeAll({ ...b.plan, steps: [] }, b.commits, b.textsFor)).toBeNull();
  });

  it('keeps each message that is joined on the way', () => {
    const b = branch('Add filter', 'squash! Add filter\n\nDates.', 'squash! Add filter\n\nNames.');
    expect(takeAll(b.plan, b.commits, b.textsFor)!.plan.messages[one]).toBe('Add filter\n\nDates.\n\nNames.');
  });
});
