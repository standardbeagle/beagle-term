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
      '.cm-selectionBackground, &.cm-focused .cm-selectionBackground, ::selection': {
        backgroundColor: editorSelection(t).background,
      },
      '.cm-searchMatch': { backgroundColor: c['intent-warning-bg'] },
      '.cm-searchMatch.cm-searchMatch-selected': { backgroundColor: c['intent-info-bg'] },
    },
    { dark: false }
  );
}

/**
 * The selections beside the main one (Alt-drag, several cursors). The browser knows only the main one, so `::selection`
 * never reaches these: CodeMirror paints their background itself and their text kept its syntax colours, 2.7:1 for a comment.
 */
export function otherSelections(state: EditorState): { from: number; to: number }[] {
  return state.selection.ranges.filter((r) => r !== state.selection.main && !r.empty).map(({ from, to }) => ({ from, to }));
}
const selectedInk = Decoration.mark({ class: 'cm-selectedInk' });
const otherSelectionInk = Prec.highest(EditorView.decorations.compute(['selection', 'doc'], (state) =>
  Decoration.set(otherSelections(state).map((r) => selectedInk.range(r.from, r.to)))));

/** Pick the editor theme extension for the active app theme. */
export function editorThemeFor(theme: Theme): Extension {
  const color = editorSelection(theme).ink;
  const ink = EditorView.theme({ '::selection': { color }, '.cm-selectedInk, .cm-selectedInk *': { color: `${color} !important` } });
  return [ink, otherSelectionInk, theme.appearance === 'dark' ? oneDark : lightEditorTheme(theme)];
}
