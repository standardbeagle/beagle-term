<script lang="ts">
  import { baseName } from '$lib/utils/path-display';
  import { onMount, flushSync } from 'svelte';
  import { send, on } from '$lib/stores/messages';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { resolveViewer, buildSessionFileUrl } from './viewer-routing';
  import type { ViewerKind } from './viewer-routing';
  import type { ViewerCache } from '$lib/stores/desktop-overlay.svelte';
  import TreeViewer from './TreeViewer.svelte';

  interface Props {
    filePath: string;
    cache: ViewerCache | null;
    onCacheChange: (cache: ViewerCache | null) => void;
    onClose: () => void;
  }

  let { filePath, cache, onCacheChange, onClose }: Props = $props();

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

  const sessionId = $derived(desktopStore.activeSessionId);
  const fileName = $derived(baseName(filePath));

  function handleClose() {
    onClose();
  }

  onMount(() => {
    // If we already have cached viewer resolution, skip the fetch
    if (cache?.resolvedViewer) return;

    const unsub = on<{
      path: string;
      exists?: boolean;
      viewerType?: string;
      mimeType?: string;
      size?: number;
      error?: string;
    }>('view:info', (payload) => {
      if (payload.path !== filePath) return;

      unsub();

      flushSync(() => {
        isLoading = false;

        if (!payload.exists) {
          error = payload.error || 'File not found';
          return;
        }

        const mimeType = payload.mimeType ?? '';
        const viewerType = payload.viewerType ?? 'binary';
        const viewer = resolveViewer(viewerType, mimeType, filePath);

        if (viewer === 'external') {
          send('view:openExternal', { path: filePath, sessionId: sessionId ?? undefined });
          onClose();
          return;
        }

        let url = '';
        if (viewer === 'iframe') {
          url = buildSessionFileUrl(filePath, sessionId);
          iframeUrl = url;
        }

        resolvedViewer = viewer;

        // Initialize cache with resolved viewer info
        onCacheChange({
          resolvedViewer: viewer,
          iframeUrl: url,
          content: '',
          searchTerm: '',
          scrollTop: 0,
          expandedPaths: new Set<string>(),
        });
      });
    });

    send('view:open', { path: filePath, sessionId: sessionId ?? undefined });

    const timeout = setTimeout(() => {
      if (isLoading) {
        unsub();
        flushSync(() => {
          isLoading = false;
          error = 'Timeout resolving file type';
        });
      }
    }, 10000);

    return () => {
      clearTimeout(timeout);
    };
  });

  function handleKeydown(event: KeyboardEvent) {
    if (event.key === 'Escape') {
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
<div class="viewer-overlay" onclick={(e) => { if (e.target === e.currentTarget) handleClose(); }}>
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
      <TreeViewer
        filePath={filePath}
        sessionId={sessionId}
        {cache}
        onCacheChange={onCacheChange}
        onClose={handleClose}
      />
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
          sandbox="allow-same-origin allow-scripts"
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
