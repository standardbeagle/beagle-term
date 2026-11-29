import { describe, it, expect, beforeEach } from 'vitest';
import { noteCellSize, cellPixelFields, resetCellSizeForTests } from './cell-pixels';

describe('cell-pixels', () => {
  beforeEach(() => resetCellSizeForTests());

  it('adds nothing until a size is measured', () => {
    expect(cellPixelFields()).toEqual({});
  });

  it('keeps the measured size unrounded', () => {
    noteCellSize(8.4296875, 17);
    expect(cellPixelFields()).toEqual({ cellWidth: 8.4296875, cellHeight: 17 });
  });

  it.each([
    [0, 17],
    [8, 0],
    [Number.NaN, 17],
    [8, Number.POSITIVE_INFINITY],
    [0.5, 17],
    [8, 600]
  ])('ignores an unmeasured or implausible size (%s x %s)', (w, h) => {
    noteCellSize(9, 18);
    noteCellSize(w, h);
    expect(cellPixelFields()).toEqual({ cellWidth: 9, cellHeight: 18 });
  });
});
