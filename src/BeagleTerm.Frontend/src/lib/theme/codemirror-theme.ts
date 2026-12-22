import { Decoration, EditorView } from '@codemirror/view';
import { Prec, type EditorState, type Extension } from '@codemirror/state';
import { color as oneDarkColor, oneDark } from '@codemirror/theme-one-dark';
import type { Theme } from './registry';

/**
 * The editor's selection. It names its own ink: the app's `::selection` ink is made for the accent, and on these
 * backgrounds it was 1.5:1 and 1.7:1.
 */
export function editorSelection(t: Theme): { background: string; ink: string } {
  return t.appearance === 'dark'
    ? { background: oneDarkColor.selection, ink: t.tokens['text-primary'] }
    : { background: t.tokens['term-selection-bg'], ink: t.tokens['term-selection-fg'] };
}

/** A light EditorView theme built from intent tokens. */
function lightEditorTheme(t: Theme): Extension {
  const c = t.tokens;
  return EditorView.theme(
    {
      '&': { color: c['text-primary'], backgroundColor: c['surface-base'] },
      '.cm-content': { caretColor: c['text-primary'] },
      '.cm-cursor, .cm-dropCursor': { borderLeftColor: c['text-primary'] },
      '.cm-gutters': {
        backgroundColor: c['surface-raised'],
        color: c['text-subtle'],
        border: 'none',
      },
      '.cm-activeLine': { backgroundColor: c['surface-hover-scrim'] },
      '.cm-activeLineGutter': { backgroundColor: c['surface-hover'] },
      // As specific as CodeMirror's own rule for a focused editor, which otherwise wins.
      '&.cm-focused > .cm-scroller > .cm-selectionLayer .cm-selectionBackground, .cm-selectionBackground, .cm-content ::selection': {
        backgroundColor: editorSelection(t).background,
      },
      '.cm-searchMatch': { backgroundColor: c['intent-warning-bg'] },
      '.cm-searchMatch.cm-searchMatch-selected': { backgroundColor: c['intent-info-bg'] },
    },
    { dark: false }
  );
}

/** Every selected range. Bare cursors are not among them. */
export function selectedRanges(state: EditorState): { from: number; to: number }[] {
  return state.selection.ranges.filter((r) => !r.empty).map(({ from, to }) => ({ from, to }));
}
/**
 * The selected text carries the selection's two colours itself. CodeMirror draws the background behind the text, under
 * the fills of found words and of the active line, and the browser's `::selection` ink reaches neither the other
 * selections (Alt-drag) nor the main one while the search field has the keyboard. At the highest precedence the mark
 * lies inside the syntax colours and those fills, so its pair is what is seen.
 */
const selectedInk = Decoration.mark({ class: 'cm-selectedInk' });
const selectionInk = Prec.highest(EditorView.decorations.compute(['selection', 'doc'], (state) =>
  Decoration.set(selectedRanges(state).map((r) => selectedInk.range(r.from, r.to)))));

/** Pick the editor theme extension for the active app theme. */
export function editorThemeFor(theme: Theme): Extension {
  const { background, ink } = editorSelection(theme);
  const selected = EditorView.theme({
    // The text only: the search panel's fields are in the editor too, and keep the app's selection.
    '.cm-content ::selection': { color: ink },
    '.cm-selectedInk': { color: `${ink} !important`, backgroundColor: `${background} !important` }
  });
  return [selected, selectionInk, theme.appearance === 'dark' ? oneDark : lightEditorTheme(theme)];
}
