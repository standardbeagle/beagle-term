<script lang="ts">
  /**
   * Read-only SQLite browser overlay: schema on the left, a SQL editor and its result on the
   * right. Opened by `/db <path>` or a listing's "Database" action through
   * `overlayManager.openDatabase`; the flow itself is `DatabaseBrowserModel`.
   *
   * The parent keys this component by (owner process, path), so the props are read once; the
   * session is a resolver the model re-reads per request, which is what survives a reconnect.
   */
  import { onMount, untrack } from 'svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import DatabaseSchema from './DatabaseSchema.svelte';
  import DatabaseResult from './DatabaseResult.svelte';
  import { DatabaseBrowserModel } from '$lib/stores/database-browser.svelte';
  import type { DatabaseSessionSource } from '$lib/stores/database-client';
  import { send } from '$lib/stores/messages';

  interface Props {
    /** Absolute path on the host of the owning session. */
    path: string;
    /**
     * Owning session-manager id, or a function yielding the current one; null routes to the GUI's
     * local session.
     */
    sessionManagerId?: DatabaseSessionSource;
    onClose?: () => void;
  }

  let { path, sessionManagerId = null, onClose }: Props = $props();

  const model = untrack(() => new DatabaseBrowserModel(path, sessionManagerId));
  let editor = $state<HTMLTextAreaElement | undefined>(undefined);

  onMount(() => {
    void model.open();
    // Opened by the user: into the query editor (center-focus claimOpen). It never focused at all,
    // so the keyboard stayed in the command input under the browser.
    const focusFrame = requestAnimationFrame(() => {
      if (editor && centerFocus.claimOpen(editor, 'database')) editor.focus({ preventScroll: true });
    });
    // A page unload never runs the unmount below. Send db:close fire-and-forget — no reply can be
    // awaited while the page goes away — and let the daemon's idle sweep catch what this misses.
    const closeOnUnload = () => {
      const abandoned = model.abandonConnection();
      if (!abandoned) return;
      send('db:close', abandoned.sessionManagerId
        ? { connectionId: abandoned.connectionId, sessionId: abandoned.sessionManagerId }
        : { connectionId: abandoned.connectionId });
    };
    window.addEventListener('beforeunload', closeOnUnload);
    window.addEventListener('pagehide', closeOnUnload);
    // Whatever unmounts this — Close, a desktop shut down, the tab closed — the daemon's
    // connection goes with it: a db connection is destroyed, not released.
    return () => {
      cancelAnimationFrame(focusFrame);
      window.removeEventListener('beforeunload', closeOnUnload);
      window.removeEventListener('pagehide', closeOnUnload);
      model.dispose();
    };
  });

  function onEditorKeydown(event: KeyboardEvent) {
    if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) {
      event.preventDefault();
      void model.run();
    }
  }

  function onKeydown(event: KeyboardEvent) {
    if (event.key === 'Escape' && onClose) {
      event.preventDefault();
      onClose();
    }
  }

  function selectTable(name: string) {
    void model.selectTable(name);
    editor?.focus();
  }
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<section class="database-browser" aria-label="Database browser" onkeydown={onKeydown}>
  <header class="db-header">
    <span class="db-title" title={path}>🗄 {path}</span>
    {#if model.connectionId}<span class="db-status" role="status">read-only</span>{/if}
    <button data-panel-close type="button" class="db-close" onclick={() => onClose?.()} aria-label="Close database browser">✕</button>
  </header>

  <div class="db-body">
    <aside class="db-schema" aria-label="Schema">
      {#if model.error && !model.loading}
        <p role="alert" class="db-error">{model.error}</p>
        <button type="button" class="db-retry" onclick={() => void model.open()}>Retry</button>
      {:else}
        <DatabaseSchema schema={model.schema} loading={model.loading} onSelectTable={selectTable} />
      {/if}
    </aside>

    <div class="db-main">
      <div class="db-editor">
        <textarea
          bind:this={editor}
          bind:value={model.sql}
          class="db-sql"
          rows="4"
          spellcheck="false"
          placeholder="SELECT … (Ctrl+Enter to run)"
          aria-label="SQL query"
          onkeydown={onEditorKeydown}
        ></textarea>
        <button
          type="button"
          class="db-run"
          onclick={() => void model.run()}
          disabled={model.running || !model.sql.trim()}
          title="Run (Ctrl+Enter)"
        >Run</button>
      </div>
      <div class="db-result">
        <DatabaseResult result={model.result} loading={model.running} error={model.queryError} />
      </div>
    </div>
  </div>
</section>

<style>
  .database-browser {
    display: flex;
    flex-direction: column;
    height: 100%;
    background: var(--bg-primary, #1e1e1e);
    color: var(--text-primary, #ddd);
    font-size: calc(13 * var(--px));
  }
  .db-header {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 10px;
    border-bottom: 1px solid var(--border-color, #444);
  }
  .db-title {
    flex: 1;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-family: var(--font-mono, monospace);
  }
  .db-status {
    font-size: calc(11 * var(--px));
    opacity: 0.7;
  }
  .db-close,
  .db-run,
  .db-retry {
    background: var(--bg-secondary, #2d2d2d);
    color: inherit;
    border: 1px solid var(--border-color, #555);
    border-radius: 4px;
    padding: 3px 10px;
    cursor: pointer;
  }
  .db-run:disabled {
    opacity: 0.5;
    cursor: default;
  }
  .db-body {
    flex: 1;
    display: flex;
    min-height: 0;
  }
  .db-schema {
    width: 30%;
    min-width: 180px;
    overflow: auto;
    padding: 6px 10px;
    border-right: 1px solid var(--border-color, #444);
  }
  .db-main {
    flex: 1;
    display: flex;
    flex-direction: column;
    min-width: 0;
  }
  .db-editor {
    display: flex;
    gap: 8px;
    padding: 8px 10px;
    align-items: flex-start;
    border-bottom: 1px solid var(--border-color, #444);
  }
  .db-sql {
    flex: 1;
    resize: vertical;
    font-family: var(--font-mono, monospace);
    background: var(--surface-base, #111);
    color: inherit;
    border: 1px solid var(--border-color, #555);
    border-radius: 4px;
    padding: 6px;
  }
  .db-result {
    flex: 1;
    overflow: auto;
    padding: 6px 10px;
  }
  .db-error {
    color: var(--intent-error, #f66);
  }
</style>
