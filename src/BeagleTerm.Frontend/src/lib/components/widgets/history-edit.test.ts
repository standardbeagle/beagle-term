import { describe, expect, it } from 'vitest';
import { actionForKey, drop, edit, editAll, foldAllInto, foldDown, foldInto, joinMessages, move, moveAfter, moveAllAfter, putBack, putIn, reword, titleOf, type Action, type Plan } from './history-edit';

const plan = (steps: string, dropped = ''): Plan =>
  ({ steps: steps.split(' ').filter(Boolean).map((s) => s.split('+')), dropped: dropped.split(' ').filter(Boolean), messages: {} });
const texts = (subject: (h: string) => string, message: (h: string) => string | null = subject) => ({ subject, message });
const text = (p: Plan | null) => p && `${p.steps.map((s) => s.join('+')).join(' ')} | ${p.dropped.join(' ')}`;
const order = ['a', 'b', 'c', 'd'];

describe('editing a plan', () => {
  it('moves a commit with everything folded into it, and stops at the ends', () => {
    expect(text(move(plan('a b+c d'), 'b', 1))).toBe('a d b+c | ');
    expect(text(move(plan('a b+c d'), 'b', -1))).toBe('b+c a d | ');
    expect(move(plan('a b'), 'b', 1)).toBeNull();
    expect(move(plan('a b'), 'a', -1)).toBeNull();
  });

  it('folds into the commit below, whose message stays', () => {
    expect(text(foldDown(plan('a+b c+d'), 'c'))).toBe('a+b+c+d | ');
    expect(foldDown(plan('a b'), 'a')).toBeNull();
  });

  it('drops a commit with what is folded into it', () => {
    expect(text(drop(plan('a b+c d'), 'b'))).toBe('a d | b c');
  });

  it('puts a dropped commit back after the one it followed, wherever that is now', () => {
    expect(text(putBack(plan('c a', 'b d'), 'b', order))).toBe('c a b | d');
    expect(text(putBack(plan('c d', 'a b'), 'b', order))).toBe('b c d | a');
    expect(text(putBack(plan('d a+b', 'c'), 'c', order))).toBe('d a+b c | ');
  });

  it('takes a folded commit out beside the one it was in', () => {
    expect(text(putBack(plan('c+a+b d'), 'a', order))).toBe('c+b a d | ');
    expect(putBack(plan('a b'), 'a', order)).toBeNull();
  });

  it('folds into any other commit, which keeps its place', () => {
    expect(text(foldInto(plan('a b+c d'), 'b', 'd'))).toBe('a d+b+c | ');
    expect(text(foldInto(plan('a b c'), 'c', 'a'))).toBe('a+c b | ');
    expect(foldInto(plan('a+b c'), 'a', 'b')).toBeNull();
    expect(foldInto(plan('a b', 'c'), 'a', 'c')).toBeNull();
  });

  it('moves a commit to right after another one, or first', () => {
    expect(text(moveAfter(plan('a b c d'), 'a', 'c'))).toBe('b c a d | ');
    expect(text(moveAfter(plan('a b c d'), 'd', 'a'))).toBe('a d b c | ');
    expect(text(moveAfter(plan('a b c'), 'c', null))).toBe('c a b | ');
    expect(moveAfter(plan('a b'), 'b', 'a')).toBeNull();
    expect(moveAfter(plan('a b'), 'a', null)).toBeNull();
    expect(moveAfter(plan('a b'), 'a', 'gone')).toBeNull();
  });

  it('keeps every written message, whatever is done to the plan after', () => {
    let p: Plan = reword(plan('a b c d'), 'c', 'New', 'c')!;
    for (const action of ['up', 'fold', 'back', 'drop', 'back'] as const) p = edit(action, p, 'c', order, texts((h) => h))?.plan ?? p;
    expect(p.messages).toEqual({ c: 'New' });
  });

  it('never loses a commit or has one twice, whatever is done', () => {
    let p = plan('a b c d');
    const actions: Action[] = ['up', 'fold', 'drop', 'back', 'down', 'squash', 'back', 'up'];
    for (let i = 0; i < 400; i++) {
      const [one, other] = [order[(i * 7 + (i >> 3)) % 4], order[(i * 3 + 1) % 4]];
      p = edit(actions[(i * 5) % actions.length], p, one, order, texts((h) => h))?.plan ?? p;
      if (i % 9 === 0) p = foldInto(p, one, other) ?? p;
      if (i % 5 === 0) p = moveAfter(p, one, i % 2 ? other : null) ?? p;
      expect([...p.steps.flat(), ...p.dropped].sort()).toEqual(order);
      expect(p.steps.every((s) => s.length)).toBe(true);
    }
  });
});

