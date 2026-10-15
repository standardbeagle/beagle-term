<script lang="ts">
  import { baseName } from '$lib/utils/path-display';
  import { onMount, onDestroy, untrack } from 'svelte';
  import { EditorState, Compartment } from '@codemirror/state';
  import { EditorView, keymap, lineNumbers, highlightActiveLineGutter, highlightSpecialChars, drawSelection, dropCursor, rectangularSelection, crosshairCursor, highlightActiveLine } from '@codemirror/view';
  import { defaultKeymap, history, historyKeymap, indentWithTab } from '@codemirror/commands';
  import { syntaxHighlighting, defaultHighlightStyle, bracketMatching, foldGutter, indentOnInput } from '@codemirror/language';
  import { closeBrackets, closeBracketsKeymap } from '@codemirror/autocomplete';
  import { searchKeymap, highlightSelectionMatches } from '@codemirror/search';
  import { tryRequest } from '$lib/stores/rpc';
  import { themeStore } from '$lib/theme/theme.svelte';
  import { editorThemeFor } from '$lib/theme/codemirror-theme';
  import { EditorBuffer } from './editor-buffer.svelte';

  // Language imports
  import { javascript } from '@codemirror/lang-javascript';
  import { python } from '@codemirror/lang-python';
  import { json } from '@codemirror/lang-json';
  import { markdown } from '@codemirror/lang-markdown';
  import { html } from '@codemirror/lang-html';
  import { css } from '@codemirror/lang-css';
  import { rust } from '@codemirror/lang-rust';
  import { go } from '@codemirror/lang-go';
  import { cpp } from '@codemirror/lang-cpp';

  interface Props {
    filePath: string;
    sessionId?: string | null;
    savedContent?: string | null;
    savedDirty?: boolean;
    onClose?: () => void;
    onSave?: (filePath: string) => void;
    onBufferChange?: (content: string, dirty: boolean) => void;
  }

  let { filePath, sessionId, savedContent, savedDirty, onClose, onSave, onBufferChange }: Props = $props();

  let editorContainer: HTMLDivElement;
  let editorView: EditorView | null = $state(null);
  // Themeable editor theme: reconfigured live when the app theme changes.
  const themeCompartment = new Compartment();
  let unsubTheme: (() => void) | null = null;
  // Aborted on destroy so an in-flight read/write settles with the component (cleanup-on-destroy).
  const lifetime = new AbortController();
  let isLoading = $state(true);
  let isSaving = $state(false);
  const buffer = untrack(() => new EditorBuffer(savedContent, savedDirty));
  let hasChanges = $derived(buffer.dirty);
  let error = $state<string | null>(null);
  let mounted = $state(false);

  // Restore can render the binding before its owner reconnects. Start the read when that
  // owner becomes available, without replacing an existing unsaved buffer on reconnect.
  $effect(() => {
    const ownerSessionId = sessionId;
    if (mounted) untrack(() => {
      // A clean baseline seeded at construction (see EditorBuffer) means this mount is a
      // remount of an already-loaded buffer — a desktop switch away and back destroys and
      // recreates this component while the overlay's content survives in memory. Paint it
      // straight from the buffer instead of refetching from disk, which used to flash the
      // spinner on every switch back to an unmodified open editor.
      if (!editorView && buffer.savedContent !== null && !buffer.dirty) {
        isLoading = false;
        createEditor(buffer.content!);
        return;
      }
      if ((!editorView || buffer.savedContent === null) && (ownerSessionId || isLoading)) void loadFile();
    });
  });

  // Get file name from path
  const fileName = $derived(baseName(filePath));

  // Detect language from file extension
  function getLanguageExtension(path: string) {
    const ext = path.split('.').pop()?.toLowerCase();

    switch (ext) {
      // JavaScript/TypeScript
      case 'js':
      case 'mjs':
      case 'cjs':
        return javascript();
      case 'jsx':
        return javascript({ jsx: true });
      case 'ts':
      case 'mts':
      case 'cts':
        return javascript({ typescript: true });
      case 'tsx':
        return javascript({ jsx: true, typescript: true });

      // Python
      case 'py':
      case 'pyw':
      case 'pyi':
        return python();

      // Web
      case 'json':
      case 'jsonc':
        return json();
      case 'md':
      case 'markdown':
        return markdown();
      case 'html':
      case 'htm':
      case 'svelte':
      case 'vue':
        return html();
      case 'css':
      case 'scss':
      case 'less':
        return css();

      // Systems
      case 'rs':
        return rust();
      case 'go':
        return go();
      case 'c':
      case 'h':
        return cpp();
      case 'cpp':
      case 'cc':
      case 'cxx':
      case 'hpp':
      case 'hxx':
        return cpp();
      case 'cs':
        return cpp(); // C# uses similar syntax highlighting

      default:
        return []; // No language-specific highlighting
    }
  }

  function createEditor(content: string) {
    const languageExt = getLanguageExtension(filePath);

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
        syntaxHighlighting(defaultHighlightStyle, { fallback: true }),
        bracketMatching(),
        closeBrackets(),
        rectangularSelection(),
        crosshairCursor(),
        highlightActiveLine(),
        highlightSelectionMatches(),

        // Keymaps
        keymap.of([
          ...closeBracketsKeymap,
          ...defaultKeymap,
          ...searchKeymap,
          ...historyKeymap,
          indentWithTab,
          // Ctrl+S to save
          { key: 'Mod-s', run: () => { saveFile(); return true; } },
          // Escape to close (if no changes)
          { key: 'Escape', run: () => { if (!hasChanges) { closeEditor(); return true; } return false; } },
        ]),

        // Theme (compartment so it can be reconfigured on app theme change)
        themeCompartment.of(editorThemeFor(themeStore.current)),

        // Language support
        ...(Array.isArray(languageExt) ? languageExt : [languageExt]),

        // Track changes and sync to store
        EditorView.updateListener.of((update) => {
          if (update.docChanged) {
            const currentDoc = update.state.doc.toString();
            buffer.content = currentDoc;
            onBufferChange?.(currentDoc, buffer.dirty);
          }
        }),
      ],
    });

    editorView = new EditorView({
      state,
      parent: editorContainer,
    });

    // Re-theme the editor live when the OS light/dark preference flips.
    unsubTheme?.();
    unsubTheme = themeStore.onChange((theme) => {
      editorView?.dispatch({
        effects: themeCompartment.reconfigure(editorThemeFor(theme)),
      });
    });
  }

  async function loadFile() {
    if (isSaving) return;
    isLoading = true;
    error = null;
    // The draft is usable even when its owner or file cannot be read.
    if (!editorView && buffer.content !== null) createEditor(buffer.content);
    if (!sessionId) {
      isLoading = false;
      error = 'The editor owner is not connected. Reconnect it, then retry.';
      return;
    }

    // The session id is the whole address. Reading a file must not depend on WHICH kind of
    // session it is — FileMessageHandler resolves the context from sessionId and the channel
    // implementation differs beneath a common interface.
    //
    // This used to also send `sourceKind` and `wslDistro`, neither of which the backend reads.
    // `wslDistro` was the tell that the abstraction had stopped holding: it was derived by
    // stripping the scheme off ANY connection uri, so an SSH session passed `user@host` in a
    // field named for WSL. A transport's identity does not belong in the editor.
    //
    // Correlation and the deadline come from the shared RPC layer. The hand-rolled version here
    // budgeted a fixed 10s of total duration, so opening a large file on a slow link reported
    // "Timeout loading file" for a read that was progressing normally.
    const outcome = await tryRequest<{ content?: string }>(
      'file:read',
      { path: filePath, sessionId: sessionId ?? undefined },
      { signal: lifetime.signal }
    );

    if (lifetime.signal.aborted) return;
    isLoading = false;

    if (!outcome.ok) {
      error = outcome.error.message;
      return;
    }

    buffer.read(outcome.value.content || '');
    if (!editorView) createEditor(buffer.content!);
    onBufferChange?.(buffer.content!, buffer.dirty);
  }

  async function saveFile() {
    if (!editorView || isSaving || isLoading) return;
    if (!sessionId) {
      error = 'The editor owner is not connected. Reconnect it before saving.';
      return;
    }

    isSaving = true;
    error = null;

    const content = editorView.state.doc.toString();

    // Same as the read above: the session id addresses the file, nothing else. See that comment.
    const outcome = await tryRequest<{ success?: boolean }>(
      'file:write',
      { path: filePath, content, sessionId: sessionId ?? undefined },
      { signal: lifetime.signal }
    );

    if (lifetime.signal.aborted) return;
    isSaving = false;

    if (!outcome.ok) {
      error = outcome.error.message;
      return;
    }

    // Only an explicit `success: true` is a save. The RPC layer already turns `success: false`
    // into a failure, but a reply that does not say it succeeded used to fall through here with
    // no error, no save and Save still lit — the user could not tell the write had not happened.
    if (outcome.value.success !== true) {
      error = 'The file was not saved — the host did not confirm the write. Your changes are kept.';
      return;
    }
    buffer.saved(content);
    onBufferChange?.(buffer.content!, buffer.dirty);
    onSave?.(filePath);
  }

  function closeEditor() {
    if (hasChanges) {
      // Could show a confirmation dialog here
      const confirmed = confirm('You have unsaved changes. Close anyway?');
      if (!confirmed) return;
    }
    onClose?.();
  }

  onMount(() => {
    mounted = true;
  });

  onDestroy(() => {
    // Settles any in-flight read/write so a closed editor stops waiting on a reply it can no
    // longer apply (cleanup-on-destroy rule).
    lifetime.abort();
    unsubTheme?.();
    unsubTheme = null;
    editorView?.destroy();
  });
