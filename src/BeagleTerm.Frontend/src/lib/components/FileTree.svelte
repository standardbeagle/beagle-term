<script lang="ts">
  import { onMount } from 'svelte';
  import { fileTreeStore } from '$lib/stores/filetree.svelte';
  import { capabilityRegistry } from '$lib/stores/capabilities.svelte';
  import FileTreeNode from './FileTreeNode.svelte';
  import { fileTreeReveal, isAncestorOrSelf } from '$lib/stores/file-tree-reveal.svelte';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import { parentDirectory } from '$lib/utils/host-path';
  import { ObjectRowActions } from './object-row-actions.svelte';

  interface Props {
    /** Session whose host filesystem is browsed. Capability gating keys on this id. */
    sessionManagerId: string;
    /** Absolute directory path to show as the tree root. */
    rootPath: string;
  }

  // Both props are the tree's identity — the component does not support them changing in place.
  // Parents must wrap it in {#key `${sessionManagerId}NUL${rootPath}`} so a change remounts. The
  // onMount cleanup captures the mount-time values below because prop getters re-evaluate against
  // the parent's NEW scope during a keyed teardown — unwatching the new path would leak the old
  // server-side watch (the same class of leak as the collapse-during-load race).

  let { sessionManagerId, rootPath }: Props = $props();

  let loading = $state(false);
  let loaded = $state(false);
  let destroyed = false;
  // Whether THIS instance reached fileTreeStore.watch(). Watches are refcounted in the store; an
  // instance destroyed before its watch() call must not unwatch, or it would decrement a count it
  // never incremented and could tear down a sibling instance's live watch on the same key.
  let watched = false;

  // Greys/disables the whole tree until the session advertises the filetree capability.
  const available = $derived(capabilityRegistry.isAvailable(sessionManagerId, 'filetree'));
  const rootEntries = $derived(fileTreeStore.getEntries(sessionManagerId, rootPath));
  const truncated = $derived(fileTreeStore.isTruncated(sessionManagerId, rootPath));
  // Non-null when the last root listing failed (access denied, bridge dropped, …) — lets us show
  // an error instead of a fabricated empty tree.
  const rootError = $derived(fileTreeStore.getError(sessionManagerId, rootPath));

  // The last root listing failed (error reply, silence, disconnect). Stops the lazy-load effect
  // below from re-issuing a failing listing in a loop; the Retry button is the way back.
  let failed = $state(false);

  async function loadRoot() {
    if (!available || destroyed) return;
    loading = true;
    failed = false;
    let result;
    // Cancelled by someone else's leaving (a Git panel on the same folder closes): this tree is still here, so it asks again.
    do result = await fileTreeStore.list(sessionManagerId, rootPath, 1);
    while (result.error === 'cancelled' && !destroyed);
    // Unmounted during the await (e.g. desktop switch)? The onMount cleanup already unwatched, so
    // starting a watch now would leak a server-side watch the store's reconnect handler resurrects
    // forever. Bail before watching.
    if (destroyed) {
      loading = false;
      return;
    }
    if (result.error) {
      // Not loaded and not watched: a directory that never listed is not one we are showing. The
      // store recorded the error (rootError), which renders with a Retry.
      failed = true;
      loading = false;
      return;
    }
    if (!watched) {
      fileTreeStore.watch(sessionManagerId, rootPath);
      watched = true;
    }
    loading = false;
    loaded = true;
  }

  // Upload, View and Edit on this tree's rows happen on the host the tree shows, as they do on a listing's rows.
  const actions = new ObjectRowActions(() => sessionManagerId);

  /** The folder that files dragged over the tree would go into: the one under the pointer, a file's own, else the root. */
  let dropInto = $state<string | null>(null);

  function folderAt(event: DragEvent): string {
    const row = (event.target as Element | null)?.closest?.<HTMLElement>('[data-testid="filetree-row"]');
    const path = row?.dataset.path;
    if (!path) return rootPath;
    return row.dataset.kind === 'dir' ? path : parentDirectory(path) || rootPath;
  }

  function onDragOver(event: DragEvent) {
    if (!available || !event.dataTransfer?.types.includes('Files')) return;
    event.preventDefault();
    event.dataTransfer.dropEffect = 'copy';
    dropInto = folderAt(event);
  }

  function onDragLeave(event: DragEvent) {
    const tree = event.currentTarget as Node;
    if (!(event.relatedTarget instanceof Node && tree.contains(event.relatedTarget))) dropInto = null;
  }

  function onDrop(event: DragEvent) {
    dropInto = null;
    if (!available || !event.dataTransfer?.types.includes('Files')) return;
    event.preventDefault();
    void actions.drop(event, folderAt(event));
  }

  function retryRoot() {
    if (loading) return;
    void loadRoot();
  }

  onMount(() => {
    const mountedSmId = sessionManagerId;
    const mountedRootPath = rootPath;
    const stopActions = actions.start();
    if (available) void loadRoot();
    return () => {
      destroyed = true;
      stopActions();
      if (watched) {
        fileTreeStore.unwatch(mountedSmId, mountedRootPath);
      } else {
        // Destroyed mid-list (never watched): abandon so the completing response can't seed a
        // cache entry nobody owns. No-op if a sibling instance watches the same key.
        fileTreeStore.abandon(mountedSmId, mountedRootPath);
      }
    };
  });

  // A file to reveal that is not under this tree's root cannot be reached by expanding: say so, rather than nothing.
  $effect(() => {
    const request = fileTreeReveal.current;
    if (!request || request.sessionManagerId !== sessionManagerId || isAncestorOrSelf(rootPath, request.path)) return;
    fileTreeReveal.settle(request);
    notificationStore.showToast('Not in the file tree', `${request.path} is outside ${rootPath}, the folder the file tree shows.`, 'info');
  });

  // Load lazily once the capability becomes available (e.g. negotiation finishes after mount).
  $effect(() => {
    if (available && !loaded && !loading && !failed) void loadRoot();
  });
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="filetree" class:unavailable={!available} class:drop-into={dropInto === rootPath} aria-disabled={!available}
  data-sm-id={sessionManagerId} ondragenter={onDragOver} ondragover={onDragOver} ondragleave={onDragLeave} ondrop={onDrop}>
  <div class="header">
    <span class="root-label" title={rootPath}>{rootPath}</span>
    {#if !available}
      <span class="badge">unavailable</span>
    {/if}
  </div>

  {#if available}
    {#if rootError}
      <div class="status error" role="alert" title={rootError}>
        <span class="error-text">⚠ {rootError}</span>
        <button type="button" class="retry" data-testid="filetree-root-retry" onclick={retryRoot}
          disabled={loading}>{loading ? 'Retrying…' : 'Retry'}</button>
      </div>
    {/if}
    {#if loading && !rootEntries && !rootError}
      <div class="status">Loading…</div>
    {:else if rootEntries && rootEntries.length > 0}
      <div class="body">
        {#each rootEntries as entry (entry.path)}
          <FileTreeNode {sessionManagerId} {entry} level={0} {actions} {dropInto} />
        {/each}
        {#if truncated}
          <div class="status truncated">listing truncated — too many entries</div>
        {/if}
      </div>
    {:else if rootEntries && !rootError}
      <div class="status">empty</div>
    {/if}
  {:else}
    <div class="status">File tree not available for this session.</div>
  {/if}
</div>

<style>
  .filetree {
    display: flex;
    flex-direction: column;
    height: 100%;
    overflow: auto;
    background: var(--surface-base);
    color: var(--text-primary);
    font-size: calc(13 * var(--px));
  }

  .filetree.unavailable {
    opacity: 0.5;
    pointer-events: none;
  }

  /* Files dragged over the tree would go into the folder it shows; over a folder's row, that row is marked instead. */
  .filetree.drop-into {
    outline: 2px dashed var(--accent);
    outline-offset: -2px;
  }

  .header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    padding: 6px 8px;
    border-bottom: 1px solid var(--border);
    position: sticky;
    top: 0;
    background: var(--surface-raised);
  }

  .root-label {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-weight: 600;
    color: var(--text-muted);
  }

  .badge {
    flex-shrink: 0;
    font-size: calc(10 * var(--px));
    text-transform: uppercase;
    color: var(--text-muted);
    border: 1px solid var(--border);
    border-radius: 3px;
    padding: 0 4px;
  }

  .body {
    padding: 4px 0;
  }

  .status {
    padding: 6px 10px;
    color: var(--text-muted);
    font-size: calc(12 * var(--px));
  }

  .status.truncated {
    color: var(--intent-warning);
    font-style: italic;
  }

  .status.error {
    display: flex;
    align-items: center;
    gap: 8px;
    color: var(--intent-error);
    background: var(--intent-error-bg);
  }

  .error-text {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  /* Same shape as FileTreePanel.svelte's .filetree-ask-again. */
  .retry {
    flex-shrink: 0;
    padding: 2px 10px;
    background: none;
    border: 1px solid var(--border);
    border-radius: 3px;
    color: var(--text-muted);
    cursor: pointer;
    font-size: 0.85em;
  }
</style>