describe('messages', () => {
  it('has nothing to change when the text is the one the commit had', () => {
    const p = reword(plan('a'), 'a', 'New\r\n\r\nWhy \n\n', 'Old')!;
    expect(p.messages).toEqual({ a: 'New\n\nWhy' });
    expect(reword(p, 'a', 'New\n\nWhy', 'Old')).toBeNull();
    expect(reword(p, 'a', 'Old\n', 'Old')!.messages).toEqual({});
    expect(reword(p, 'a', ' \n ', 'Old')).toBeNull();
  });

  it('joins two, with the trailers of both once at the end', () => {
    expect(joinMessages('Add filter\n\nWhy.\n\nFixes: 1\nSigned-off-by: A <a@example.com>\n', 'Sort: list\n\nSigned-off-by: A <a@example.com>'))
      .toBe('Add filter\n\nWhy.\n\nSort: list\n\nFixes: 1\nSigned-off-by: A <a@example.com>');
    expect(joinMessages('a', 'b')).toBe('a\n\nb');
  });

  it('squashes into the commit below with both messages, but not without knowing them', () => {
    const made = edit('squash', plan('a b'), 'b', order, texts((h) => h, (h) => `${h}\n\nbody ${h}`))!;
    expect(text(made.plan)).toBe('a+b | ');
    expect(made.plan.messages).toEqual({ a: 'a\n\nbody a\n\nb\n\nbody b' });
    expect(edit('squash', plan('a b'), 'b', order, texts((h) => h, () => null))).toBeNull();
  });

  it('takes the title as git does', () => {
    expect(titleOf('\n\nOne  \ntwo\n \nbody')).toBe('One two');
    expect(titleOf('One')).toBe('One');
    expect(titleOf(' \n')).toBe('');
  });
});

describe('the name of an edit', () => {
  const subject = texts((h) => (h === 'a' ? `${'🦴'.repeat(60)}` : `Add\t${h}`));
  it('says what was done, on one line, without half a character', () => {
    expect(edit('fold', plan('a b'), 'b', order, subject)?.name).toBe(`Folded “Add b” into “${'🦴'.repeat(47)}…”`);
    expect(edit('back', plan('a', 'b'), 'b', order, subject)?.name).toBe('Put back “Add b”');
    expect(edit('back', plan('a+b'), 'b', order, subject)?.name).toBe('Took out “Add b”');
  });
  it('is not there for what cannot be done', () => {
    expect(edit('drop', plan('a+b'), 'b', order, subject)).toBeNull();
    expect(edit('fold', plan('a b'), 'a', order, subject)).toBeNull();
  });
});

it('reads Alt+J by its place, and leaves other shortcuts alone', () => {
  const key = (k: Partial<KeyboardEvent>) =>
    actionForKey({ code: '', key: '', altKey: false, ctrlKey: false, metaKey: false, shiftKey: false, ...k });
  expect(key({ altKey: true, code: 'KeyJ', key: '∆' })).toBe('down');
  expect(key({ altKey: true, key: 'ArrowUp' })).toBe('up');
  expect(key({ key: 'f' })).toBe('fold');
  expect(key({ key: 's' })).toBe('squash');
  expect(key({ key: 'f', ctrlKey: true })).toBeNull();
  expect(key({ key: 'd', metaKey: true })).toBeNull();
});

