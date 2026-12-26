import { describe, expect, it } from 'vitest';
import { answer, editable, extractAnswer, hasMarks, hunks, lineEnd, settle, written, type Question } from './history-answers';
import type { Plan } from './history-edit';

const [X, Y] = ['1'.repeat(40), '2'.repeat(40)];
const merged = `top\n<<<<<<< ${X}\nmain\n=======\nmine\n>>>>>>> ${Y}\nend\n`;
const question = (text: string | null = merged): Question =>
  ({ path: 'src/a.txt', base: X, belowHash: Y, commitHash: null, canAnswer: true, merged: text });

describe('settling a conflict', () => {
  it('names both sides in words and takes either', () => {
    const text = editable(question())!;
    expect(text).not.toContain(X);
    const [hunk] = hunks(text);
    expect([hunk.below, hunk.commit]).toEqual([['main'], ['mine']]);
    expect(settle(text, hunk, hunk.below)).toBe('top\nmain\nend\n');
    expect(settle(text, hunk, hunk.commit)).toBe('top\nmine\nend\n');
    expect(hasMarks(text)).toBe(true);
    expect(hasMarks('top\nmine\nend\n')).toBe(false);
  });

  it('leaves out the text from before both, and finds every place', () => {
    const three = merged.replace('=======', `||||||| ${X}:old.txt\nbefore\n=======`);
    const found = hunks(editable(question(three + three))!);
    expect(found.map((h) => [h.below, h.commit])).toEqual([[['main'], ['mine']], [['main'], ['mine']]]);
  });

  it('takes a side that has no lines', () => {
    const text = editable(question(merged.replace('mine\n', '')))!;
    const [hunk] = hunks(text);
    expect(settle(text, hunk, hunk.commit)).toBe('top\nend\n');
  });

  it('gives a file back with the line ends it had', () => {
    const windows = question(merged.replace(/\n/g, '\r\n'));
    const text = editable(windows)!;
    expect(text).not.toContain('\r');
    expect(written(windows, settle(text, hunks(text)[0], ['mine']))).toBe('top\r\nmine\r\nend\r\n');
  });

  it('does not offer to edit what a text box would change, or marks it does not know', () => {
    expect(lineEnd('a\r\nb\n')).toBeNull();
    expect(editable(question(merged.replace('top\n', 'top\r\n')))).toBeNull();
    expect(editable(question(merged.replace(/[<>=]{7}/g, (m) => m + m)))).toBeNull();
    expect(editable(question(null))).toBeNull();
  });

  it('sees half a mark that was left', () => {
    const text = editable(question())!;
    expect(hasMarks(text.replace(/^<.*\n/m, ''))).toBe(true);
    expect(hunks(text.replace(/^<.*\n/m, ''))).toEqual([]);
  });
});

describe('answers in a plan', () => {
  const plan: Plan = { steps: [], dropped: [], messages: {} };

  it('replaces the answer to the same question only, and can take it back', () => {
    const other = { ...question(), belowHash: X };
    const both = answer(answer(plan, question(), 'below'), other, 'commit');
    const changed = answer(both, question(), 'text', 'new');
    expect(changed.answers!.map((a) => [a.belowHash, a.take, a.text])).toEqual([[X, 'commit', null], [Y, 'text', 'new']]);
    expect(changed.answers![1]).toEqual({ path: 'src/a.txt', base: X, belowHash: Y, commitHash: null, take: 'text', text: 'new' });
    expect(answer(changed, question()).answers!.map((a) => a.belowHash)).toEqual([X]);
  });

  it('ignores a kind of answer it does not know', () => {
    expect(extractAnswer({ path: 'a', take: 'magic' })).toBeNull();
  });
});
