<script lang="ts" module>
  /** How much of a document is read. A Markdown file past this is shown as a prefix, and says so. */
  export const MARKDOWN_PREVIEW_BYTES = 5 * 1024 * 1024;
</script>

<script lang="ts">
  /**
   * The /view Markdown viewer: a document rendered (KaTeX math included) with a toggle to its raw
   * source. Heavy (marked + KaTeX + DOMPurify), so it is loaded only through `loadMarkdownViewer`.
   *
   * What it shows is a file from a host, so it is treated as untrusted:
   * - `renderDocument` sanitizes it — no script, no forms, frames or styles, nothing that loads by
   *   itself; a remote image is not fetched;
   * - no link ever navigates the app window. An http(s) link opens in a browser panel; a link to
   *   another file opens that file in this viewer, resolved against THIS document's directory on
   *   the same host; `#heading` scrolls; anything else stays put, its target shown on hover.
   */
  import { baseName } from '$lib/utils/path-display';
  import { onMount, flushSync, untrack } from 'svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import type { ViewerCache } from '$lib/stores/desktop-overlay.svelte';
  import { renderDocument, DOCUMENT_ID_PREFIX, handleMarkdownClick } from '$lib/utils/markdown';
  import { resolveDocumentLink, resolveDocumentImage } from './viewer-routing';
  import { formatSize } from './tree-utils';

  interface Props {
    /** The document's ABSOLUTE path on its host (the path the host resolved `view:open` to). */
    filePath: string;
    /** The session manager of the viewer's owner: the host the document — and its links — are on. */
    sessionId?: string | null;
    cache: ViewerCache | null;
    onCacheChange: (cache: ViewerCache | null) => void;
    onClose?: () => void;
    /** Save the file to this computer (the viewer overlay's; absent where it cannot). */
    onSave?: () => void;
    /** Open an http(s) URL somewhere that is not the app window. */
    onOpenUrl?: (url: string) => void;
    /** Open another file on the same host, by absolute path. */
    onOpenFile?: (path: string) => void;
  }

  let { filePath, sessionId = null, cache, onCacheChange, onClose, onOpenUrl, onOpenFile, onSave }: Props = $props();

  // Initial values from the cache: a desktop switch remounts this, and must not refetch. Read once
  // on purpose — the parent keys this component on (owner, path), so a new file is a new instance.
  const initialCache = untrack(() => cache);
  let isLoading = $state(!initialCache?.content);
  let error = $state<string | null>(null);
  let content = $state(initialCache?.content ?? '');
  let truncated = $state(initialCache?.truncated ?? false);
  let totalSize = $state(initialCache?.totalSize ?? 0);
  let raw = $state(initialCache?.markdownRaw ?? false);
  let notice = $state<string | null>(null);
  let scroller = $state<HTMLDivElement | undefined>(undefined);
  let pendingScrollTop = initialCache?.scrollTop ?? 0;

  const fileName = $derived(baseName(filePath));
  const fileUrl = $derived(cache?.fileUrl ?? '');
  const rendered = $derived(
    raw || !content
      ? null
      : renderDocument(content, { image: (src) => resolveDocumentImage(src, filePath, sessionId, fileUrl) })
  );

  const lifetime = new AbortController();
  let noticeTimer: ReturnType<typeof setTimeout> | null = null;

  function showNotice(text: string) {
    notice = text;
    if (noticeTimer !== null) clearTimeout(noticeTimer);
    noticeTimer = setTimeout(() => { notice = null; noticeTimer = null; }, 4000);
  }

  function saveCache() {
    onCacheChange({
      resolvedViewer: 'markdown',
      iframeUrl: '',
      searchTerm: '',
      expandedPaths: new Set<string>(),
      ...cache,
      content,
      truncated,
      totalSize,
      markdownRaw: raw,
      scrollTop: scroller?.scrollTop ?? 0,
    });
  }

  async function load() {
    isLoading = true;
    error = null;
    const outcome = await tryRequest<{ content?: string; truncated?: boolean; totalSize?: number; error?: string }>(
      'view:readFile',
      { path: filePath, sessionId: sessionId ?? undefined, maxSize: MARKDOWN_PREVIEW_BYTES },
      { resultTypes: ['view:fileContent'], errorTypes: [], signal: lifetime.signal, timeoutMs: 15_000 }
    );
    if (lifetime.signal.aborted) return;
    isLoading = false;
    if (!outcome.ok) {
      error = outcome.error.code === 'timeout' ? 'Timeout loading file' : outcome.error.message;
    } else if (outcome.value.error) {
      error = outcome.value.error;
    } else {
      content = outcome.value.content ?? '';
      truncated = outcome.value.truncated ?? false;
      totalSize = outcome.value.totalSize ?? 0;
    }
    flushSync();
    if (!error) saveCache();
  }

  function toggleRaw() {
    raw = !raw;
    if (scroller) scroller.scrollTop = 0;
    saveCache();
  }

  /** `#Setup` finds the heading rendered as `md-setup`: ids are prefixed, and matched by value. */
  function scrollToFragment(id: string) {
    if (!scroller) return;
    const wanted = new Set([DOCUMENT_ID_PREFIX + id, DOCUMENT_ID_PREFIX + id.toLowerCase()]);
    const target = [...scroller.querySelectorAll('[id]')].find((el) => wanted.has(el.id));
    target?.scrollIntoView?.({ block: 'start' });
  }

  /** Every click inside the document is decided here; the browser's default never runs for a link. */
  function handleClick(event: MouseEvent) {
    const code = handleMarkdownClick(event);
    if (code) {
      if (code.action === 'copy') {
        void navigator.clipboard?.writeText(code.code).then(() => showNotice('Copied'), () => {});
      }
      return;
    }
    const anchor = (event.target as Element | null)?.closest?.('a');
    if (!anchor || !scroller?.contains(anchor)) return;
    event.preventDefault();
    const link = resolveDocumentLink(anchor.getAttribute('href') ?? '', filePath);
    switch (link.kind) {
      case 'fragment':
        scrollToFragment(link.id);
        break;
      case 'file':
        if (link.path === filePath) {
          if (link.fragment) scrollToFragment(link.fragment);
        } else if (onOpenFile) {
          onOpenFile(link.path);
        }
        break;
      case 'external':
        if (onOpenUrl) {
          onOpenUrl(link.url);
          showNotice(`Opened ${link.url} in a browser panel`);
        } else {
          showNotice(`Link not followed: ${link.url}`);
        }
        break;
      case 'inert':
        showNotice(`Link not followed: ${link.url}`);
        break;
    }
  }

  /** A middle click would open a link in a new window; the same rules apply, so it does nothing. */
  function handleAuxClick(event: MouseEvent) {
    if ((event.target as Element | null)?.closest?.('a')) event.preventDefault();
  }

  onMount(() => {
    if (content) {
      if (pendingScrollTop > 0) {
        requestAnimationFrame(() => {
          if (scroller && !lifetime.signal.aborted) scroller.scrollTop = pendingScrollTop;
        });
      }
    } else {
      void load();
    }
    // Escape stays ViewerOverlay's (it closes the viewer); nothing here listens for keys.
    return () => {
      lifetime.abort();
      if (noticeTimer !== null) clearTimeout(noticeTimer);
      if (content) saveCache();
    };
  });
