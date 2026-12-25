import { describe, expect, it } from 'vitest';
import { actionForKey, drop, edit, foldDown, move, putBack, type Action, type Plan } from './history-edit';

const plan = (steps: string, dropped = ''): Plan =>
  ({ steps: steps.split(' ').filter(Boolean).map((s) => s.split('+')), dropped: dropped.split(' ').filter(Boolean) });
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

  it('never loses a commit or has one twice, whatever is done', () => {
    let p = plan('a b c d');
    const actions: Action[] = ['up', 'fold', 'drop', 'back', 'down', 'fold', 'back', 'up'];
    for (let i = 0; i < 400; i++) {
      p = edit(actions[(i * 5) % actions.length], p, order[(i * 7 + (i >> 3)) % 4], order, (h) => h)?.plan ?? p;
      expect([...p.steps.flat(), ...p.dropped].sort()).toEqual(order);
      expect(p.steps.every((s) => s.length)).toBe(true);
    }
  });
});

describe('the name of an edit', () => {
  const subject = (h: string) => (h === 'a' ? `${'🦴'.repeat(60)}` : `Add\t${h}`);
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
  expect(key({ key: 'f', ctrlKey: true })).toBeNull();
  expect(key({ key: 'd', metaKey: true })).toBeNull();
});
