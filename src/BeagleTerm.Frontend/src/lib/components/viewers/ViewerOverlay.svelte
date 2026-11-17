<script lang="ts">
  import { baseName } from '$lib/utils/path-display';
  import { onMount, flushSync, untrack } from 'svelte';
  import { send } from '$lib/stores/messages';
  import { tryRequest } from '$lib/stores/rpc';
  import { resolveViewer, buildSessionFileUrl, iframeSandbox } from './viewer-routing';
  import type { ViewerKind } from './viewer-routing';
  import type { ViewerCache } from '$lib/stores/desktop-overlay.svelte';
  import { getDesktopLifecycle } from '$lib/utils/desktop-lifecycle';
  // TreeViewer (and the yaml parser behind it) loads when a tree file is first viewed.
  import { loadTreeViewer, loadMarkdownViewer } from '$lib/components/lazy-components';
  import { describeLoadError } from '$lib/utils/lazy-module';

  interface Props {
    filePath: string;
    /**
     * The session manager of the viewer's durable owner (the process it was opened from), NOT the
     * active tab's: a remote file must keep reading from its host after the user switches tabs.
     * The parent keys this component on (owner, path), so neither changes under a live instance.
     */
    sessionId?: string | null;
    cache: ViewerCache | null;
    /**
     * Which opening of the viewer this instance shows (`DesktopOverlayState.viewerBinding`), read
     * once at mount and handed back with every cache save.
     */
    binding?: number;
    /**
     * Hand back the cache, saying which opening it belongs to. A viewer saves its cache as it is
     * torn down, and it is torn down BECAUSE the overlay moved to another file — so the parent
     * drops a save from an earlier binding, or the next file mounts on the previous file's cache
     * and never loads. (A binding, not a path: teardown reads signals at their pre-change values,
     * so "is this still the open path?" asked from a teardown always says yes.)
     */
    onCacheChange: (cache: ViewerCache | null, binding: number) => void;
    onClose: () => void;
    /**
     * False while another layer of the same desktop (an agent chat, the database browser, an
     * iframe) is drawn over this viewer — its window-level keys are then not this viewer's.
     */
    topmost?: boolean;
    /**
     * The host resolved `filePath` (relative to the owner's working directory, or `~/…`) to this
     * absolute path. Called once, after the cache holding the resolution is handed back, so the
     * parent can pin the viewer — and its persisted record — to the file actually opened, not to
     * whatever the same relative path will mean after the session `cd`s elsewhere.
     */
    onResolvedPath?: (path: string) => void;
    /** Open an http(s) URL from a document somewhere that is not the app window (a browser panel). */
    onOpenUrl?: (url: string) => void;
    /** Open another file on the same host (a document's relative link), by absolute path. */
    onOpenFile?: (path: string) => void;
  }

  let {
    filePath, sessionId = null, binding = 0, cache, onCacheChange, onClose, topmost = true, onResolvedPath, onOpenUrl,
    onOpenFile,
  }: Props = $props();

  // Hidden desktops stay mounted; this says whether ours is the one on screen.
  const desktopLifecycle = getDesktopLifecycle();
  let rootElement = $state<HTMLDivElement | undefined>(undefined);

  // What this instance mounted on, read ONCE: the loading state and the decision to fetch must
  // agree. Reading `cache` again in onMount let a save landing between the two (the previous
  // file's viewer saving as it was torn down) skip the fetch while the spinner waited for it.
  const mountedCache = untrack(() => cache);

  function cachedResolvedViewer() {
    return (mountedCache?.resolvedViewer as ViewerKind) ?? null;
  }

  function cachedIframeUrl() {
    return mountedCache?.iframeUrl ?? '';
  }

  let isLoading = $state(!cachedResolvedViewer());
  let error = $state<string | null>(null);
  let resolvedViewer = $state<ViewerKind | null>(cachedResolvedViewer());
  let iframeUrl = $state(cachedIframeUrl());
  // Fixed for the life of the instance: the parent keys it on (owner, path).
  const boundBinding = untrack(() => binding);
  function saveCache(next: ViewerCache | null) {
    onCacheChange(next, boundBinding);
  }

  // What the viewers read: the host's absolute path once `view:info` has named it. A cached
  // viewer was already pinned to it, so `filePath` is that path.
  let resolvedPath = $state(untrack(() => filePath));

  const fileName = $derived(baseName(resolvedPath));

  function handleClose() {
    onClose();
  }

  interface ViewInfo {
    path: string;
    exists?: boolean;
    viewerType?: string;
    fileUrl?: string | null;
    mimeType?: string;
    size?: number;
    error?: string;
  }

  onMount(() => {
    const lifetime = new AbortController();
    // Captured so a late reply is only ever applied for the request that asked for it.
    const path = filePath;
    const owner = sessionId;

    // If we already have cached viewer resolution, skip the fetch
    if (!mountedCache?.resolvedViewer) {
      void (async () => {
        // Matched by correlation id (never by path: two viewers of the same path on different
        // hosts would swap answers), bound to the owner's session, aborted when we unmount.
        const outcome = await tryRequest<ViewInfo>(
          'view:open',
          { path, sessionId: owner ?? undefined },
          { resultTypes: ['view:info'], errorTypes: [], signal: lifetime.signal, timeoutMs: 10_000 }
        );
        if (lifetime.signal.aborted) return;

        isLoading = false;
        if (!outcome.ok) {
          error = outcome.error.code === 'timeout'
            ? 'Timeout resolving file type'
            : outcome.error.message;
          flushSync();
          return;
        }

        const payload = outcome.value;
        if (!payload.exists) {
          error = payload.error || 'File not found';
          flushSync();
          return;
        }

        // The host's answer to "which file is that": an absolute path, resolved against the
        // owner's live working directory. Everything after this names the file by it.
        const resolved = typeof payload.path === 'string' && payload.path ? payload.path : path;
        const viewer = resolveViewer(payload.viewerType ?? 'binary', payload.mimeType ?? '', resolved);

        if (viewer === 'external') {
          send('view:openExternal', { path: resolved, sessionId: owner ?? undefined });
          onClose();
          return;
        }

        let url = '';
        if (viewer === 'iframe') {
          // From the backend's loopback file server when it offers one: it answers Range requests
          // (a video seeks, a file past the whole-file cap plays) and serves off the window's UI
          // thread. The page route is the fallback; in the packaged app it is answered on that thread.
          url = typeof payload.fileUrl === 'string' && payload.fileUrl ? payload.fileUrl : buildSessionFileUrl(resolved, owner);
          iframeUrl = url;
        }

        resolvedPath = resolved;
        resolvedViewer = viewer;
        flushSync();

        // Initialize cache with resolved viewer info
        saveCache({
          resolvedViewer: viewer,
          iframeUrl: url,
          fileUrl: typeof payload.fileUrl === 'string' && payload.fileUrl ? payload.fileUrl : undefined,
          content: '',
          searchTerm: '',
          scrollTop: 0,
          expandedPaths: new Set<string>(),
        });
        if (resolved !== path) onResolvedPath?.(resolved);
      })();
    }

    return () => lifetime.abort();
  });

  /**
   * Whether a window-level key is THIS viewer's to act on.
   *
   * The listener is on `window`, and every desktop's overlay stack stays mounted while hidden
   * (CSS, not unmount), so without this one Escape closed the viewer on every desktop at once —
   * and fired from any input anywhere in the app. Same rule as Terminal's window handler (only
   * the active desktop reacts), plus: only while this viewer is the topmost layer of its
   * desktop, only if nothing closer to the key already handled it, and never when the key was
   * typed into something else's text field or a dialog. A key from a plain control outside the
   * stack still counts: clicking this desktop's tab leaves focus on the tab, and Escape from
   * there is still about the viewer in front.
   */
  function ownsKey(event: KeyboardEvent): boolean {
    if (desktopLifecycle && !desktopLifecycle.isActive) return false;
    if (!topmost || event.defaultPrevented) return false;
    const target = event.target;
    if (!(target instanceof Element) || target === document.body || target === document.documentElement) return true;
    // The stack this viewer is a layer of: the command input underneath keeps focus when `/view`
    // opens a file, and Escape from there must still close the viewer.
    const stack = rootElement?.closest('.overlay-layer')?.parentElement ?? rootElement;
    if (stack?.contains(target)) return true;
    if (target.closest('[role="dialog"], dialog')) return false;
    return !(target instanceof HTMLElement && (target.isContentEditable || target.matches('input, textarea, select')));
  }

  function handleKeydown(event: KeyboardEvent) {
    if (event.key === 'Escape' && ownsKey(event)) {
      handleClose();
    }
  }

  onMount(() => {
    window.addEventListener('keydown', handleKeydown);
    return () => window.removeEventListener('keydown', handleKeydown);
  });
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<!-- svelte-ignore a11y_click_events_have_key_events -->
<div class="viewer-overlay" bind:this={rootElement} onclick={(e) => { if (e.target === e.currentTarget) handleClose(); }}>
  <div class="viewer-container">
    {#if isLoading}
      <div class="loading-state">
        <span class="loading-spinner"></span>
        <span>Opening {fileName}...</span>
      </div>
    {:else if error}
      <div class="error-state">
        <span class="error-message">{error}</span>
        <button type="button" class="close-btn" onclick={handleClose}>Close</button>
      </div>
    {:else if resolvedViewer === 'tree'}
      {#await loadTreeViewer()}
        <div class="loading-state">
          <span class="loading-spinner"></span>
          <span>Opening {fileName}...</span>
        </div>
      {:then { default: TreeViewer }}
        <TreeViewer
          filePath={resolvedPath}
          sessionId={sessionId}
          {cache}
          onCacheChange={saveCache}
          onClose={handleClose}
          {ownsKey}
        />
      {:catch loadError}
        <div class="error-state" role="alert">
          <span class="error-message">Could not load the tree viewer: {describeLoadError(loadError)}</span>
          <button type="button" class="close-btn" onclick={handleClose}>Close</button>
        </div>
      {/await}
    {:else if resolvedViewer === 'markdown'}
      {#await loadMarkdownViewer()}
        <div class="loading-state">
          <span class="loading-spinner"></span>
          <span>Opening {fileName}...</span>
        </div>
      {:then { default: MarkdownViewer }}
        <MarkdownViewer
          filePath={resolvedPath}
          sessionId={sessionId}
          {cache}
          onCacheChange={saveCache}
          onClose={handleClose}
          {onOpenUrl}
          {onOpenFile}
        />
      {:catch loadError}
        <div class="error-state" role="alert">
          <span class="error-message">Could not load the Markdown viewer: {describeLoadError(loadError)}</span>
          <button type="button" class="close-btn" onclick={handleClose}>Close</button>
        </div>
      {/await}
    {:else if resolvedViewer === 'iframe'}
      <div class="iframe-viewer">
        <div class="viewer-header">
          <span class="file-name" title={resolvedPath}>{fileName}</span>
          <button
            type="button"
            class="close-btn"
            onclick={handleClose}
            title="Close (Esc)"
          >
            Close
          </button>
        </div>
        <iframe
          src={iframeUrl}
          title={fileName}
          class="viewer-iframe"
          sandbox={iframeSandbox(resolvedPath)}
        ></iframe>
      </div>
    {/if}
  </div>
</div>

<style>
  .viewer-overlay {
    position: absolute;
    inset: 0;
    background-color: var(--scrim-overlay);
    display: flex;
    align-items: stretch;
    justify-content: stretch;
    z-index: 10;
  }

  .viewer-container {
    flex: 1;
    margin: var(--spacing-md);
    border-radius: 6px;
    overflow: hidden;
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    box-shadow: 0 8px 32px var(--scrim-overlay);
    display: flex;
    flex-direction: column;
  }

  .loading-state,
  .error-state {
    flex: 1;
    display: flex;
    align-items: center;
    justify-content: center;
    gap: var(--spacing-sm);
    color: var(--fg-secondary);
    font-family: var(--font-mono);
  }

  .error-message {
    color: var(--intent-error);
  }

  .iframe-viewer {
    display: flex;
    flex-direction: column;
    flex: 1;
    min-height: 0;
  }

  .viewer-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: var(--spacing-xs) var(--spacing-sm);
    background: linear-gradient(90deg, var(--bg-tertiary) 0%, color-mix(in srgb, var(--accent) 15%, var(--bg-tertiary)) 100%);
    border-bottom: 1px solid var(--accent);
    flex-shrink: 0;
    font-family: var(--font-mono);
  }

  .file-name {
    font-size: 0.9em;
    color: var(--accent);
    font-weight: 500;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .viewer-iframe {
    flex: 1;
    border: none;
    background-color: var(--bg-primary);
  }

  .close-btn {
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

  .close-btn:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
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
</style>
