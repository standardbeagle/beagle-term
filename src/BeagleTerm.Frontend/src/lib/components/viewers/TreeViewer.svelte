<script lang="ts">
  import { baseName } from '$lib/utils/path-display';
  import { onMount, onDestroy, flushSync } from 'svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import type { ViewerCache } from '$lib/stores/desktop-overlay.svelte';
  import TreeNode from './TreeNode.svelte';
  import { detectFormat, parseContent, buildTree, countNodes, formatSize, initialExpandedPaths } from './tree-utils';
  import type { TreeNodeData } from './tree-utils';

  interface Props {
    filePath: string;
    sessionId?: string | null;
    cache: ViewerCache | null;
    onCacheChange: (cache: ViewerCache | null) => void;
    onClose?: () => void;
    /** Save the file to this computer (the viewer overlay's; absent where it cannot). */
    onSave?: () => void;
    /**
     * Gate for the WINDOW-level key listener, supplied by ViewerOverlay: hidden desktops stay
     * mounted, so an unscoped listener acts on every desktop's viewer at once.
     */
    ownsKey?: (event: KeyboardEvent) => boolean;
  }

  let { filePath, sessionId, cache, onCacheChange, onClose, ownsKey, onSave }: Props = $props();

  function hasCachedContent() {
    return cache?.content ? cache.content.length > 0 : false;
  }

  function cachedContent() {
    return cache?.content ?? '';
  }

  function cachedSearchTerm() {
    return cache?.searchTerm ?? '';
  }

  function cachedExpandedPaths() {
    return cache?.expandedPaths ?? new Set<string>();
  }

  /** Something is unfolded already (a reopen, a desktop switch back). The overlay hands every new
   *  viewer an EMPTY set, so empty means "never opened", not "the user folded it all". */
  function hasCachedExpansion() {
    return (cache?.expandedPaths?.size ?? 0) > 0;
  }

  function cachedScrollTop() {
    return cache?.scrollTop ?? 0;
  }

  let isLoading = $state(!hasCachedContent());
  let error = $state<string | null>(null);
  let content = $state(cachedContent());
  let mimeType = $state('');
  let truncated = $state(false);
  let totalSize = $state(0);
  let treeRoot = $state<TreeNodeData | null>(null);
  let searchTerm = $state(cachedSearchTerm());
  let showSearch = $state(cachedSearchTerm().length > 0);
  let searchInput = $state<HTMLInputElement>(undefined!);
  // @ts-ignore bound via bind:this in template
  let treeContainer = $state<HTMLDivElement>(undefined!);
  let copyFeedback = $state('');
  let expandedPaths: Set<string> = cachedExpandedPaths();
  /** Nothing unfolded yet: the tree opens expanded (initialExpandedPaths), once. */
  let openExpanded = !hasCachedExpansion();
  let pendingScrollTop = cachedScrollTop();

  const fileName = $derived(baseName(filePath));
  const format = $derived(detectFormat(filePath));
  const formatLabel = $derived(
    format === 'json' ? 'JSON' : format === 'yaml' ? 'YAML' : format === 'xml' ? 'XML' : '',
  );
  const nodeCount = $derived(treeRoot ? countNodes(treeRoot) : 0);

  function parseAndBuild(raw: string) {
    if (!format) {
      error = 'Unsupported file format';
      return;
    }
    try {
      const data = parseContent(raw, format);
      const built = buildTree(data, fileName);
      if (openExpanded) {
        for (const p of initialExpandedPaths(built)) expandedPaths.add(p);
        openExpanded = false;
      }
      treeRoot = built;
    } catch (e) {
      error = `Parse error: ${e instanceof Error ? e.message : String(e)}`;
    }
  }

  async function copyPath(path: string) {
    try {
      await navigator.clipboard.writeText(path);
      copyFeedback = path;
      setTimeout(() => { copyFeedback = ''; }, 1500);
    } catch {
      // Clipboard API may not be available
    }
  }

  function toggleSearch() {
    showSearch = !showSearch;
    if (showSearch) {
      requestAnimationFrame(() => searchInput?.focus());
    } else {
      searchTerm = '';
    }
  }

  function closeViewer() {
    onClose?.();
  }

  function updateCache() {
    if (!cache) return;
    onCacheChange({
      ...cache,
      content,
      searchTerm,
      scrollTop: treeContainer?.scrollTop ?? 0,
      expandedPaths,
    });
  }

  // Aborted on destroy: a reply (or deadline) that lands after the viewer is gone must not touch it.
  const lifetime = new AbortController();

  async function loadFile() {
    isLoading = true;
    error = null;

    // Matched by correlation id, bound to the owner's session. The parent keys this viewer on
    // (owner, path), so both are fixed for the life of the instance.
    const outcome = await tryRequest<{
      content?: string;
      mimeType?: string;
      truncated?: boolean;
      totalSize?: number;
    }>(
      'view:readFile',
      { path: filePath, sessionId: sessionId ?? undefined },
      { resultTypes: ['view:fileContent'], errorTypes: [], signal: lifetime.signal, timeoutMs: 15_000 }
    );
    if (lifetime.signal.aborted) return;

    isLoading = false;
    if (!outcome.ok) {
      error = outcome.error.code === 'timeout' ? 'Timeout loading file' : outcome.error.message;
      flushSync();
      return;
    }

    const payload = outcome.value;
    content = payload.content ?? '';
    mimeType = payload.mimeType ?? '';
    truncated = payload.truncated ?? false;
    totalSize = payload.totalSize ?? content.length;

    parseAndBuild(content);
    flushSync();
    updateCache();
  }

  function handleKeydown(event: KeyboardEvent) {
    if (event.key === 'Escape') {
      if (showSearch) {
        toggleSearch();
      } else {
        closeViewer();
      }
    }
    if (event.ctrlKey && event.key === 'f') {
      event.preventDefault();
      toggleSearch();
    }
  }

  /** The window listener's entry: only keys the owning overlay says are this viewer's. */
  function handleWindowKeydown(event: KeyboardEvent) {
    if (ownsKey && !ownsKey(event)) return;
    handleKeydown(event);
  }

  function handleScroll() {
    updateCache();
  }

  onMount(() => {
    if (hasCachedContent()) {
      parseAndBuild(content);
      totalSize = content.length;
      // Restore scroll position after tree renders
      if (pendingScrollTop > 0) {
        requestAnimationFrame(() => {
          if (treeContainer) treeContainer.scrollTop = pendingScrollTop;
        });
      }
    } else {
      loadFile();
    }
    window.addEventListener('keydown', handleWindowKeydown);
    treeContainer?.addEventListener('scroll', handleScroll, { passive: true });
  });

  onDestroy(() => {
    lifetime.abort();
    window.removeEventListener('keydown', handleWindowKeydown);
    treeContainer?.removeEventListener('scroll', handleScroll);
    updateCache();
  });
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="tree-viewer" onkeydown={handleKeydown}>
  <div class="viewer-header">
    <div class="file-info">
      <span class="file-name" title={filePath}>{fileName}</span>
      {#if formatLabel}
        <span class="format-badge">{formatLabel}</span>
      {/if}
      {#if mimeType}
        <span class="mime-badge">{mimeType}</span>
      {/if}
    </div>
    <div class="viewer-actions">
      <button
        type="button"
        class="viewer-btn"
        class:active={showSearch}
        onclick={toggleSearch}
        title="Search (Ctrl+F)"
      >
        Search
      </button>
      {#if onSave}<button type="button" class="viewer-btn" data-testid="viewer-save" title="Save a copy of this file to this computer's Downloads folder" onclick={onSave}>Save to computer</button>{/if}
      <button data-panel-close
        type="button"
        class="viewer-btn close-btn"
        onclick={closeViewer}
        title="Close (Esc)"
      >
        Close
      </button>
    </div>
  </div>

  {#if showSearch}
    <div class="search-bar">
      <input
        bind:this={searchInput}
        bind:value={searchTerm}
        type="text"
        class="search-input"
        placeholder="Filter nodes..."
      />
      {#if searchTerm}
        <button
          type="button"
          class="search-clear"
          onclick={() => { searchTerm = ''; }}
        >
          Clear
        </button>
      {/if}
    </div>
  {/if}

  {#if error}
    <div class="viewer-error">
      <span class="error-message">{error}</span>
      <button type="button" class="retry-btn" onclick={loadFile}>Retry</button>
    </div>
  {/if}

  {#if truncated}
    <div class="truncation-notice">
      File truncated: showing {formatSize(content.length)} of {formatSize(totalSize)}
    </div>
  {/if}

  {#if copyFeedback}
    <div class="copy-feedback">
      Copied: {copyFeedback}
    </div>
  {/if}

  <div class="viewer-content" bind:this={treeContainer}>
    {#if isLoading}
      <div class="loading-overlay">
        <span class="loading-spinner"></span>
        <span>Loading {fileName}...</span>
      </div>
    {:else if treeRoot}
      <div class="tree-container">
        <TreeNode
          node={treeRoot}
          path=""
          depth={0}
          searchTerm={searchTerm}
          {expandedPaths}
          onTogglePath={(p, exp) => {
            if (exp) expandedPaths.add(p);
            else expandedPaths.delete(p);
          }}
          onCopyPath={copyPath}
        />
      </div>
    {/if}
  </div>

  <div class="viewer-footer">
    <span class="footer-path" title={filePath}>{filePath}</span>
    <span class="footer-stats">
      {nodeCount} nodes | {formatSize(totalSize)}
    </span>
    <span class="keyboard-hints">
      <kbd>Esc</kbd> Close
      <kbd>Ctrl+F</kbd> Search
    </span>
  </div>
</div>

<style>
  .tree-viewer {
    display: flex;
    flex-direction: column;
    height: 100%;
    background-color: var(--bg-primary);
    font-family: var(--font-mono);
  }

  .viewer-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: var(--spacing-xs) var(--spacing-sm);
    background: linear-gradient(90deg, var(--bg-tertiary) 0%, color-mix(in srgb, var(--accent) 15%, var(--bg-tertiary)) 100%);
    border-bottom: 1px solid var(--accent);
    flex-shrink: 0;
  }

  .file-info {
    display: flex;
    align-items: center;
    gap: var(--spacing-xs);
    min-width: 0;
  }

  .file-name {
    font-size: 0.9em;
    color: var(--accent);
    font-weight: 500;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .format-badge {
    font-size: 0.7em;
    padding: 1px 6px;
    border-radius: 3px;
    background-color: color-mix(in srgb, var(--accent) 20%, var(--bg-secondary));
    color: var(--accent);
    white-space: nowrap;
    font-weight: 600;
  }

  .mime-badge {
    font-size: 0.7em;
    padding: 1px 6px;
    border-radius: 3px;
    background-color: var(--bg-secondary);
    color: var(--fg-muted);
    white-space: nowrap;
  }

  .viewer-actions {
    display: flex;
    gap: var(--spacing-xs);
    flex-shrink: 0;
  }

  .viewer-btn {
    padding: 4px 12px;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
    background-color: var(--bg-secondary);
    color: var(--fg-secondary);
    transition: all 0.15s;
  }

  .viewer-btn:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  .viewer-btn.active {
    background-color: color-mix(in srgb, var(--accent) 20%, var(--bg-secondary));
    border-color: var(--accent);
    color: var(--accent);
  }

  .close-btn {
    border-color: var(--border-color);
  }

  .search-bar {
    display: flex;
    align-items: center;
    gap: var(--spacing-xs);
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: var(--bg-secondary);
    border-bottom: 1px solid var(--border-color);
    flex-shrink: 0;
  }

  .search-input {
    flex: 1;
    padding: 4px 8px;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    background-color: var(--bg-primary);
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: 0.85em;
    outline: none;
  }

  .search-input:focus {
    border-color: var(--accent);
  }

  .search-clear {
    padding: 4px 8px;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    background-color: var(--bg-tertiary);
    color: var(--fg-secondary);
    font-family: var(--font-mono);
    font-size: 0.8em;
    cursor: pointer;
  }

  .search-clear:hover {
    background-color: var(--bg-hover);
  }

  .viewer-error {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-sm);
    background-color: color-mix(in srgb, var(--intent-error) 20%, var(--bg-secondary));
    border-bottom: 1px solid var(--intent-error);
    flex-shrink: 0;
  }

  .error-message {
    flex: 1;
    color: var(--intent-error);
    font-size: 0.9em;
  }

  .retry-btn {
    padding: 2px 8px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
  }

  .retry-btn:hover {
    background: var(--bg-hover);
  }

  .truncation-notice {
    padding: 4px var(--spacing-sm);
    background-color: color-mix(in srgb, var(--intent-warning) 15%, var(--bg-secondary));
    border-bottom: 1px solid var(--intent-warning);
    color: var(--intent-warning);
    font-size: 0.8em;
    flex-shrink: 0;
  }

  .copy-feedback {
    padding: 4px var(--spacing-sm);
    background-color: color-mix(in srgb, var(--intent-success) 15%, var(--bg-secondary));
    border-bottom: 1px solid var(--intent-success);
    color: var(--intent-success);
    font-size: 0.8em;
    flex-shrink: 0;
  }

  .viewer-content {
    flex: 1;
    min-height: 0;
    overflow: auto;
    position: relative;
  }

  .tree-container {
    padding: var(--spacing-sm);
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
    width: 14px;
    height: 14px;
    border: 2px solid var(--border-color);
    border-top-color: var(--accent);
    border-radius: 50%;
    animation: spin 0.8s linear infinite;
  }

  @keyframes spin {
    to { transform: rotate(360deg); }
  }

  .viewer-footer {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 2px var(--spacing-sm);
    background-color: var(--bg-tertiary);
    border-top: 1px solid var(--border-color);
    font-size: 0.75em;
    color: var(--fg-muted);
    flex-shrink: 0;
    gap: var(--spacing-sm);
  }

  .footer-path {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    min-width: 0;
  }

  .footer-stats {
    white-space: nowrap;
    flex-shrink: 0;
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