</script>

<div class="markdown-viewer">
  <div class="viewer-header">
    <div class="file-info">
      <span class="file-name" title={filePath}>{fileName}</span>
      <span class="format-badge">Markdown</span>
    </div>
    <div class="viewer-actions">
      <button
        type="button"
        class="viewer-btn"
        class:active={raw}
        aria-pressed={raw}
        onclick={toggleRaw}
        disabled={isLoading || !!error}
        title={raw ? 'Show the rendered document' : 'Show the raw source'}
      >
        {raw ? 'Rendered' : 'Raw'}
      </button>
      {#if onSave}<button type="button" class="viewer-btn" data-testid="viewer-save" title="Save a copy of this file to this computer's Downloads folder" onclick={onSave}>Save to computer</button>{/if}
      <button data-panel-close type="button" class="viewer-btn close-btn" onclick={() => onClose?.()} title="Close (Esc)">
        Close
      </button>
    </div>
  </div>

  {#if truncated}
    <div class="viewer-notice" role="status">
      Truncated: showing the first {formatSize(Math.min(MARKDOWN_PREVIEW_BYTES, totalSize))} of {formatSize(totalSize)}
    </div>
  {/if}
  {#if rendered && rendered.blockedImages > 0}
    <div class="viewer-notice" role="status">
      {rendered.blockedImages === 1 ? '1 image was' : `${rendered.blockedImages} images were`} not loaded (remote images are not fetched)
    </div>
  {/if}

  {#if isLoading}
    <div class="viewer-state">
      <span class="loading-spinner"></span>
      <span>Loading {fileName}...</span>
    </div>
  {:else if error}
    <div class="viewer-state">
      <span class="error-message">{error}</span>
      <button type="button" class="viewer-btn" onclick={load}>Retry</button>
    </div>
  {:else}
    <!-- svelte-ignore a11y_click_events_have_key_events -->
    <!-- svelte-ignore a11y_no_static_element_interactions -->
    <div
      class="document-scroll"
      bind:this={scroller}
      onclick={handleClick}
      onauxclick={handleAuxClick}
    >
      {#if raw || !rendered}
        <pre class="markdown-raw">{content}</pre>
      {:else}
        <article class="markdown-body">
          <!-- Sanitized by renderDocument (DOMPurify with the document rules). -->
          {@html rendered.html}
        </article>
      {/if}
    </div>
  {/if}

  {#if notice}
    <div class="viewer-toast" role="status">{notice}</div>
  {/if}
</div>

<style>
  .markdown-viewer {
    display: flex;
    flex-direction: column;
    flex: 1;
    min-height: 0;
    position: relative;
    background: var(--bg-primary);
    color: var(--fg-primary);
  }

  .viewer-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--spacing-sm);
    padding: var(--spacing-xs) var(--spacing-sm);
    background: linear-gradient(90deg, var(--bg-tertiary) 0%, color-mix(in srgb, var(--accent) 15%, var(--bg-tertiary)) 100%);
    border-bottom: 1px solid var(--accent);
    flex-shrink: 0;
    font-family: var(--font-mono);
  }

  .file-info {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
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
    font-size: 0.75em;
    padding: 1px 6px;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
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

  .viewer-btn:hover:not(:disabled) {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  .viewer-btn.active {
    color: var(--accent);
    border-color: var(--accent);
  }

  .viewer-btn:disabled {
    opacity: 0.5;
    cursor: default;
  }

  .viewer-notice {
    padding: 4px var(--spacing-sm);
    font-size: 0.8em;
    font-family: var(--font-mono);
    color: var(--intent-warning);
    background: color-mix(in srgb, var(--intent-warning) 10%, var(--bg-secondary));
    border-bottom: 1px solid var(--border-color);
    flex-shrink: 0;
  }

  .viewer-state {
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

  .document-scroll {
    flex: 1;
    min-height: 0;
    overflow: auto;
    /* The document is untrusted: a position:fixed element in it is trapped to this box (layout)
       and cannot paint over the app outside it (paint). */
    contain: layout paint;
    position: relative;
  }

  .markdown-raw {
    margin: 0;
    padding: var(--spacing-md);
    font-family: var(--font-mono);
    font-size: var(--font-size, 13px);
    line-height: 1.5;
    white-space: pre-wrap;
    word-break: break-word;
    color: var(--fg-primary);
  }

  .markdown-body {
    max-width: 900px;
    margin: 0 auto;
    padding: var(--spacing-md) calc(var(--spacing-md) * 2);
    font-family: var(--font-ui, system-ui, sans-serif);
    font-size: calc(15 * var(--px));
    line-height: 1.6;
    color: var(--fg-primary);
    overflow-wrap: anywhere;
  }

  .markdown-body :global(h1),
  .markdown-body :global(h2),
  .markdown-body :global(h3),
  .markdown-body :global(h4),
  .markdown-body :global(h5),
  .markdown-body :global(h6) {
    margin: 1.2em 0 0.5em;
    line-height: 1.25;
    font-weight: 600;
    color: var(--fg-primary);
    scroll-margin-top: var(--spacing-sm);
  }

  .markdown-body :global(h1) { font-size: 1.9em; padding-bottom: 0.25em; border-bottom: 1px solid var(--border-color); }
  .markdown-body :global(h2) { font-size: 1.45em; padding-bottom: 0.2em; border-bottom: 1px solid var(--border-color); }
  .markdown-body :global(h3) { font-size: 1.2em; }
  .markdown-body :global(h4) { font-size: 1.05em; }
  .markdown-body :global(h5),
  .markdown-body :global(h6) { font-size: 0.95em; color: var(--fg-secondary); }

  .markdown-body :global(> :first-child) { margin-top: 0; }

  .markdown-body :global(p),
  .markdown-body :global(ul),
  .markdown-body :global(ol),
  .markdown-body :global(blockquote),
  .markdown-body :global(table),
  .markdown-body :global(pre) {
    margin: 0 0 0.9em;
  }

  .markdown-body :global(ul),
  .markdown-body :global(ol) {
    padding-left: 1.8em;
  }

  .markdown-body :global(li + li) { margin-top: 0.2em; }

  .markdown-body :global(a) {
    color: var(--accent-blue, var(--accent));
    text-decoration: underline;
    text-underline-offset: 2px;
    cursor: pointer;
  }

  .markdown-body :global(code) {
    background: var(--bg-tertiary);
    padding: 0.15em 0.4em;
    border-radius: 3px;
    font-family: var(--font-mono);
    font-size: 0.88em;
  }

  .markdown-body :global(blockquote) {
    border-left: 3px solid var(--accent);
    padding: 0.2em 1em;
    color: var(--fg-secondary);
  }

  .markdown-body :global(hr) {
    border: none;
    border-top: 1px solid var(--border-color);
    margin: 1.5em 0;
  }

  .markdown-body :global(img) {
    max-width: 100%;
  }

  .markdown-body :global(img.md-image-blocked) {
    display: inline-block;
    padding: 2px 6px;
    border: 1px dashed var(--border-color);
    border-radius: 3px;
    color: var(--fg-muted, var(--fg-secondary));
    font-size: 0.85em;
  }

  .markdown-body :global(table) {
    border-collapse: collapse;
    display: block;
    overflow-x: auto;
    max-width: 100%;
  }

  .markdown-body :global(th),
  .markdown-body :global(td) {
    border: 1px solid var(--border-color);
    padding: 0.35em 0.75em;
  }

  .markdown-body :global(th) {
    background: var(--bg-tertiary);
    font-weight: 600;
  }

  .markdown-body :global(.task-box) {
    font-family: var(--font-mono);
    margin-right: 0.2em;
    color: var(--fg-secondary);
  }

  .markdown-body :global(.task-box.checked) {
    color: var(--intent-success, var(--accent));
  }

  .markdown-body :global(.math-display) {
    margin: 0.9em 0;
    overflow-x: auto;
    overflow-y: hidden;
    text-align: center;
  }

  .markdown-body :global(.math-error) {
    color: var(--intent-error);
  }

  .markdown-body :global(.code-block) {
    margin: 0 0 0.9em;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 6px;
    overflow: hidden;
  }

  .markdown-body :global(.code-toolbar) {
    display: flex;
    justify-content: flex-end;
    align-items: center;
    gap: var(--spacing-xs);
    padding: 3px 8px;
    background: color-mix(in srgb, var(--bg-tertiary) 80%, var(--bg-primary));
    border-bottom: 1px solid var(--border-color);
  }

  .markdown-body :global(.code-lang) {
    margin-right: auto;
    font-size: 0.75em;
    color: var(--fg-secondary);
    font-family: var(--font-mono);
  }

  .markdown-body :global(.code-btn) {
    padding: 1px 8px;
    font-size: 0.75em;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    cursor: pointer;
  }

  .markdown-body :global(.code-btn:hover) {
    background: var(--bg-hover);
    color: var(--accent);
    border-color: var(--accent);
  }

  .markdown-body :global(.code-block pre) {
    margin: 0;
    padding: var(--spacing-sm) var(--spacing-md);
    overflow-x: auto;
    font-family: var(--font-mono);
    font-size: 0.85em;
    line-height: 1.45;
  }

  .markdown-body :global(.code-block code) {
    background: transparent;
    padding: 0;
    border-radius: 0;
    color: var(--fg-primary);
    font-size: inherit;
  }

  .viewer-toast {
    position: absolute;
    right: var(--spacing-md);
    bottom: var(--spacing-md);
    max-width: 70%;
    padding: 6px 12px;
    font-size: 0.8em;
    font-family: var(--font-mono);
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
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
