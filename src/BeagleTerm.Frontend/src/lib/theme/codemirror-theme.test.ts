import { describe, expect, it } from 'vitest';
import { EditorSelection, EditorState } from '@codemirror/state';
import { selectedRanges } from './codemirror-theme';

describe('selectedRanges', () => {
  const at = (ranges: [number, number][], main: number) => EditorState.create({
    doc: '// one\n// two\n// three', extensions: EditorState.allowMultipleSelections.of(true),
    selection: EditorSelection.create(ranges.map(([a, h]) => EditorSelection.range(a, h)), main)
  });

  it('is every selected range in document order, the main one too, whichever way it was drawn', () => {
    expect(selectedRanges(at([[0, 4], [11, 7], [14, 18]], 1))).toEqual([{ from: 0, to: 4 }, { from: 7, to: 11 }, { from: 14, to: 18 }]);
  });
  it('leaves out bare cursors', () => {
    expect(selectedRanges(at([[9, 9]], 0))).toEqual([]);
    expect(selectedRanges(at([[0, 4], [9, 9]], 1))).toEqual([{ from: 0, to: 4 }]);
  });
});
