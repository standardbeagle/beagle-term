import { describe, it, expect } from 'vitest';
import { computeShrinkHeight, computeLiveFitHeight, nextMaxCursorY, hasDrawn, cardWindow, type ShrinkBuffer } from './pty-shrink';

describe('nextMaxCursorY', () => {
  it('tracks the furthest row on the normal screen', () => {
    expect(nextMaxCursorY(2, { type: 'normal', baseY: 10, cursorY: 3 })).toBe(13);
    expect(nextMaxCursorY(20, { type: 'normal', baseY: 0, cursorY: 3 })).toBe(20);
  });

  it('ignores a full-screen program: htop parks its cursor on the last row', () => {
    // Counted, an exited htop kept its full height over an empty normal screen.
    expect(nextMaxCursorY(0, { type: 'alternate', baseY: 0, cursorY: 17 })).toBe(0);
  });
});

/** Helper to build a mock buffer from an array of line strings. */
function mockBuffer(lines: string[]): ShrinkBuffer {
  return {
    length: lines.length,
    getLine(y: number) {
      if (y < 0 || y >= lines.length) return undefined;
      return { translateToString: (_trimRight?: boolean) => lines[y] };
    },
  };
}

const CELL_H = 16;
const BORDER = 2;

describe('computeShrinkHeight', () => {
  it('single line of output', () => {
    const buf = mockBuffer(['hello']);
    const { usedLines, height } = computeShrinkHeight(buf, CELL_H, BORDER);
    expect(usedLines).toBe(1);
    expect(height).toBe(1 * CELL_H + BORDER); // 18
  });

  it('single line followed by blank lines', () => {
    const buf = mockBuffer(['hello', '', '   ', '']);
    const { usedLines, height } = computeShrinkHeight(buf, CELL_H, BORDER);
    expect(usedLines).toBe(1);
    expect(height).toBe(1 * CELL_H + BORDER);
  });

  it('multiple lines of output', () => {
    const buf = mockBuffer([
      'On branch main',
      'Changes not staged for commit:',
      '  modified: src/App.svelte',
      '',
    ]);
    const { usedLines, height } = computeShrinkHeight(buf, CELL_H, BORDER);
    expect(usedLines).toBe(3);
    expect(height).toBe(3 * CELL_H + BORDER); // 50
  });

  it('git status with many modified files', () => {
    const lines = [
      'On branch main',
      'Changes not staged for commit:',
      '  (use "git add <file>..." to update what will be committed)',
      '',
      '  modified:   src/App.svelte',
      '  modified:   src/lib/components/Terminal.svelte',
      '  modified:   src/lib/stores/desktop.svelte.ts',
      '',
      'no changes added to commit',
      '',
    ];
    const buf = mockBuffer(lines);
    const { usedLines, height } = computeShrinkHeight(buf, CELL_H, BORDER);
    expect(usedLines).toBe(9); // "no changes added to commit" is line index 8
    expect(height).toBe(9 * CELL_H + BORDER); // 146
  });

  it('entirely empty buffer defaults to 1 line', () => {
    const buf = mockBuffer(['', '', '']);
    const { usedLines, height } = computeShrinkHeight(buf, CELL_H, BORDER);
    expect(usedLines).toBe(1);
    expect(height).toBe(1 * CELL_H + BORDER);
  });

  it('empty buffer with maxCursorY fallback', () => {
    const buf = mockBuffer(['', '']);
    const { usedLines, height } = computeShrinkHeight(buf, CELL_H, BORDER, 3);
    expect(usedLines).toBe(4); // maxCursorY + 1
    expect(height).toBe(4 * CELL_H + BORDER); // 66
  });

  it('non-empty buffer ignores maxCursorY', () => {
    const buf = mockBuffer(['hello', '']);
    const { usedLines } = computeShrinkHeight(buf, CELL_H, BORDER, 10);
    expect(usedLines).toBe(1); // buffer content takes precedence
  });

  it('fractional cellHeight rounds up', () => {
    const buf = mockBuffer(['line1', 'line2']);
    const { height } = computeShrinkHeight(buf, 16.5, 1.333);
    // 2 * 16.5 + 1.333 = 34.333 → ceil → 35
    expect(height).toBe(35);
  });

  it('DPR 1.5 sub-pixel border', () => {
    // At DPR 1.5, 1px CSS border renders as 0.667px per side
    const borderH = 0.667 + 0.667; // 1.334
    const buf = mockBuffer(['fatal: not a git repository']);
    const { usedLines, height } = computeShrinkHeight(buf, CELL_H, borderH);
    expect(usedLines).toBe(1);
    expect(height).toBe(Math.ceil(16 + 1.334)); // 18
  });

  it('zero-length buffer defaults to 1 line', () => {
    const buf = mockBuffer([]);
    const { usedLines, height } = computeShrinkHeight(buf, CELL_H, BORDER);
    expect(usedLines).toBe(1);
    expect(height).toBe(1 * CELL_H + BORDER);
  });

  it('whitespace-only lines are not counted as content', () => {
    const buf = mockBuffer(['  ', '\t', '   \t  ']);
    const { usedLines } = computeShrinkHeight(buf, CELL_H, BORDER);
    expect(usedLines).toBe(1); // fallback minimum
  });

  it('content on last line only', () => {
    const buf = mockBuffer(['', '', '', 'output here']);
    const { usedLines, height } = computeShrinkHeight(buf, CELL_H, BORDER);
    expect(usedLines).toBe(4); // lines 0-3 inclusive
    expect(height).toBe(4 * CELL_H + BORDER);
  });
});

