import { describe, expect, it } from 'vitest';
import { arrowKey, cellAt, dragAction, notchBytes, parseInputModes, wheelReport, type InputModes } from './drag-scroll';

const modes = (m: Partial<InputModes>): InputModes => ({ mouse: 'none', encoding: 'default', appCursor: false, ...m });

describe('what a drag sends, by the program’s modes', () => {
  it('a full-screen Claude Code (alt, ?1003 + SGR): SGR wheel reports at the cell', () => {
    const m = modes({ mouse: 'any', encoding: 'sgr' });
    expect(dragAction(m, true)).toBe('wheel');
    expect(notchBytes('up', { col: 50, row: 10 }, m, true)).toBe('\x1b[<64;50;10M');
    expect(notchBytes('down', { col: 1, row: 1 }, m, true)).toBe('\x1b[<65;1;1M');
  });

  it.each(['vt200', 'button', 'any'] as const)('mouse %s reports the wheel, in either buffer', (mouse) => {
    expect(dragAction(modes({ mouse, encoding: 'sgr' }), false)).toBe('wheel');
  });

  it('spells the report in the encoding the program asked for', () => {
    expect(wheelReport('up', 3, 4, 'default')).toBe('\x1b[M`#$');
    expect(wheelReport('down', 3, 4, 'urxvt')).toBe('\x1b[97;3;4M');
    expect(wheelReport('up', 300, 4, 'utf8')).toBe(`\x1b[M\`${String.fromCharCode(332)}$`);
    // X10 bytes cannot carry column 224+.
    expect(wheelReport('up', 300, 4, 'default')).toBeNull();
    expect(wheelReport('up', 3, 4, 'sgr-pixels')).toBeNull();
  });

  it('the alternate screen without mouse reporting: arrows, as xterm’s alternate scroll, in the DECCKM spelling', () => {
    expect(dragAction(modes({}), true)).toBe('arrows');
    expect(notchBytes('up', { col: 1, row: 1 }, modes({}), true)).toBe('\x1b[A');
    expect(notchBytes('down', { col: 1, row: 1 }, modes({ appCursor: true }), true)).toBe('\x1bOB');
    expect(arrowKey('up', true)).toBe('\x1bOA');
  });

  it('the normal buffer without mouse, X10-only, sgr-pixels and unknown modes send nothing', () => {
    expect(dragAction(modes({}), false)).toBe('none');
    expect(dragAction(modes({ mouse: 'x10' }), false)).toBe('none');
    expect(dragAction(modes({ mouse: 'any', encoding: 'sgr-pixels' }), true)).toBe('none');
    // A daemon too old to say: Claude Code would read a guessed Up as "recall the last prompt".
    expect(dragAction(null, true)).toBe('none');
    expect(notchBytes('up', { col: 1, row: 1 }, null, true)).toBeNull();
  });
});

describe('the watch line’s input modes', () => {
  it('parses what the daemon sends, and refuses what it does not', () => {
    expect(parseInputModes({ mouse: 'any', encoding: 'sgr', appCursor: true })).toEqual(modes({ mouse: 'any', encoding: 'sgr', appCursor: true }));
    expect(parseInputModes({ mouse: 'vt200' })).toEqual(modes({ mouse: 'vt200' }));
    expect(parseInputModes({ mouse: 'weird' })).toBeNull();
    expect(parseInputModes(undefined)).toBeNull();
  });
});

describe('the cell under a finger', () => {
  it('maps the grid box to 1-based cells and clamps a stray finger', () => {
    const rect = { left: 10, top: 20, width: 800, height: 400 };
    expect(cellAt({ x: 10, y: 20 }, rect, 80, 40)).toEqual({ col: 1, row: 1 });
    expect(cellAt({ x: 10 + 795, y: 20 + 395 }, rect, 80, 40)).toEqual({ col: 80, row: 40 });
    expect(cellAt({ x: 10 + 105, y: 20 + 55 }, rect, 80, 40)).toEqual({ col: 11, row: 6 });
    expect(cellAt({ x: -50, y: 9999 }, rect, 80, 40)).toEqual({ col: 1, row: 40 });
    expect(cellAt({ x: 5, y: 5 }, { left: 0, top: 0, width: 0, height: 0 }, 80, 40)).toEqual({ col: 1, row: 1 });
  });
});
