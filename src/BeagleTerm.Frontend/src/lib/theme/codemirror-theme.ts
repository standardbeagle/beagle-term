import { EditorView } from '@codemirror/view';
import type { Extension } from '@codemirror/state';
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

/** Pick the editor theme extension for the active app theme. */
export function editorThemeFor(theme: Theme): Extension {
  const ink = EditorView.theme({ '::selection': { color: editorSelection(theme).ink } });
  return [ink, theme.appearance === 'dark' ? oneDark : lightEditorTheme(theme)];
}
