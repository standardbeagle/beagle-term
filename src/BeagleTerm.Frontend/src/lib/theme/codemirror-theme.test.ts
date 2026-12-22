import { describe, expect, it } from 'vitest';
import { EditorSelection, EditorState } from '@codemirror/state';
import { otherSelections } from './codemirror-theme';

describe('otherSelections', () => {
  const at = (ranges: [number, number][], main: number) => EditorState.create({
    doc: '// one\n// two\n// three', extensions: EditorState.allowMultipleSelections.of(true),
    selection: EditorSelection.create(ranges.map(([a, h]) => EditorSelection.range(a, h)), main)
  });

  it('is every selected range but the main one, which the browser inks itself, drawn in document order', () => {
    expect(otherSelections(at([[0, 4], [11, 7], [14, 18]], 2))).toEqual([{ from: 0, to: 4 }, { from: 7, to: 11 }]);
  });
  it('is empty for one selection, and leaves out bare cursors', () => {
    expect(otherSelections(at([[0, 4]], 0))).toEqual([]);
    expect(otherSelections(at([[0, 4], [9, 9]], 0))).toEqual([]);
  });
});