describe('editing several commits at once', () => {
  const named = (p: Plan) => texts((h) => h.toUpperCase(), (h) => p.messages[h] ?? h.toUpperCase());
  const all = (action: Action, p: Plan, hashes: string[]) => editAll(action, p, hashes, order, named);

  it('moves them together, and not at all when one of them cannot', () => {
    expect(all('up', plan('a b c d'), ['b', 'c'])).toMatchObject({ name: 'Moved 2 commits up', plan: plan('a d b c') });
    expect(all('down', plan('a b c d'), ['b', 'c'])).toMatchObject({ name: 'Moved 2 commits down', plan: plan('b c a d') });
    expect(all('up', plan('a b c d'), ['c', 'd'])).toBeNull();
    expect(all('down', plan('a b c d'), ['a', 'b'])).toBeNull();
  });

  it('folds and joins them oldest first', () => {
    expect(all('fold', plan('a b c d'), ['b', 'c'])).toMatchObject({ name: 'Folded 2 commits into “A”', plan: plan('a+b+c d') });
    const joined = all('squash', plan('a b c d'), ['b', 'c'])!;
    expect(joined.name).toBe('Joined 2 commits with “A”');
    expect(joined.plan.messages).toEqual({ a: 'A\n\nB\n\nC' });
    expect(text(all('drop', plan('a b c d'), ['b', 'c'])!.plan)).toBe('a d | b c');
  });

  it('is the plain edit for one commit', () => {
    expect(all('up', plan('a b'), ['a'])).toEqual(edit('up', plan('a b'), 'a', order, named(plan('a b'))));
    expect(all('up', plan('a b'), [])).toBeNull();
  });

  it('folds them into any commit but one of their own', () => {
    const p = plan('a b c d');
    expect(foldAllInto(p, ['a', 'b'], 'd', named(p))).toMatchObject({ name: 'Folded 2 commits into “D”', plan: plan('c d+a+b') });
    expect(foldAllInto(p, ['a', 'b'], 'b', named(p))).toBeNull();
    expect(foldAllInto(p, ['a', 'b'], 'a', named(p))).toBeNull();
  });

  it('puts them after another commit in their order, or says there is nothing to do', () => {
    const p = plan('a b c d');
    expect(moveAllAfter(p, ['a', 'b'], 'd', named(p))).toMatchObject({ name: 'Moved 2 commits', plan: plan('c d a b') });
    expect(moveAllAfter(p, ['c', 'd'], null, named(p))!.plan).toEqual(plan('c d a b'));
    expect(moveAllAfter(p, ['b', 'c'], 'a', named(p))).toBeNull();
    expect(moveAllAfter(p, ['b'], 'c', named(p))!.name).toBe('Moved “B”');
  });
});

describe('a changed file in a commit', () => {
  const p = plan('a b+c', 'd');
  const named = texts((h) => h.toUpperCase(), (h) => h);

  it('goes into one commit at a time, and can stay out again', () => {
    const one = putIn(p, 'src/x.ts', 'a', named)!;
    expect(one).toMatchObject({ name: 'Put x.ts into “A”', plan: { uncommitted: [{ path: 'src/x.ts', into: 'a' }] } });
    const other = putIn(one.plan, 'src/x.ts', 'c', named)!;
    expect(other.plan.uncommitted).toEqual([{ path: 'src/x.ts', into: 'c' }]);
    expect(putIn(other.plan, 'src/x.ts', null, named)).toMatchObject({ name: 'Left x.ts uncommitted', plan: { uncommitted: [] } });
  });

  it('has nothing to do where it is already, or in a dropped commit', () => {
    expect(putIn(p, 'x', null, named)).toBeNull();
    expect(putIn(p, 'x', 'd', named)).toBeNull();
    expect(putIn(putIn(p, 'x', 'a', named)!.plan, 'x', 'a', named)).toBeNull();
  });
});
