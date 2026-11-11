<script lang="ts">
  import { baseName } from '$lib/utils/path-display';
  import { onMount, flushSync } from 'svelte';
  import { send } from '$lib/stores/messages';
  import { tryRequest } from '$lib/stores/rpc';
  import { resolveViewer, buildSessionFileUrl, iframeSandbox } from './viewer-routing';
  import type { ViewerKind } from './viewer-routing';
  import type { ViewerCache } from '$lib/stores/desktop-overlay.svelte';
  import { getDesktopLifecycle } from '$lib/utils/desktop-lifecycle';
  // TreeViewer (and the yaml parser behind it) loads when a tree file is first viewed.
  import { loadTreeViewer } from '$lib/components/lazy-components';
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
    onCacheChange: (cache: ViewerCache | null) => void;
    onClose: () => void;
    /**
     * False while another layer of the same desktop (an agent chat, the database browser, an
     * iframe) is drawn over this viewer — its window-level keys are then not this viewer's.
     */
    topmost?: boolean;
  }

  let { filePath, sessionId = null, cache, onCacheChange, onClose, topmost = true }: Props = $props();

  // Hidden desktops stay mounted; this says whether ours is the one on screen.
  const desktopLifecycle = getDesktopLifecycle();
  let rootElement = $state<HTMLDivElement | undefined>(undefined);

  function cachedResolvedViewer() {
    return (cache?.resolvedViewer as ViewerKind) ?? null;
  }

  function cachedIframeUrl() {
    return cache?.iframeUrl ?? '';
  }

  let isLoading = $state(!cachedResolvedViewer());
  let error = $state<string | null>(null);
  let resolvedViewer = $state<ViewerKind | null>(cachedResolvedViewer());
  let iframeUrl = $state(cachedIframeUrl());

  const fileName = $derived(baseName(filePath));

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
    if (!cache?.resolvedViewer) {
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

        const viewer = resolveViewer(payload.viewerType ?? 'binary', payload.mimeType ?? '', path);

        if (viewer === 'external') {
          send('view:openExternal', { path, sessionId: owner ?? undefined });
          onClose();
          return;
        }

        let url = '';
        if (viewer === 'iframe') {
          // From the backend's loopback file server when it offers one: it answers Range requests
          // (a video seeks, a file past the whole-file cap plays) and serves off the window's UI
          // thread. The page route is the fallback; in the packaged app it is answered on that thread.
          url = typeof payload.fileUrl === 'string' && payload.fileUrl ? payload.fileUrl : buildSessionFileUrl(path, owner);
          iframeUrl = url;
        }

        resolvedViewer = viewer;
        flushSync();

        // Initialize cache with resolved viewer info
        onCacheChange({
          resolvedViewer: viewer,
          iframeUrl: url,
          content: '',
          searchTerm: '',
          scrollTop: 0,
          expandedPaths: new Set<string>(),
        });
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
          filePath={filePath}
          sessionId={sessionId}
          {cache}
          onCacheChange={onCacheChange}
          onClose={handleClose}
          {ownsKey}
        />
      {:catch loadError}
        <div class="error-state" role="alert">
          <span class="error-message">Could not load the tree viewer: {describeLoadError(loadError)}</span>
          <button type="button" class="close-btn" onclick={handleClose}>Close</button>
        </div>
      {/await}
    {:else if resolvedViewer === 'iframe'}
      <div class="iframe-viewer">
        <div class="viewer-header">
          <span class="file-name" title={filePath}>{fileName}</span>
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
          sandbox={iframeSandbox(filePath)}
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
