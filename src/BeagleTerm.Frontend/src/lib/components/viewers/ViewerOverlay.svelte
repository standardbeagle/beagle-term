<script lang="ts">
  import { count } from '$lib/utils/formats.svelte';
  import { baseName } from '$lib/utils/path-display';
  import { onMount, flushSync, untrack } from 'svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { send, on } from '$lib/stores/messages';
  import { tryRequest } from '$lib/stores/rpc';
  import { saveToComputer } from '$lib/utils/save-local';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import { transferStore } from '$lib/stores/transfer.svelte';
  import { isTransferEligible } from '$lib/utils/source';
  import {
    resolveViewer, buildSessionFileUrl, iframeSandbox, isFramedViewer, isMediaViewer,
  } from './viewer-routing';
  import { selfContained } from '$lib/stores/served-html';
  import PageReader from '$lib/components/surfaces/PageReader.svelte';
  import { MAX_PAGE_BYTES } from '$lib/stores/pages';
  import TextViewer from './TextViewer.svelte';
  import MediaViewer from './MediaViewer.svelte';
  import FileListing from '$lib/components/file-listing/FileListing.svelte';
  import { fileTreeStore } from '$lib/stores/filetree.svelte';
  import { directoryObjects } from './directory-listing';
  import type { ObjectData } from '$lib/types';
  import type { ViewerKind } from './viewer-routing';
  import type { ViewerCache } from '$lib/stores/desktop-overlay.svelte';
  import { getDesktopLifecycle } from '$lib/utils/desktop-lifecycle';
  import { notFoundLine, saysNotFound } from '$lib/stores/view-command';
  import { viewerHostLabel } from '$lib/stores/viewer-host-lookup';
  import type { SourceKind } from '$lib/types/desktop';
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
    /**
     * The host the file is on as the viewer's binding records it (`viewerHost`), for naming where a
     * file was looked for. The session above is what it reads through.
     */
    host?: { kind: SourceKind; uri: string } | null;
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
    /** Open this file in the editor instead (the text viewer's Edit button), by absolute path. */
    onEdit?: (path: string) => void;
    /**
     * Shown as a pane beside the terminal (a `viewer` desktop process) rather than over the desktop:
     * no scrim, Escape is the terminal's, it never takes the keyboard, and Close ends the panel.
     */
    panel?: boolean;
    /**
     * A folder's listing: where a file's View goes — a panel beside it for a folder panel, this
     * viewer for the overlay — bound as this viewer is (owner and host). Absent, the row's own
     * action re-derives an owner from the listing's session.
     */
    onOpenFromFolder?: (path: string) => void;
    /** The overlay's "Open in panel": show this path beside the terminal instead, by absolute path. */
    onPanel?: (path: string) => void;
    /**
     * Show an HTML page as a SERVED page in a browser panel (served-html.ts): a page read as file
     * contents cannot load its relative assets. On success this viewer closes — the browser panel
     * took its place; on failure it falls back to the inert rendering and says why.
     */
    onServeHtml?: (path: string, sessionManagerId: string) => Promise<{ ok: true } | { ok: false; reason: string }>;
  }

  let {
    filePath, sessionId = null, host = null, binding = 0, cache, onCacheChange, onClose, topmost = true, onResolvedPath, onOpenUrl,
    onOpenFile, onEdit, panel = false, onOpenFromFolder, onPanel, onServeHtml,
  }: Props = $props();
  // Fixed for the instance's life: a panel never becomes an overlay.
  const asPanel = untrack(() => panel);

  // Hidden desktops stay mounted; this says whether ours is the one on screen.
  const desktopLifecycle = getDesktopLifecycle();
  let rootElement = $state<HTMLDivElement | undefined>(undefined);

  // What this instance mounted on, read ONCE: the loading state and the decision to fetch must
  // agree. Reading `cache` again in onMount let a save landing between the two (the previous
  // file's viewer saving as it was torn down) skip the fetch while the spinner waited for it.
  const mountedCache = untrack(() => cache);

  const VIEWER_KINDS: readonly string[] = ['tree', 'markdown', 'text', 'html', 'image', 'video', 'audio', 'pdf', 'binary'];
  /** The cached kind, if it is one this build draws (an older build cached 'iframe' / 'external'). */
  function cachedResolvedViewer(): ViewerKind | null {
    const kind = mountedCache?.resolvedViewer;
    return kind && VIEWER_KINDS.includes(kind) ? (kind as ViewerKind) : null;
  }

  function cachedIframeUrl() {
    return mountedCache?.iframeUrl ?? '';
  }

  let isLoading = $state(!cachedResolvedViewer());
  let error = $state<string | null>(null);
  /**
   * The session this viewer reads through could not be reached. A quiet state, never an error: the
   * parent re-resolves the session when its owner or host reconnects and remounts the viewer on it.
   */
  let hostUnavailable = $state(false);
  let resolvedViewer = $state<ViewerKind | null>(cachedResolvedViewer());

  // Opened by the user: the viewer takes the keyboard. Text and media take it themselves, on the
  // element their keys work in; this is every other kind (a folder, a tree, a document), a frame
  // later so theirs goes first. A restored or agent-opened viewer never asks (claimOpen refuses).
  $effect(() => {
    const kind = resolvedViewer;
    void centerFocus.openSeq;
    // A panel sits beside the terminal the user is typing into: it never takes the keyboard.
    if (!kind || asPanel) return;
    let frame: number | null = requestAnimationFrame(() => {
      frame = requestAnimationFrame(() => {
        frame = null;
        const root = rootElement;
        if (!root || !untrack(() => centerFocus.claimOpen(root, 'viewer'))) return;
        const into = root.querySelector<HTMLElement>('[tabindex="0"], button:not([disabled]), input:not([disabled])');
        (into ?? root).focus({ preventScroll: true });
      });
    });
    return () => { if (frame !== null) cancelAnimationFrame(frame); };
  });
  let iframeUrl = $state(cachedIframeUrl());
  let mimeType = $state(mountedCache?.mimeType ?? '');
  let fileSize = $state<number | null>(mountedCache?.totalSize ?? null);
  /** An HTML page shown as its source, or a binary file the user asked to read as text anyway. */
  let asText = $state(false);
  /** An HTML page being opened as a served page (a static server starting, its port forwarded). */
  let serving = $state(false);
  /** Why an HTML page is shown inert instead of served (no static server on the host, a failed start). */
  let serveNote = $state<string | null>(null);
  let serveAttempted = false;
  let destroyed = false;
  onMount(() => () => { destroyed = true; });

  async function serveHtml(): Promise<void> {
    const serve = onServeHtml;
    const owner = sessionId;
    if (!serve || !owner) return;
    serving = true;
    serveNote = null;
    const outcome = await serve(resolvedPath, owner).catch((err: unknown) =>
      ({ ok: false as const, reason: err instanceof Error ? err.message : String(err) }));
    if (destroyed) return;
    serving = false;
    // The page is in a browser panel now; this viewer gives way — unless the user turned to the source meanwhile.
    if (outcome.ok) {
      if (!asText) handleClose();
    } else {
      serveNote = outcome.reason;
    }
    flushSync();
  }

  /** A page with everything in it, drawn here: no server, no address. */
  let ownPage = $state.raw<string | null>(null);

  /** The page's text when it needs nothing else; null when it does, or could not be read whole. */
  async function readOwnPage(): Promise<string | null> {
    if (fileSize !== null && fileSize > MAX_PAGE_BYTES) return null;
    const outcome = await tryRequest<{ content?: string; error?: string; truncated?: boolean }>(
      'view:readFile', { path: resolvedPath, sessionId: sessionId ?? undefined, maxSize: MAX_PAGE_BYTES },
      { resultTypes: ['view:fileContent'], errorTypes: [], timeoutMs: 15_000 });
    if (!outcome.ok || outcome.value.error || outcome.value.truncated || typeof outcome.value.content !== 'string') return null;
    return selfContained(outcome.value.content) ? outcome.value.content : null;
  }

  async function showHtml(): Promise<void> {
    serving = true;
    const own = await readOwnPage().catch(() => null);
    if (destroyed) return;
    serving = false;
    if (own === null) return serveHtml();
    ownPage = own;
    flushSync();
  }

  // Any other HTML page is opened served (served-html.ts says why), once per viewer: a cached viewer too.
  $effect(() => {
    if (resolvedViewer !== 'html' || serveAttempted || !sessionId) return;
    serveAttempted = true;
    untrack(() => { void showHtml(); });
  });
  /** The path is a folder: its entries, drawn as the listing `ls` shows. Never cached — a folder changes. */
  let folderRows = $state<ObjectData[] | null>(null);
  let folderTruncated = $state(false);
  /** What "Open in default app" answered, when it failed. */
  let externalError = $state<string | null>(null);
  let externalPending = $state(false);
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
    /** The host's word that the path is a folder (file.stat isDirectory). */
    isDirectory?: boolean;
    /**
     * The backend has no live route to the session the request named (an id from before a daemon
     * handover, a host that is down). Not a fact about the file: the viewer waits for its host.
     */
    sessionUnavailable?: boolean;
    error?: string;
  }

  /** Which file was not found and on which host, or the host's own reason with where it was looked for. */
  function notFoundText(path: string, reason: string | undefined, where: string): string {
    return saysNotFound(reason) ? notFoundLine(path, where) : `${reason} (on ${where})`;
  }

  /** Shows `path` as a folder listing when the host says it is one. False when it is not, or the listing failed. */
  async function openFolder(owner: string, path: string, signal: AbortSignal): Promise<boolean> {
    const stat = await fileTreeStore.stat(owner, path).catch(() => null);
    if (signal.aborted || !stat?.found || stat.entry?.kind !== 'dir') return false;
    const dir = stat.entry.path || path;
    const listing = await fileTreeStore.list(owner, dir).catch(() => null);
    if (signal.aborted || !listing || listing.error) return false;
    resolvedPath = dir;
    folderRows = directoryObjects(listing.entries);
    folderTruncated = listing.truncated;
    flushSync();
    // A panel's row is pinned to the folder the host named, as a file's is (onResolvedPath below).
    if (asPanel && dir !== untrack(() => filePath)) onResolvedPath?.(dir);
    return true;
  }

  let folderReads = 0;
  let folderShown = 0;

  /** After an upload into the folder shown. A folder that can't be read now stays as it was, and an older answer hides nothing newer. */
  async function readFolderAgain() {
    if (destroyed) return;
    const dir = resolvedPath;
    const read = ++folderReads;
    const listing = sessionId ? await fileTreeStore.list(sessionId, dir).catch(() => null) : null;
    if (destroyed || !listing || listing.error || resolvedPath !== dir || read < folderShown) return;
    folderShown = read;
    folderRows = directoryObjects(listing.entries);
    folderTruncated = listing.truncated;
    flushSync();
  }

  onMount(() => {
    const lifetime = new AbortController();
    // Captured so a late reply is only ever applied for the request that asked for it.
    const path = filePath;
    const owner = sessionId;

    // If we already have cached viewer resolution, skip the fetch
    if (!cachedResolvedViewer()) {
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
          // A not-found is answered as `view:info {exists: false, error}`, which the request layer
          // reads as a failed request: it still says WHERE it looked (notFoundText).
          const said = outcome.error.payload as ViewInfo | undefined;
          error = outcome.error.code === 'timeout'
            ? 'Timeout resolving file type'
            : said && typeof said === 'object' && said.exists === false
              ? notFoundText(path, said.error ?? outcome.error.message, viewerHostLabel(owner, untrack(() => host)))
              : outcome.error.message;
          flushSync();
          return;
        }

        const payload = outcome.value;
        if (payload.sessionUnavailable) {
          hostUnavailable = true;
          flushSync();
          return;
        }
        if (payload.exists && payload.isDirectory) {
          // A folder, by the host's own word: shown as its `ls` listing, from the same host.
          const dir = typeof payload.path === 'string' && payload.path ? payload.path : path;
          if (owner && await openFolder(owner, dir, lifetime.signal)) return;
          if (lifetime.signal.aborted) return;
          error = 'This is a folder, and its listing could not be read';
          flushSync();
          return;
        }
        if (!payload.exists) {
          // Not a file — perhaps a folder. The host's own listing answers that (filetree:stat /
          // filetree:list, on the owner's session), and a folder is shown as its `ls` listing.
          if (owner && await openFolder(owner, path, lifetime.signal)) return;
          if (lifetime.signal.aborted) return;
          // Says WHERE it looked: a remote file read on the wrong host is otherwise indistinguishable
          // from a missing one ("File not found" on a path the folder beside it lists).
          error = notFoundText(path, payload.error, viewerHostLabel(owner, untrack(() => host)));
          flushSync();
          return;
        }

        // The host's answer to "which file is that": an absolute path, resolved against the
        // owner's live working directory. Everything after this names the file by it.
        const resolved = typeof payload.path === 'string' && payload.path ? payload.path : path;
        const viewer = resolveViewer(payload.viewerType ?? 'binary', payload.mimeType ?? '', resolved);

        // A binary file used to be handed to the OS here and the viewer closed at once — which on
        // a remote host (nothing to open locally) or for a type with no handler looked like a
        // viewer that flashed and showed nothing. It now stays open and says what the file is.
        let url = '';
        if (isFramedViewer(viewer) || isMediaViewer(viewer)) {
          // From the backend's loopback file server when it offers one: it answers Range requests
          // (a video seeks, a file past the whole-file cap plays) and serves off the window's UI
          // thread. The page route is the fallback; in the packaged app it is answered on that thread.
          url = typeof payload.fileUrl === 'string' && payload.fileUrl ? payload.fileUrl : buildSessionFileUrl(resolved, owner);
          iframeUrl = url;
        }

        resolvedPath = resolved;
        resolvedViewer = viewer;
        mimeType = payload.mimeType ?? '';
        fileSize = typeof payload.size === 'number' ? payload.size : null;
        flushSync();

        // Initialize cache with resolved viewer info
        saveCache({
          resolvedViewer: viewer,
          iframeUrl: url,
          fileUrl: typeof payload.fileUrl === 'string' && payload.fileUrl ? payload.fileUrl : undefined,
          mimeType: mimeType || undefined,
          totalSize: fileSize ?? undefined,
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
    if (asPanel) return;
    if (event.key === 'Escape' && ownsKey(event)) {
      handleClose();
    }
  }

  onMount(() => {
    window.addEventListener('keydown', handleKeydown);
    // A broadcast, matched by path: the reply carries no request id.
    const unsub = on('view:openExternal:result', (p: { path?: string; success?: boolean; error?: string }) => {
      if (!externalPending || p.path !== resolvedPath) return;
      externalPending = false;
      externalError = p.success ? null : (p.error || 'Could not open the file');
      flushSync();
    });
    return () => {
      window.removeEventListener('keydown', handleKeydown);
      unsub();
    };
  });

  function openExternally() {
    externalError = null;
    externalPending = true;
    send('view:openExternal', { path: resolvedPath, sessionId: sessionId ?? undefined });
  }

  const canDownload = $derived(isTransferEligible(sessionId ?? undefined));
  // Any file the viewer shows can be saved to this computer (files:saveLocal: the app reads it from its host, capped,
  // and writes it into Downloads). The same act as a terminal link's "Save to this computer".
  async function saveLocal() {
    const where = await saveToComputer({ path: resolvedPath }, sessionId);
    if (where) notificationStore.showToast('Saved to this computer', where, 'success');
  }
  function download() {
    if (!sessionId) return;
    void transferStore.run('transfer:download', { path: resolvedPath, sessionManagerId: sessionId });
  }

  function sizeLabel(bytes: number): string {
    if (bytes < 1024) return `${bytes} B`;
    if (bytes < 1024 * 1024) return `${count(bytes / 1024, 1)} KB`;
    return `${count(bytes / (1024 * 1024), 1)} MB`;
  }

  const editHandler = $derived(onEdit ? () => onEdit(resolvedPath) : undefined);
  const panelHandler = $derived(onPanel && !asPanel ? () => onPanel(resolvedPath) : undefined);
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<!-- svelte-ignore a11y_click_events_have_key_events -->
<div class="viewer-overlay" class:panel={asPanel} data-testid={asPanel ? 'viewer-panel' : undefined} tabindex="-1" bind:this={rootElement}
  onclick={(e) => { if (!asPanel && e.target === e.currentTarget) handleClose(); }}>
  <div class="viewer-container">
    {#if isLoading}
      <div class="loading-state">
        <span class="loading-spinner"></span>
        <span>Opening {fileName}...</span>
      </div>
    {:else if hostUnavailable}
      <div class="loading-state" role="status" data-testid="viewer-host-unavailable">
        <span>Waiting for the host {fileName} is on to reconnect…</span>
        {#if !asPanel}
          <button data-panel-close type="button" class="close-btn" onclick={handleClose}>Close</button>
        {/if}
      </div>
    {:else if folderRows}
      <div class="folder-view" data-testid="viewer-folder">
        <div class="folder-header">
          <span class="folder-path" title={resolvedPath}>{resolvedPath}</span>
          <span class="folder-count">{folderRows.length}{folderTruncated ? '+' : ''} entries</span>
          {#if panelHandler}
            <button type="button" class="close-btn" data-testid="viewer-to-panel" title="Show this folder beside the terminal; a file opened from it opens beside it too" onclick={panelHandler}>Open in panel</button>
          {/if}
          <button data-panel-close type="button" class="close-btn" onclick={handleClose} aria-label="Close">Close</button>
        </div>
        {#if folderRows.length === 0}
          <div class="folder-empty">This folder is empty.</div>
        {:else}
          <div class="folder-body">
            <FileListing objects={folderRows} sessionManagerId={sessionId ?? undefined} viewKey="viewer-folder:{resolvedPath}" inViewer
              onView={onOpenFromFolder} onUploaded={readFolderAgain} />
          </div>
        {/if}
      </div>
    {:else if error}
      <div class="error-state">
        <span class="error-message" data-testid="viewer-error">{error}</span>
        <button data-panel-close type="button" class="close-btn" onclick={handleClose}>Close</button>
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
          onSave={saveLocal}
          {ownsKey}
        />
      {:catch loadError}
        <div class="error-state" role="alert">
          <span class="error-message">Could not load the tree viewer: {describeLoadError(loadError)}</span>
          <button data-panel-close type="button" class="close-btn" onclick={handleClose}>Close</button>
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
          onSave={saveLocal}
          {onOpenUrl}
          {onOpenFile}
        />
      {:catch loadError}
        <div class="error-state" role="alert">
          <span class="error-message">Could not load the Markdown viewer: {describeLoadError(loadError)}</span>
          <button data-panel-close type="button" class="close-btn" onclick={handleClose}>Close</button>
        </div>
      {/await}
    {:else if resolvedViewer === 'text' || ((resolvedViewer === 'html' || resolvedViewer === 'binary') && asText)}
      <TextViewer
        filePath={resolvedPath}
        {sessionId}
        {cache}
        onCacheChange={saveCache}
        onClose={handleClose}
          onSave={saveLocal}
        onEdit={editHandler}
        altView={resolvedViewer === 'html'
          ? { label: 'Rendered', title: 'Show the rendered page', onSelect: () => (asText = false) }
          : resolvedViewer === 'binary'
            ? { label: 'Details', title: 'Back to the file details', onSelect: () => (asText = false) }
            : undefined}
      />
    {:else if resolvedViewer && isMediaViewer(resolvedViewer)}
      <MediaViewer kind={resolvedViewer} filePath={resolvedPath} url={iframeUrl} sizeBytes={fileSize} onClose={handleClose} onSave={saveLocal} onPanel={panelHandler} />
    {:else if resolvedViewer === 'html' && serving}
      <div class="loading-state" role="status" data-testid="viewer-html-serving">
        <span class="loading-spinner"></span>
        <span>Opening {fileName}…</span>
        <button type="button" class="close-btn" title="Show the page's source" onclick={() => (asText = true)}>Source</button>
      </div>
    {:else if resolvedViewer && isFramedViewer(resolvedViewer)}
      <div class="iframe-viewer">
        <div class="viewer-header">
          <span class="file-name" title={resolvedPath}>{fileName}</span>
          <span class="hdr-actions">
            {#if resolvedViewer === 'html'}
              {#if onServeHtml && sessionId}
                <button type="button" class="close-btn" data-testid="viewer-html-serve" title="Serve the page from its folder and open it in a browser panel, where its images, videos and scripts load" onclick={() => void serveHtml()}>Open served</button>
              {/if}
              <button type="button" class="close-btn" title="Show the page's source" onclick={() => (asText = true)}>Source</button>
            {/if}
            {#if panelHandler}
              <button type="button" class="close-btn" data-testid="viewer-to-panel" title="Show it beside the terminal instead" onclick={panelHandler}>Open in panel</button>
            {/if}
            <button type="button" class="close-btn" data-testid="viewer-save" title="Save a copy of this file to this computer's Downloads folder" onclick={saveLocal}>Save to computer</button>
            <button data-panel-close type="button" class="close-btn" onclick={handleClose} title="Close (Esc)">Close</button>
          </span>
        </div>
        {#if resolvedViewer === 'html' && serveNote}
          <div class="serve-note" role="status" data-testid="viewer-html-serve-note">
            Shown from the file, so its relative images, videos and scripts do not load: {serveNote}
          </div>
        {/if}
        {#if ownPage !== null && resolvedViewer === 'html'}
          <!-- Whose host a link's localhost is (link-open, originOf). -->
          <div class="own-page" data-session-manager-id={sessionId}><PageReader title={fileName} html={ownPage} place={`file:${resolvedPath}`} fill /></div>
        {:else}
        <iframe
          src={iframeUrl}
          title={fileName}
          class="viewer-iframe"
          sandbox={iframeSandbox(resolvedPath)}
        ></iframe>
        {/if}
      </div>
    {:else if resolvedViewer === 'binary'}
      <div class="iframe-viewer">
        <div class="viewer-header">
          <span class="file-name" title={resolvedPath}>{fileName}</span>
          <button data-panel-close type="button" class="close-btn" onclick={handleClose} title="Close (Esc)">Close</button>
        </div>
        <div class="binary-panel" data-testid="binary-panel">
          <div class="binary-icon" aria-hidden="true">⬚</div>
          <div class="binary-title">No preview for {fileName}</div>
          <dl class="binary-facts">
            <dt>Type</dt><dd>{mimeType || 'unknown'}</dd>
            {#if fileSize !== null}<dt>Size</dt><dd>{sizeLabel(fileSize)}</dd>{/if}
            <dt>Path</dt><dd class="path">{resolvedPath}</dd>
          </dl>
          <div class="binary-actions">
            <button type="button" class="close-btn" onclick={openExternally} disabled={externalPending}>Open in default app</button>
            <button type="button" class="close-btn" data-testid="viewer-save" title="Save a copy of this file to this computer's Downloads folder" onclick={saveLocal}>Save to computer</button>
            {#if canDownload}
              <button type="button" class="close-btn" title="Copy into Downloads/beagle-transfers with progress" onclick={download}>Download</button>
            {/if}
            <button type="button" class="close-btn" onclick={() => (asText = true)}>Show as text</button>
            {#if editHandler}
              <button type="button" class="close-btn" onclick={editHandler}>Edit</button>
            {/if}
          </div>
          {#if externalError}
            <div class="error-message" role="alert">{externalError}</div>
          {/if}
        </div>
      </div>
    {/if}
  </div>
</div>

<style>
  /* Focusable only as the fallback target of an open; the controls inside carry the ring. */
  .viewer-overlay:focus { outline: none; }

  .viewer-overlay {
    position: absolute;
    inset: 0;
    background-color: var(--scrim-overlay);
    display: flex;
    align-items: stretch;
    justify-content: stretch;
    z-index: 10;
  }

  /* A pane beside the terminal: the pane is the frame, so no scrim, margin or shadow. */
  .viewer-overlay.panel {
    position: relative;
    inset: auto;
    flex: 1;
    min-height: 0;
    min-width: 0;
    height: 100%;
    background: none;
    z-index: auto;
  }
  .viewer-overlay.panel .viewer-container {
    margin: 0;
    border: none;
    border-radius: 0;
    box-shadow: none;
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
  .serve-note {
    padding: 6px 12px;
    font-size: 0.85em;
    color: var(--fg-secondary);
    border-bottom: 1px solid var(--border-color);
  }

  .folder-view {
    display: flex;
    flex-direction: column;
    height: 100%;
    min-height: 0;
  }
  .folder-header {
    display: flex;
    align-items: center;
    gap: 12px;
    padding: 8px 12px;
    border-bottom: 1px solid var(--border-color);
  }
  .folder-path {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-family: var(--font-mono);
  }
  .folder-count {
    color: var(--fg-muted);
    font-size: 0.9em;
  }
  .folder-body {
    flex: 1;
    min-height: 0;
    overflow: auto;
    padding: 8px 12px;
  }
  .folder-empty {
    padding: 24px;
    color: var(--fg-muted);
  }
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

  .hdr-actions { display: flex; gap: var(--spacing-xs); }

  .binary-panel {
    flex: 1; display: flex; flex-direction: column; align-items: center; justify-content: center;
    gap: var(--spacing-sm); padding: var(--spacing-md); font-family: var(--font-mono); color: var(--fg-secondary);
  }
  .binary-icon { font-size: calc(48 * var(--px)); color: var(--fg-muted); }
  .binary-title { color: var(--fg-primary); font-weight: 500; }
  .binary-facts { display: grid; grid-template-columns: auto 1fr; gap: 2px 12px; margin: 0; font-size: 0.85em; max-width: 100%; }
  .binary-facts dt { color: var(--fg-muted); text-align: right; }
  .binary-facts dd { margin: 0; overflow-wrap: anywhere; }
  .binary-actions { display: flex; flex-wrap: wrap; gap: var(--spacing-xs); justify-content: center; margin-top: var(--spacing-sm); }
  .close-btn:disabled { opacity: 0.5; cursor: default; }

  .own-page {
    display: contents;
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
