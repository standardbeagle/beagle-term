import { describe, expect, it } from 'vitest';
import { QuestionAnswers, questionAnswersOf } from './question-answers';

const CURSOR = '\x1b[4;18R';

describe('QuestionAnswers', () => {
  it('two windows give their replies to one question the same name', () => {
    const [a, b] = [new QuestionAnswers(), new QuestionAnswers()];
    // The second window has more output waiting; what is parsed now is the same frame.
    a.written(7);
    b.written(7);
    b.written(8);
    expect(a.nameOf(CURSOR)).toEqual({ seq: 7, text: CURSOR, index: 0, asks: '\x1b[R' });
    expect(b.nameOf(CURSOR)).toEqual({ seq: 7, text: CURSOR, index: 0, asks: '\x1b[R' });
  });

  it('tells questions apart that ask the same, in one frame and in the next', () => {
    const a = new QuestionAnswers();
    a.written(7);
    a.written(9);
    expect([a.nameOf(CURSOR), a.nameOf(CURSOR)]).toEqual([{ seq: 7, text: CURSOR, index: 0, asks: '\x1b[R' }, { seq: 7, text: CURSOR, index: 1, asks: '\x1b[R' }]);
    a.parsed();
    expect(a.nameOf(CURSOR)).toEqual({ seq: 9, text: CURSOR, index: 0, asks: '\x1b[R' });
  });

  it('a window that saw only the second question does not take the name of the first', () => {
    const [saw, opened] = [new QuestionAnswers(), new QuestionAnswers()];
    // The frame holds the end of a cursor question and a status question; the second window has no beginning for the first.
    saw.written(42);
    opened.written(42);
    const status = opened.nameOf('\x1b[0n');
    expect(saw.nameOf(CURSOR)).not.toEqual(status);
    expect(saw.nameOf('\x1b[0n')).toEqual(status);
  });

  it('windows that answer a question differently give it the same name', () => {
    const question = (n: ReturnType<QuestionAnswers['nameOf']>) => n && { seq: n.seq, asks: n.asks ?? n.text, index: n.index };
    for (const [one, other] of [
      ['\x1b[5;18R', '\x1b[7;18R'], ['\x1b[?5;18R', '\x1b[?7;18R'], ['\x1b[8;24;80t', '\x1b[8;24;60t'],
      ['\x1b]11;rgb:0000/0000/0000\x07', '\x1b]11;rgb:ffff/ffff/ffff\x07'],
      ['\x1b]4;1;rgb:0000/0000/0000\x1b\\', '\x1b]4;1;rgb:ffff/ffff/ffff\x1b\\'], ['\x1b[?997;1n', '\x1b[?997;2n'],
    ]) {
      const [a, b] = [new QuestionAnswers(), new QuestionAnswers()];
      a.written(7);
      b.written(7);
      expect(question(a.nameOf(one))).toEqual(question(b.nameOf(other)));
      // Asked again in the same frame, it is the second one in both.
      expect(question(a.nameOf(other))).toEqual({ ...question(b.nameOf(one))!, index: 1 });
    }
  });

  it('keeps questions apart that ask for different things', () => {
    const a = new QuestionAnswers();
    a.written(7);
    const names = ['\x1b[5;18R', '\x1b[?5;18R', '\x1b[4;24;80t', '\x1b[8;24;80t', '\x1b]10;rgb:0/0/0\x07', '\x1b]11;rgb:0/0/0\x07',
      '\x1b]4;1;rgb:0/0/0\x07', '\x1b]4;2;rgb:0/0/0\x07', '\x1b[?1;2c', '\x1b[0n', '\x1b[?2026;2$y', '\x1b[?2027;2$y'].map((r) => a.nameOf(r)!);
    expect(new Set(names.map((n) => n.asks ?? n.text)).size).toBe(names.length);
    expect(names.every((n) => n.index === 0)).toBe(true);
  });

  it('says how large the terminal is that says where its cursor is', () => {
    const a = questionAnswersOf({ cols: 60, rows: 24, _core: { coreService: { onUserInput: () => ({ dispose() {} }) } } })!;
    a.written(7);
    expect(a.nameOf(CURSOR)).toEqual({ seq: 7, text: CURSOR, index: 0, asks: '\x1b[R', cols: 60, rows: 24 });
    expect(a.nameOf('\x1b[0n')).toEqual({ seq: 7, text: '\x1b[0n', index: 0 });
  });

  it('does not name a clipboard, nor a reply too long for a name', () => {
    const a = new QuestionAnswers();
    a.written(7);
    expect(a.nameOf('\x1b]52;c;YQ==\x07')).toBeUndefined();
    expect(a.nameOf('x'.repeat(65))).toBeUndefined();
  });

  it('never names what the user types, even the bytes of a reply while output is parsed', () => {
    const a = new QuestionAnswers();
    a.written(7);
    a.userInput();
    expect(a.nameOf('\x1b[1;2R')).toBeUndefined();
    expect(a.nameOf(CURSOR)).toEqual({ seq: 7, text: CURSOR, index: 0, asks: '\x1b[R' });
  });

  it('does not name a focus report, nor anything outside output or in a frame without a number', () => {
    const a = new QuestionAnswers();
    expect(a.nameOf(CURSOR)).toBeUndefined();
    a.written(undefined);
    expect(a.nameOf(CURSOR)).toBeUndefined();
    a.parsed();
    a.written(3);
    expect(a.nameOf('\x1b[I')).toBeUndefined();
    expect(a.nameOf('\x1b[O')).toBeUndefined();
    expect(a.nameOf(CURSOR)).toEqual({ seq: 3, text: CURSOR, index: 0, asks: '\x1b[R' });
  });

  it('names nothing with a terminal that does not say whose input it is', () => {
    expect(questionAnswersOf({})).toBeUndefined();
    let say = () => {};
    const a = questionAnswersOf({ _core: { coreService: { onUserInput: (l: () => void) => { say = l; return { dispose() {} }; } } } })!;
    a.written(1);
    say();
    expect(a.nameOf('x')).toBeUndefined();
  });
});
