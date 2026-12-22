<script lang="ts">
  /**
   * A file's text on the phone, highlighted, read-only or editable: the desktop editor's CodeMirror with the same
   * language rule (`language-detect.ts`) and theme (`editorThemeFor`), set up for a finger — wrapped lines, no gutter
   * folding, no desktop keymaps beyond undo. Loaded only when a file is opened (`FileBrowser.svelte` imports it with
   * `import()`), so the phone's first paint never carries CodeMirror.
   */
  import { onDestroy, onMount } from 'svelte';
  import { Compartment, EditorState } from '@codemirror/state';
  import { EditorView, drawSelection, highlightActiveLine, keymap, lineNumbers } from '@codemirror/view';
  import { defaultKeymap, history, historyKeymap } from '@codemirror/commands';
  import { defaultHighlightStyle, syntaxHighlighting } from '@codemirror/language';
  import { getLanguageExtension } from '$lib/utils/language-detect';
  import { editorThemeFor } from '$lib/theme/codemirror-theme';
  import { themeStore } from '$lib/theme/theme.svelte';

  interface Props {
    path: string;
    text: string;
    editable?: boolean;
    onchange?: (text: string) => void;
    testid?: string;
  }

  let { path, text, editable = false, onchange, testid = 'mobile-code-view' }: Props = $props();

  let host = $state<HTMLDivElement | null>(null);
  let view: EditorView | null = null;
  const editableCompartment = new Compartment();
  const themeCompartment = new Compartment();
  let unsubTheme: (() => void) | null = null;

  const editableExtensions = (on: boolean) => [EditorState.readOnly.of(!on), EditorView.editable.of(on)];

  onMount(() => {
    view = new EditorView({
      parent: host!,
      state: EditorState.create({
        doc: text,
        extensions: [
          lineNumbers(),
          drawSelection(),
          highlightActiveLine(),
          history(),
          keymap.of([...defaultKeymap, ...historyKeymap]),
          syntaxHighlighting(defaultHighlightStyle, { fallback: true }),
          getLanguageExtension(path),
          EditorView.lineWrapping,
          EditorView.contentAttributes.of({ autocapitalize: 'off', autocorrect: 'off', spellcheck: 'false' }),
          editableCompartment.of(editableExtensions(editable)),
          themeCompartment.of(editorThemeFor(themeStore.current)),
          EditorView.updateListener.of((u) => {
            if (u.docChanged) onchange?.(u.state.doc.toString());
          })
        ]
      })
    });
    unsubTheme = themeStore.onChange((theme) => view?.dispatch({ effects: themeCompartment.reconfigure(editorThemeFor(theme)) }));
  });

  // Edit mode turns on and off over the same document.
  $effect(() => {
    const on = editable;
    view?.dispatch({ effects: editableCompartment.reconfigure(editableExtensions(on)) });
  });

  // A new text from outside (a reload, a save that changed it) replaces the document; typing does not come back here.
  $effect(() => {
    const next = text;
    if (view && view.state.doc.toString() !== next) {
      view.dispatch({ changes: { from: 0, to: view.state.doc.length, insert: next } });
    }
  });

  onDestroy(() => {
    unsubTheme?.();
    view?.destroy();
    view = null;
  });
</script>

<div class="code" bind:this={host} data-testid={testid} data-editable={editable}></div>

<style>
  .code {
    height: 100%;
    min-height: 0;
    overflow: hidden;
    font-size: 13px;
  }
  .code :global(.cm-editor) {
    height: 100%;
  }
  .code :global(.cm-scroller) {
    font-family: var(--font-mono, ui-monospace, 'SF Mono', Menlo, Consolas, monospace);
    line-height: 1.5;
    -webkit-overflow-scrolling: touch;
  }
  .code :global(.cm-content) {
    padding-bottom: 40vh;
  }
  /* 16px stops iOS from zooming the page when the editor takes focus. */
  .code[data-editable='true'] :global(.cm-content) {
    font-size: 16px;
  }
</style>
