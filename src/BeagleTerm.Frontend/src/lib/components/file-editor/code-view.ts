import { EditorState, Compartment } from '@codemirror/state';
import { EditorView, keymap, lineNumbers, highlightActiveLineGutter, highlightSpecialChars, drawSelection, dropCursor, rectangularSelection, crosshairCursor, highlightActiveLine } from '@codemirror/view';
import { defaultKeymap, history, historyKeymap, indentWithTab } from '@codemirror/commands';
import { syntaxHighlighting, defaultHighlightStyle, bracketMatching, foldGutter, indentOnInput, indentUnit } from '@codemirror/language';
import { closeBrackets, closeBracketsKeymap } from '@codemirror/autocomplete';
import { searchKeymap, highlightSelectionMatches, gotoLine, openSearchPanel } from '@codemirror/search';
import { themeStore } from '$lib/theme/theme.svelte';
import { editorThemeFor } from '$lib/theme/codemirror-theme';
import { getLanguageExtension } from '$lib/utils/language-detect';
import { detectIndent } from '$lib/utils/indent-detect';

interface CodeFile {
  /** Names the language. */
  path: string;
  editable: boolean;
  wordWrap: boolean;
  save: () => void;
  saveAs: () => void;
  close: () => void;
  toggleWordWrap: () => void;
  /** The text after every change, typed or not. */
  onChange: (text: string) => void;
}

const wrapping = (on: boolean) => on ? EditorView.lineWrapping : [];

function editableExtensions(editable: boolean) {
  return [EditorState.readOnly.of(!editable), EditorView.editable.of(editable)];
}

/** The editor's CodeMirror: its extensions and keys, and the three settings that change while it is open. One per editor. */
export function createCodeView() {
  const themed = new Compartment();
  const editable = new Compartment();
  const wrap = new Compartment();

  function open(parent: HTMLElement, content: string, file: CodeFile): EditorView {
    const languageExt = getLanguageExtension(file.path);
    const indent = detectIndent(content);

    const state = EditorState.create({
      doc: content,
      extensions: [
        // Basic setup
        lineNumbers(),
        highlightActiveLineGutter(),
        highlightSpecialChars(),
        history(),
        foldGutter(),
        drawSelection(),
        dropCursor(),
        EditorState.allowMultipleSelections.of(true),
        indentOnInput(),
        ...(indent ? [indentUnit.of(indent)] : []),
        syntaxHighlighting(defaultHighlightStyle, { fallback: true }),
        bracketMatching(),
        closeBrackets(),
        rectangularSelection(),
        crosshairCursor(),
        highlightActiveLine(),
        highlightSelectionMatches(),

        // Keymaps
        // Controls follow Microsoft Edit (the `edit` TUI). Listed first so they win over the
        // CodeMirror defaults they replace (Ctrl+G is "go to line" there, not "find next").
        // Escape closes the editor, but only once nothing inside it wants the key: it is bound LAST,
        // so the search panel (searchKeymap) and a multi-cursor selection (defaultKeymap's
        // simplifySelection) still take it first. Closing goes through `close`, which asks
        // nothing: unsaved changes are kept — the same path as Ctrl+Q / Ctrl+W and the Close button.
        keymap.of([
          { key: 'Mod-s', run: () => { file.save(); return true; } },
          { key: 'Mod-Shift-s', run: () => { file.saveAs(); return true; } },
          { key: 'Mod-q', run: () => { file.close(); return true; } },
          { key: 'Mod-w', run: () => { file.close(); return true; } },
          { key: 'Mod-g', run: gotoLine },
          { key: 'Mod-r', run: openSearchPanel },
          { key: 'Mod-h', run: openSearchPanel },
          { key: 'Alt-z', run: () => { file.toggleWordWrap(); return true; } },
          ...closeBracketsKeymap,
          ...defaultKeymap,
          ...searchKeymap,
          ...historyKeymap,
          indentWithTab,
          { key: 'Escape', run: () => { file.close(); return true; } },
        ]),
        wrap.of(wrapping(file.wordWrap)),

        // Theme (compartment so it can be reconfigured on app theme change)
        themed.of(editorThemeFor(themeStore.current)),

        // Read-only for content that cannot round-trip as text (B09).
        editable.of(editableExtensions(file.editable)),

        // Language support
        ...(Array.isArray(languageExt) ? languageExt : [languageExt]),

        // Track changes and sync to store
        EditorView.updateListener.of((update) => {
          if (update.docChanged) {
            file.onChange(update.state.doc.toString());
          }
        }),
      ],
    });

    return new EditorView({
      state,
      parent,
    });
  }

  return {
    open,
    setTheme(view: EditorView, theme: Parameters<typeof editorThemeFor>[0]) {
      view.dispatch({ effects: themed.reconfigure(editorThemeFor(theme)) });
    },
    setEditable(view: EditorView, on: boolean) {
      view.dispatch({ effects: editable.reconfigure(editableExtensions(on)) });
    },
    setWordWrap(view: EditorView, on: boolean) {
      view.dispatch({ effects: wrap.reconfigure(wrapping(on)) });
    }
  };
}