</script>

<div class="file-editor">
  <div class="editor-header">
    <div class="file-info">
      <span class="file-icon">📝</span>
      <span class="file-path" title={filePath}>{fileName}</span>
      {#if hasChanges}
        <span class="modified-indicator" title="Unsaved changes">●</span>
      {/if}
    </div>
    <div class="editor-actions">
      <button
        type="button"
        class="editor-btn save-btn"
        onclick={saveFile}
        disabled={!hasChanges || isSaving || isLoading}
        title="Save (Ctrl+S)"
      >
        {#if isSaving}
          Saving...
        {:else}
          Save
        {/if}
      </button>
      <button
        type="button"
        class="editor-btn close-btn"
        onclick={closeEditor}
        title={hasChanges ? 'Close (has unsaved changes)' : 'Close (Esc)'}
      >
        Close
      </button>
    </div>
  </div>

  {#if error}
    <div class="editor-error">
      <span class="error-icon">⚠️</span>
      <span class="error-message">{error}</span>
      <button type="button" class="retry-btn" onclick={loadFile} disabled={isLoading || isSaving}>Retry</button>
    </div>
  {/if}

  <div class="editor-container" bind:this={editorContainer}>
    {#if isLoading}
      <div class="loading-overlay">
        <span class="loading-spinner">↻</span>
        <span>Loading {fileName}...</span>
      </div>
    {/if}
  </div>

  <div class="editor-footer">
    <span class="file-path-full" title={filePath}>{filePath}</span>
    <span class="keyboard-hints">
      <kbd>Ctrl+S</kbd> Save
      <kbd>Ctrl+Z</kbd> Undo
      <kbd>Ctrl+F</kbd> Find
    </span>
  </div>
</div>

<style>
  .file-editor {
    display: flex;
    flex-direction: column;
    height: 100%;
    background-color: var(--bg-primary);
    font-family: var(--font-mono);
  }

  .editor-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: var(--spacing-xs) var(--spacing-sm);
    background: linear-gradient(90deg, var(--bg-tertiary) 0%, color-mix(in srgb, var(--accent-green) 15%, var(--bg-tertiary)) 100%);
    border-bottom: 1px solid var(--accent-green);
    flex-shrink: 0;
  }

  .file-info {
    display: flex;
    align-items: center;
    gap: var(--spacing-xs);
    min-width: 0;
  }

  .file-icon {
    flex-shrink: 0;
  }

  .file-path {
    font-size: 0.9em;
    color: var(--accent-green);
    font-weight: 500;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .modified-indicator {
    color: var(--accent-yellow);
    font-size: 1.2em;
    flex-shrink: 0;
  }

  .editor-actions {
    display: flex;
    gap: var(--spacing-xs);
    flex-shrink: 0;
  }

  .editor-btn {
    padding: 4px 12px;
    border: none;
    border-radius: 4px;
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.15s;
  }

  .save-btn {
    background-color: var(--accent-green);
    color: var(--bg-primary);
  }

  .save-btn:hover:not(:disabled) {
    filter: brightness(1.1);
  }

  .save-btn:disabled {
    opacity: 0.5;
    cursor: not-allowed;
  }

  .close-btn {
    background-color: var(--bg-secondary);
    color: var(--fg-secondary);
    border: 1px solid var(--border-color);
  }

  .close-btn:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  .editor-error {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-sm);
    background-color: color-mix(in srgb, var(--accent-red) 20%, var(--bg-secondary));
    border-bottom: 1px solid var(--accent-red);
  }

  .error-icon {
    flex-shrink: 0;
  }

  .error-message {
    flex: 1;
    color: var(--accent-red);
    font-size: 0.9em;
  }

  .retry-btn {
    padding: 2px 8px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.85em;
    cursor: pointer;
  }

  .retry-btn:hover {
    background: var(--bg-hover);
  }

  .editor-container {
    flex: 1;
    min-height: 0;
    overflow: hidden;
    position: relative;
  }

  .editor-container :global(.cm-editor) {
    height: 100%;
  }

  .editor-container :global(.cm-scroller) {
    font-family: var(--font-mono);
    font-size: 14px;
  }

  .loading-overlay {
    position: absolute;
    inset: 0;
    display: flex;
    align-items: center;
    justify-content: center;
    gap: var(--spacing-sm);
    background-color: var(--bg-primary);
    color: var(--fg-secondary);
  }

  .loading-spinner {
    animation: spin 0.8s linear infinite;
  }

  @keyframes spin {
    from { transform: rotate(0deg); }
    to { transform: rotate(360deg); }
  }

  .editor-footer {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 2px var(--spacing-sm);
    background-color: var(--bg-tertiary);
    border-top: 1px solid var(--border-color);
    font-size: 0.75em;
    color: var(--fg-muted);
    flex-shrink: 0;
  }

  .file-path-full {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    min-width: 0;
  }

  .keyboard-hints {
    display: flex;
    gap: var(--spacing-sm);
    flex-shrink: 0;
  }

  .keyboard-hints kbd {
    padding: 1px 4px;
    background-color: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    font-size: 0.9em;
  }
</style>
