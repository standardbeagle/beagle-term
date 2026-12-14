import { describe, it, expect } from 'vitest';
import { applyWatchEvent, keysToBase64, quickAnswers, quickAnswersFromLines, refusalText, rowRuns, KEYS, type ScreenState } from './screen-model';

const snap = (lines: string[], extra: Record<string, unknown> = {}) => ({
  type: 'snapshot',
  seq: 1,
  at: 0,
  processId: 'p1',
  reason: 'start',
  cols: 40,
  rows: lines.length,
  alt: false,
  cursor: { row: lines.length - 1, col: 0, visible: true },
  lines,
  ...extra
});

describe('applyWatchEvent', () => {
  it('a snapshot sets the whole screen at the desktop’s own geometry', () => {
    const s = applyWatchEvent(null, snap(['$ ls', 'a  b', ''], { state: 'idle' }))!;
    expect(s.cols).toBe(40);
    expect(s.rows).toBe(3);
    expect(s.lines).toEqual(['$ ls', 'a  b', '']);
    expect(s.state).toBe('idle');
    expect(s.exited).toBe(false);
  });

  it('carries the program’s input modes: from the snapshot, kept by a delta that does not name them', () => {
    let s = applyWatchEvent(null, snap(['x'], { alt: true, input: { mouse: 'any', encoding: 'sgr', appCursor: false } }));
    expect(s!.input).toEqual({ mouse: 'any', encoding: 'sgr', appCursor: false });
    s = applyWatchEvent(s, { type: 'delta', seq: 2, changes: [{ row: 0, text: 'y' }] });
    expect(s!.input?.mouse).toBe('any');
    s = applyWatchEvent(s, { type: 'delta', seq: 3, changes: [], input: { mouse: 'none', encoding: 'default', appCursor: true } });
    expect(s!.input).toEqual({ mouse: 'none', encoding: 'default', appCursor: true });
    expect(applyWatchEvent(null, snap(['x']))!.input).toBeNull();
  });

  it('a delta patches only the rows it names, and the cursor when it moved', () => {
    let s = applyWatchEvent(null, snap(['one', 'two', 'three']));
    s = applyWatchEvent(s, {
      type: 'delta', seq: 2, at: 1,
      changes: [{ row: 1, text: 'TWO', runs: [{ t: 'TWO', fg: 1 }] }],
      cursor: { row: 1, col: 3, visible: true }
    })!;
    expect(s.lines).toEqual(['one', 'TWO', 'three']);
    expect(s.cursor).toEqual({ row: 1, col: 3, visible: true });
    expect(rowRuns(s, 1)).toEqual([{ t: 'TWO', fg: 1 }]);
    expect(rowRuns(s, 0)).toBeNull();
  });

  it('a delta before any snapshot, or naming a row off the screen, changes nothing', () => {
    expect(applyWatchEvent(null, { type: 'delta', seq: 2, changes: [{ row: 0, text: 'x' }] })).toBeNull();
    const s = applyWatchEvent(null, snap(['a']))!;
    const t = applyWatchEvent(s, { type: 'delta', seq: 2, changes: [{ row: 5, text: 'x' }] })!;
    expect(t.lines).toEqual(['a']);
  });

  it('state and exit say what the program is doing; a malformed line is ignored', () => {
    let s = applyWatchEvent(null, snap(['a']));
    s = applyWatchEvent(s, { type: 'state', seq: 2, state: 'needs-input', from: 'working' });
    expect(s!.state).toBe('needs-input');
    s = applyWatchEvent(s, { type: 'exit', seq: 3, exitCode: 0 });
    expect(s!.exited).toBe(true);
    expect(s!.exitCode).toBe(0);
    expect(applyWatchEvent(s, 'nonsense')).toBe(s);
    expect(applyWatchEvent(s, { type: 'snapshot', cols: 'x' })).toBe(s);
  });

  it('runs that do not spell the row are not drawn styled', () => {
    const s = applyWatchEvent(null, snap(['hello'], { runs: [[{ t: 'help' }]] }))!;
    expect(rowRuns(s, 0)).toBeNull();
  });

  it('refuses a screen larger than any terminal', () => {
    expect(applyWatchEvent(null, { ...snap(['a']), rows: 100000 })).toBeNull();
  });
});

const screenOf = (lines: string[], cursorRow = lines.length - 1): ScreenState =>
  applyWatchEvent(null, snap(lines, { cursor: { row: cursorRow, col: 0, visible: true } }))!;