describe('computeLiveFitHeight', () => {
  it('fits a few lines of output instead of the full inline height', () => {
    // 3 rows of 20px plus 2px of border, in a 500px block.
    expect(computeLiveFitHeight(3, 20, 2, 500)).toBe(62);
  });

  it('never shows less than one row', () => {
    expect(computeLiveFitHeight(0, 20, 2, 500)).toBe(22);
  });

  it('is capped at the full inline height', () => {
    expect(computeLiveFitHeight(400, 20, 2, 500)).toBe(500);
  });

  it('gives a full-screen program the whole area at once', () => {
    expect(computeLiveFitHeight(1, 20, 2, 500, true)).toBe(500);
  });

  it('falls back to the full height until a cell has been measured', () => {
    expect(computeLiveFitHeight(3, 0, 2, 500)).toBe(500);
  });
});

describe('hasDrawn', () => {
  const buffer = (lines: string[], type?: 'normal' | 'alternate') => ({
    type,
    length: lines.length,
    getLine: (y: number) => (y < lines.length ? { translateToString: () => lines[y] } : undefined),
  });

  it('is false while only queries have arrived (opencode before its cursor reports are answered)', () => {
    expect(hasDrawn(buffer(['', '   ', '']))).toBe(false);
  });

  it('is true once any line holds text', () => {
    expect(hasDrawn(buffer(['', ' > ', '']))).toBe(true);
  });

  it('counts the alternate screen as drawn: a full-screen program paints coloured blanks', () => {
    expect(hasDrawn(buffer(['   ', '   '], 'alternate'))).toBe(true);
  });
});

describe('cardWindow', () => {
  it('shows a short screen whole, with nothing slid away', () => {
    expect(cardWindow({ rows: 30, usedLines: 4, baseY: 0, cursorY: 3 }, 10, 300)).toEqual({ heightPx: 40, offsetPx: 0 });
  });

  it('a glance of three rows keeps the last drawn rows and the cursor at its bottom', () => {
    // 20 rows drawn, cursor on row 19: rows 17-19 show.
    expect(cardWindow({ rows: 30, usedLines: 20, baseY: 0, cursorY: 19 }, 10, 30)).toEqual({ heightPx: 30, offsetPx: 170 });
    // The cursor below the drawn text (a prompt box being redrawn) wins.
    expect(cardWindow({ rows: 30, usedLines: 5, baseY: 0, cursorY: 12 }, 10, 30)).toEqual({ heightPx: 30, offsetPx: 100 });
  });

  it('counts drawn rows on the live screen, not in the scrollback above it', () => {
    expect(cardWindow({ rows: 30, usedLines: 130, baseY: 100, cursorY: 29 }, 10, 30)).toEqual({ heightPx: 30, offsetPx: 270 });
  });

  it('never slides past the terminal, and its ceiling is whole rows, at least one', () => {
    expect(cardWindow({ rows: 30, usedLines: 400, baseY: 0, cursorY: 0 }, 10, 35)).toEqual({ heightPx: 30, offsetPx: 270 });
    expect(cardWindow({ rows: 30, usedLines: 3, baseY: 0, cursorY: 2 }, 10, 4)).toEqual({ heightPx: 10, offsetPx: 20 });
  });
});
