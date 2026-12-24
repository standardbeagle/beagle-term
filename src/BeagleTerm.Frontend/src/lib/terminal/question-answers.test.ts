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
    expect(a.nameOf(CURSOR)).toEqual({ seq: 7, text: CURSOR, index: 0 });
    expect(b.nameOf(CURSOR)).toEqual({ seq: 7, text: CURSOR, index: 0 });
  });

  it('tells questions apart that ask the same, in one frame and in the next', () => {
    const a = new QuestionAnswers();
    a.written(7);
    a.written(9);
    expect([a.nameOf(CURSOR), a.nameOf(CURSOR)]).toEqual([{ seq: 7, text: CURSOR, index: 0 }, { seq: 7, text: CURSOR, index: 1 }]);
    a.parsed();
    expect(a.nameOf(CURSOR)).toEqual({ seq: 9, text: CURSOR, index: 0 });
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

  it('two answers to one question asked twice, with a change between, have two names', () => {
    const [saw, opened] = [new QuestionAnswers(), new QuestionAnswers()];
    const [black, white] = ['\x1b]11;rgb:0000/0000/0000\x07', '\x1b]11;rgb:ffff/ffff/ffff\x07'];
    saw.written(42);
    opened.written(42);
    const second = opened.nameOf(white);
    expect(saw.nameOf(black)).not.toEqual(second);
    expect(saw.nameOf(white)).toEqual(second);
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
    expect(a.nameOf(CURSOR)).toEqual({ seq: 7, text: CURSOR, index: 0 });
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
    expect(a.nameOf(CURSOR)).toEqual({ seq: 3, text: CURSOR, index: 0 });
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
