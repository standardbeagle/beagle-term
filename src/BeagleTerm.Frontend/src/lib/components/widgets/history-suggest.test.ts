import { describe, it, expect } from 'vitest';
import { putBack, type Plan, type Texts } from './history-edit';
import { foldAll, suggest, type Original } from './history-suggest';

const hashOf = (i: number): string => String(i + 1).repeat(40);

/** Commits by their whole messages, oldest first. */
function branch(...messages: string[]) {
  const commits: Original[] = messages.map((m, i) => ({ hash: hashOf(i), subject: m.split('\n')[0], message: m }));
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

  it('folds into the last part of a commit that is split, and never takes a part for the whole when it is reverted', () => {
    const texts: Texts = { subject: (h) => said[h].split('\n')[0], message: (h) => said[h] };
    const said: Record<string, string> = {
      [`${one}/1`]: 'Add filter', [`${one}/2`]: 'Add filter', [two]: `fixup! ${one.slice(0, 8)}`, [three]: 'fixup! Add filter',
      [`${four}/1`]: `Revert “x”\n\nThis reverts commit ${two}.`, [`${four}/2`]: `Revert “x”\n\nThis reverts commit ${two}.`,
    };
    const names = Object.keys(said);
    const commits: Original[] = names.map((hash) => ({ hash, subject: texts.subject(hash), message: said[hash] }));
    expect(suggest({ steps: names.map((n) => [n]), dropped: [], messages: {} }, commits, texts).map((s) => [s.hash, s.target]))
      .toEqual([[two, `${one}/2`], [three, `${one}/2`]]);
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

  it('leaves the message of another commit alone', () => {
    const b = branch('Page list\n\nWhy.', 'Add filter', 'amend! Add filter\n\nAdd filter bar');
    const [s] = b.all({ ...b.plan, steps: [[one, two], [three]] });
    expect(s.edit.plan).toMatchObject({ steps: [[one, two, three]], messages: {} });
    expect(s.reason).toContain('the new one is left out');
  });

  it('never replaces a message the user wrote, and joins to it', () => {
    const own = { [one]: 'Mine' };
    const amend = branch('Add filter', 'amend! Add filter\n\nAdd filter bar');
    expect(amend.all({ ...amend.plan, messages: own })[0].edit.plan.messages).toEqual(own);
    const squash = branch('Add filter', 'squash! Add filter\n\nDates.');
    expect(squash.all({ ...squash.plan, messages: own })[0].edit.plan.messages[one]).toBe('Mine\n\nDates.');
  });

  it('adds only to the message a commit was folded by hand to keep', () => {
    const b = branch('X\n\nold', 'amend! X\n\nN', 'squash! X\n\nS');
    const s = b.all({ ...b.plan, steps: [[one, two], [three]] })[0];
    expect(s.edit.plan.messages[one]).toBe('X\n\nold\n\nS');
  });

  it('offers no fixup that holds a message the user joined into it', () => {
    const b = branch('X', 'fixup! X', 'N\n\nWhy.');
    expect(b.all({ ...b.plan, steps: [[one], [two, three]], messages: { [two]: 'fixup! X\n\nN\n\nWhy.' } })).toEqual([]);
  });

  it('adds nothing twice when a commit was taken out and is folded again', () => {
    for (const [m, message] of [['squash! X\n\nS', 'X\n\nold\n\nS'], ['amend! X\n\nN', 'N']]) {
      const b = branch('X\n\nold', m);
      const out = putBack(b.all()[0].edit.plan, two, [one, two])!;
      const [again] = b.all(out);
      expect(again.edit.plan.messages[one]).toBe(message);
      expect(again.reason).toContain('already there');
    }
  });

  it('says whether the new message replaces or is added', () => {
    const b = branch('X\n\nold', 'squash! X', 'amend! X\n\nN');
    const last = b.all(b.all()[0].edit.plan)[0];
    expect(last.reason).toContain('is added');
    expect(last.edit.plan.messages[one]).toBe('X\n\nold\n\nN');
  });

  it('keeps trailers in one last paragraph, each once', () => {
    const b = branch('Add filter\n\nSigned-off-by: A', 'squash! Add filter\n\nSigned-off-by: A\nCo-authored-by: B');
    expect(b.all()[0].edit.plan.messages[one]).toBe('Add filter\n\nSigned-off-by: A\nCo-authored-by: B');
  });

  it('passes over a commit that is already in the base', () => {
    const b = branch('Add filter', 'Add filter', 'fixup! Add filter');
    b.commits[0].outcome = 'already-there';
    expect(b.all()[0].target).toBe(two);
    b.commits[1].outcome = 'already-there';
    expect(b.all()).toEqual([]);
  });

  it('keeps the order of the branch, whichever is taken first', () => {
    const b = branch('Add filter', 'squash! Add filter\n\nDates.', 'squash! Add filter\n\nNames.');
    const second = b.all()[1].edit.plan;
    expect(b.all(second)[0].edit.plan).toMatchObject({ steps: [[one, two, three]], messages: { [one]: 'Add filter\n\nDates.\n\nNames.' } });
  });

  it('offers no text from a host that sends no messages', () => {
    const b = branch('Add filter', 'squash! Add filter', 'fixup! Add filter');
    const texts: Texts = { ...b.textsFor(b.plan), message: () => null };
    expect(suggest(b.plan, b.commits.map((c) => ({ ...c, message: null })), texts).map((s) => s.hash)).toEqual([three]);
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

  it('offers nothing for a revert of several commits, or of part of one', () => {
    expect(branch('Try cache', 'Sort', `Revert two\n\nThis reverts commit ${one}.\nThis reverts commit ${two}.`).all()).toEqual([]);
    expect(branch('Try cache', `Revert\n\nThis reverts commit ${one} only for Windows.`).all()).toEqual([]);
    expect(branch('Try cache', `Revert\n\nThis reverts commit ${one}.\nAlso reverts abcdef12345.`).all()).toEqual([]);
    expect(branch('Try cache', `Revert\n\nThis reverts commit ${one.slice(0, 7)} (Try cache, 2026-12-01).`).all()).toHaveLength(1);
  });

  it('keeps the first commit when its revert was reverted', () => {
    const b = branch('Try cache\n\nWhy.', revert(one), revert(two));
    expect(b.all().map((s) => s.edit.plan.steps)).toEqual([[[one]]]);
  });

  it('offers nothing when the other one is not on the branch, or has something folded in', () => {
    expect(branch('Sort', revert('f'.repeat(40))).all()).toEqual([]);
    const b = branch('Try cache', 'Sort', revert(one));
    expect(b.all({ ...b.plan, steps: [[one, two], [three]] })).toEqual([]);
  });
});

describe('foldAll', () => {
  const all = (...m: string[]) => { const b = branch(...m); return foldAll(b.plan, b.commits, b.textsFor); };

  it('is one edit, without the drops', () => {
    expect(all('Add filter', 'fixup! Add filter', 'Sort', 'fixup! Add filter', `Revert\n\nThis reverts commit ${three}.`))
      .toMatchObject({ name: 'Took 2 suggested folds', count: 2, plan: { steps: [[one, two, four], [three], [hashOf(4)]], dropped: [] } });
    expect(all('Add filter', 'Sort')).toBeNull();
  });

  it('leaves a fold that would leave a message out to the user', () => {
    const made = all('X', 'fixup! X', `amend! ${two}\n\nN`)!;
    expect(made).toMatchObject({ count: 1, plan: { steps: [[one, two], [three]] } });
  });

  it('gives the message git gives', () => {
    const message = (...m: string[]) => all('X', ...m)!.plan.messages[one];
    expect(message('squash! X\n\nS', 'squash! X\n\nT')).toBe('X\n\nS\n\nT');
    expect(message('squash! X\n\nS', 'amend! X\n\nN')).toBe('X\n\nS\n\nN');
    expect(message('amend! X\n\nN', 'squash! X\n\nS')).toBe('N\n\nS');
    expect(message('amend! X\n\nN', 'amend! X\n\nM')).toBe('M');
  });
});