describe('quickAnswers', () => {
  it('reads a Claude Code permission menu: each entry is its digit', () => {
    const s = screenOf([
      '╭──────────────────────────────╮',
      '│ Bash command                 │',
      '│   rm -rf build               │',
      '│ Do you want to proceed?      │',
      '│ ❯ 1. Yes                     │',
      '│   2. Yes, and don’t ask again │',
      '│   3. No, and tell Claude what to do differently (esc) │',
      '╰──────────────────────────────╯'
    ]);
    const answers = quickAnswers(s);
    expect(answers.map((a) => a.keys)).toEqual(['1', '2', '3']);
    expect(answers[0].label).toBe('1. Yes');
    expect(answers[2].label.startsWith('3. No')).toBe(true);
  });

  it('takes the last menu on screen, not a numbered list in prose above it', () => {
    const s = screenOf(['Steps:', '1. build', '2. test', '3. ship', '', 'Pick one:', '❯ 1. Ship', '  2. Wait']);
    expect(quickAnswers(s).map((a) => a.label)).toEqual(['1. Ship', '2. Wait']);
  });

  it('finds a menu drawn at the top of a tall, otherwise blank screen', () => {
    const menu = ['agent-x', '', '│ Do you want to proceed? │', '│ ❯ 1. Yes │', '│   2. Yes, and don’t ask again │', '│   3. No │'];
    const s = screenOf([...menu, ...Array<string>(40).fill('')], menu.length - 1);
    expect(quickAnswers(s).map((a) => a.keys)).toEqual(['1', '2', '3']);
  });

  it('a menu with more than a screenful of output drawn below it is history, not the question', () => {
    const s = screenOf(['❯ 1. Yes', '  2. No', ...Array.from({ length: 30 }, (_, i) => `line ${i}`)]);
    expect(quickAnswers(s)).toEqual([]);
  });

  it('a single numbered row, or one that skips a number, is not a menu', () => {
    expect(quickAnswers(screenOf(['1. only one']))).toEqual([]);
    expect(quickAnswers(screenOf(['1. a', '3. c']))).toEqual([]);
  });

  it('a [Y/n] prompt on the cursor row offers Yes and No, each with Enter', () => {
    const s = screenOf(['Reading package lists...', 'Do you want to continue? [Y/n] ']);
    expect(quickAnswers(s)).toEqual([
      { label: 'Yes', keys: 'y\r' },
      { label: 'No', keys: 'n\r' }
    ]);
  });

  it('a [Y/n] anywhere but the cursor row is prose', () => {
    expect(quickAnswers(screenOf(['Do you want to continue? [Y/n] ', '$ '], 1))).toEqual([]);
  });

  it('an ended terminal offers nothing', () => {
    const s = applyWatchEvent(screenOf(['❯ 1. Yes', '  2. No']), { type: 'exit', seq: 9 });
    expect(quickAnswers(s)).toEqual([]);
  });
});

describe('the key bar and the wire', () => {
  it('sends the bytes a terminal reads for each key', () => {
    expect(KEYS.enter.keys).toBe('\r');
    expect(KEYS.esc.keys).toBe('\x1b');
    expect(KEYS.ctrlC.keys).toBe('\x03');
    expect(KEYS.up.keys).toBe('\x1b[A');
  });

  it('encodes keys as UTF-8 base64', () => {
    expect(keysToBase64('1')).toBe('MQ==');
    expect(atob(keysToBase64('é'))).toBe('\xc3\xa9');
  });

  it('says a refusal in the phone’s words, and passes an unknown one through', () => {
    expect(refusalText('secret-prompt')).toMatch(/password/);
    expect(refusalText('draft-present')).toMatch(/unsent line/);
    expect(refusalText('not-an-agent')).toMatch(/Full terminal/);
    expect(refusalText('something-new', 'Server words')).toBe('Server words');
  });
});

describe('quickAnswersFromLines (the inbox card’s one-tap answers)', () => {
  it('reads a menu from a prompt preview, and a yes/no on its last line', () => {
    expect(quickAnswersFromLines([' Do you want to proceed?', ' ❯ 1. Yes', '   2. Yes, and don’t ask again', '   3. No'])).toEqual([
      { label: '1. Yes', keys: '1' },
      { label: '2. Yes, and don’t ask again', keys: '2' },
      { label: '3. No', keys: '3' }
    ]);
    expect(quickAnswersFromLines(['Overwrite file? [y/N]'])).toEqual([
      { label: 'Yes', keys: 'y\r' },
      { label: 'No', keys: 'n\r' }
    ]);
    expect(quickAnswersFromLines(['just text'])).toEqual([]);
    expect(quickAnswersFromLines(undefined)).toEqual([]);
  });
});
