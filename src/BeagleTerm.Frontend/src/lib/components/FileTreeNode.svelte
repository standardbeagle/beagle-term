<script lang="ts">
  import { onMount, tick } from 'svelte';
  import { fileTreeStore, type FileTreeEntry } from '$lib/stores/filetree.svelte';
  import { fileTreeReveal, isAncestorOrSelf, revealKey } from '$lib/stores/file-tree-reveal.svelte';
  import Self from './FileTreeNode.svelte';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';
  import { transferStore } from '$lib/stores/transfer.svelte';
  import { portal } from '$lib/actions/portal';
  import ServeMenu from './ServeMenu.svelte';
  import { hasServeEntries, serveStore } from '$lib/stores/serve.svelte';
  import { uiActionsStore } from '$lib/stores/ui-actions.svelte';
  import { actionContextItems } from '$lib/stores/ui-actions-wiring';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import type { ObjectRowActions } from './object-row-actions.svelte';

  interface Props {
    sessionManagerId: string;
    entry: FileTreeEntry;
    /** Nesting depth, for indentation only. */
    level?: number;
    /** What the tree's rows do on the host it shows, the same as a listing's rows. */
    actions: ObjectRowActions;
    /** The folder that files dragged over the tree would go into. */
    dropInto?: string | null;
  }

  let { sessionManagerId, entry, level = 0, actions, dropInto = null }: Props = $props();

  // Server emits kind "dir" | "file" | "symlink" (FileTreeEntry.Kind). A working link is its
  // target's kind with `link` set, so a linked folder expands; "symlink" is a broken link only.
  const isDir = $derived(entry.kind === 'dir');
  let expanded = $state(false);
  let loading = $state(false);
  let destroyed = false;
  // Whether THIS node currently holds a store watch. Watches are refcounted in the store, so an
  // unwatch must only ever balance a watch this node actually issued — a collapse or teardown that
  // lands while the initial list() is still in flight (watch not yet started) must not decrement,
  // or it tears down another instance's live watch on the same (session, path) key.
  let watched = false;

  // Reactive cached children for this directory (populated by the store on listResult/event).
  const children = $derived(fileTreeStore.getEntries(sessionManagerId, entry.path));
  // Non-null when the last listing of this directory failed — show the error rather than a
  // fabricated empty node.
  const error = $derived(fileTreeStore.getError(sessionManagerId, entry.path));

  async function toggle() {
    if (!isDir) return;
    if (expanded) {
      expanded = false;
      if (watched) {
        watched = false;
        fileTreeStore.unwatch(sessionManagerId, entry.path);
      } else {
        // Collapsed while the initial list() was still in flight — no watch to balance, but the
        // in-flight response must not seed a stale cache a later re-expand would trust.
        fileTreeStore.abandon(sessionManagerId, entry.path);
      }
      return;
    }
    expanded = true;
    // Lazy-load only the next level; deeper levels load when their nodes expand.
    if (fileTreeStore.getEntries(sessionManagerId, entry.path) === undefined) {
      await listThenWatch();
      return;
    }
    // Live-update this directory while it is open.
    fileTreeStore.watch(sessionManagerId, entry.path);
    watched = true;
  }

  async function listThenWatch() {
    loading = true;
    let result;
    // Cancelled by someone else's leaving, not by this row's own collapse: ask again.
    do result = await fileTreeStore.list(sessionManagerId, entry.path, 1);
    while (result.error === 'cancelled' && !destroyed && expanded && !watched);
    loading = false;
    // The node may have been torn down OR collapsed during the await above. In either case the
    // teardown path already released/abandoned this node's interest in the directory, so starting
    // a watch now would leak a server-side watch that nothing ever tears down — and the store's
    // reconnect handler would re-issue that orphaned watch on every reconnect for the app's
    // lifetime. Only start the watch if this node is still mounted AND still expanded.
    if (destroyed || !expanded || watched) return;
    // A listing that failed (error reply, silence, disconnect) is not a directory we are showing:
    // no watch. The store recorded the error; the error row offers Retry.
    if (result.error) return;
    // Live-update this directory while it is open.
    fileTreeStore.watch(sessionManagerId, entry.path);
    watched = true;
  }

  function retry() {
    if (loading || !expanded) return;
    void listThenWatch();
  }

  // "Reveal in file tree": a directory on the way to the file opens; the file's own row is marked, scrolled to and
  // focused, which settles the request.
  let rowEl: HTMLButtonElement | undefined = $state();
  let revealed = $state(false);
  $effect(() => {
    const request = fileTreeReveal.current;
    if (!request || request.sessionManagerId !== sessionManagerId) return;
    if (revealKey(entry.path) === request.path) {
      revealed = true;
      fileTreeReveal.settle(request);
      void tick().then(() => {
        rowEl?.scrollIntoView?.({ block: 'nearest' });
        rowEl?.focus({ preventScroll: true });
      });
      setTimeout(() => { revealed = false; }, 2500);
      return;
    }
    if (isDir && !expanded && isAncestorOrSelf(entry.path, request.path)) void toggle();
  });

  // A row's context menu (right-click, Shift+F10 or the Menu key on a focused row), the same for a folder and a
  // file: "Serve ▸" joins it once the host answers that the row can be served (a web-app folder, a page file — the
  // host decides, the tree keeps no list of extensions) and opens the Serve submenu where this one was.
  let menu = $state<{ x: number; y: number } | null>(null);
  let serveAt = $state<{ x: number; y: number } | null>(null);
  // Drawn outside its desktop, a menu would stay up over the next one and start its server there: it closes with a switch.
  let openedOn: string | null = null;
  $effect(() => {
    if (!menu && !serveAt) { openedOn = null; return; }
    const active = desktopStore.activeDesktopId;
    openedOn ??= active;
    if (active !== openedOn) { menu = null; serveAt = null; }
  });
  const serveState = $derived(serveStore.get(sessionManagerId, entry.path));
  const actionPlace = $derived({ sessionManagerId, target: 'folder' as const, path: entry.path });
  const menuItems = $derived<ContextMenuItem[]>([
    ...(hasServeEntries(serveState)
      ? [{ label: 'Serve ▸', title: 'Start a server for this in a new terminal', testId: 'filetree-serve', keepOpen: true,
          action: () => { serveAt = menu; menu = null; } }]
      : []),
    ...(isDir
      ? actions.isRemote
        ? [{ label: 'Upload files…', title: `Upload files from this computer to ${entry.path}`, testId: 'filetree-upload-files',
            action: () => upload('files') },
          { label: 'Upload folder…', title: `Upload folders from this computer to ${entry.path}`, testId: 'filetree-upload-folder',
            action: () => upload('folders') }]
        : []
      : [{ label: 'View', title: `View ${entry.path}`, testId: 'filetree-view', action: () => openFile('view') },
        { label: 'Edit', title: `Edit ${entry.path} on its host`, testId: 'filetree-edit', action: () => openFile('edit') }]),
    isDir
      ? { label: 'Download folder', title: `Download ${entry.path} to this computer`, testId: 'filetree-download-folder',
          action: downloadFolder }
      : { label: 'Download file', title: `Download ${entry.path} to this computer`, testId: 'filetree-download-file',
          action: downloadFile },
    // A folder's actions, the ones scripts added (docs/features/ui-actions.md), once its host says which apply here.
    ...(isDir ? actionContextItems(actionPlace) : [])
  ]);

  function openMenu(e: MouseEvent) {
    e.preventDefault();
    // Asked as the menu opens; "Serve ▸" joins it once the host answers that the row can be served.
    void serveStore.ensure(sessionManagerId, entry.path);
    if (isDir) void uiActionsStore.ensure(actionPlace);
    const rect = rowEl?.getBoundingClientRect();
    // A keyboard-raised contextmenu has no pointer position: open it at the row.
    menu = e.clientX || e.clientY ? { x: e.clientX, y: e.clientY } : { x: rect?.left ?? 0, y: rect?.bottom ?? 0 };
  }

  /** A row's click or Enter: a folder opens or closes; a file's menu opens at the row. */
  function activate(e: MouseEvent) {
    if (isDir) { void toggle(); return; }
    openMenu(e);
  }

  function openFile(how: 'view' | 'edit') {
    menu = null;
    actions.openFile(how, entry.path);
  }

  function upload(kind: 'files' | 'folders') {
    menu = null;
    void actions.pickAndUpload(kind, entry.path);
  }

  function downloadFile() {
    menu = null;
    void transferStore.run('transfer:download', { path: entry.path, sessionManagerId });
  }

  function downloadFolder() {
    menu = null;
    // The whole folder, from the host this tree shows, into the user's Downloads (the backend names it).
    // Its progress, failure (with Retry) and "Open folder" are the transfer tray's, like every transfer.
    void transferStore.run('transfer:downloadTree', { path: entry.path, sessionManagerId });
  }

  onMount(() => {
    return () => {
      destroyed = true;
      // Release this node's watch (if it ever started one) when torn down; a node destroyed
      // mid-list abandons instead, so the late response can't seed a stale unwatched cache.
      if (watched) {
        watched = false;
        fileTreeStore.unwatch(sessionManagerId, entry.path);
      } else if (isDir && expanded) {
        fileTreeStore.abandon(sessionManagerId, entry.path);
      }
    };
  });
</script>

<div class="node" style="padding-left: {level * 14}px">
  <button class="row" class:dir={isDir} class:revealed class:drop-into={isDir && dropInto === entry.path}
    onclick={activate} type="button"
    aria-haspopup={isDir ? undefined : 'menu'}
    bind:this={rowEl} data-path={entry.path} data-kind={entry.kind} data-testid="filetree-row" oncontextmenu={openMenu}>
    {#if isDir}
      <span class="twisty" class:open={expanded}>▶</span>
    {:else}
      <span class="twisty placeholder"></span>
    {/if}
    <span class="icon">{isDir ? '📁' : '📄'}</span>
    <span class="name" class:broken={entry.broken} title={entry.name}>{entry.name}</span>
    {#if entry.link}<span class="link-mark" data-testid="filetree-link"
        title={entry.broken ? `Broken link → ${entry.linkTarget ?? ''}` : `Link → ${entry.linkTarget ?? ''}`}>↪</span>{/if}
    {#if loading}<span class="hint">…</span>{/if}
  </button>
</div>

{#if menu}
  <!-- Out of the tree: over the work, the tree is a layer of its own that a panel in front would cover. -->
  <div use:portal>
    <ContextMenu items={menuItems} x={menu.x} y={menu.y} label={isDir ? 'Folder actions' : 'File actions'} onClose={() => (menu = null)} />
  </div>
{/if}
{#if serveAt}
  <!-- The tree is the window's, not a desktop's: the terminal goes on the active desktop, beside what is in front. -->
  <div use:portal>
    <ServeMenu {sessionManagerId} path={entry.path} x={serveAt.x} y={serveAt.y} onClose={() => (serveAt = null)} />
  </div>
{/if}

{#if isDir && expanded}
  {#if error}
    <!-- Additive, like FileTree.svelte's root banner: surface the error but keep any previously
         listed children visible (the store preserves them on a failed re-list). -->
    <div class="error-row" style="padding-left: {(level + 1) * 14}px" role="alert" title={error}>
      <span class="error-text">⚠ {error}</span>
      <button type="button" class="retry" data-testid="filetree-node-retry" onclick={retry}
        disabled={loading}>{loading ? 'Retrying…' : 'Retry'}</button>
    </div>
  {/if}
  {#if children && children.length > 0}
    {#each children as child (child.path)}
      <Self {sessionManagerId} entry={child} level={level + 1} {actions} {dropInto} />
    {/each}
  {:else if children && children.length === 0 && !loading && !error}
    <div class="empty" style="padding-left: {(level + 1) * 14}px">empty</div>
  {/if}
{/if}

<style>
  .row.revealed,
  .row.drop-into {
    background: var(--surface-selected);
    outline: 1px solid var(--accent);
  }
  .node {
    user-select: none;
  }

  .row {
    display: flex;
    align-items: center;
    gap: 4px;
    width: 100%;
    padding: 2px 6px;
    background: transparent;
    border: none;
    color: var(--text-primary);
    font-size: calc(13 * var(--px));
    font-family: inherit;
    text-align: left;
    cursor: pointer;
  }

  .row:hover {
    background: var(--surface-hover);
  }

  .twisty {
    display: inline-block;
    width: 10px;
    font-size: calc(9 * var(--px));
    color: var(--text-muted);
    transition: transform 0.1s ease;
  }

  .twisty.open {
    transform: rotate(90deg);
  }

  .twisty.placeholder {
    visibility: hidden;
  }

  .icon {
    font-size: calc(12 * var(--px));
  }

  .name {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .hint {
    color: var(--text-muted);
    font-size: calc(11 * var(--px));
  }

  .link-mark {
    color: var(--text-muted);
    font-size: calc(10 * var(--px));
  }

  .name.broken {
    color: var(--accent-red, #e06c75);
    text-decoration: line-through;
  }

  .empty {
    color: var(--text-muted);
    font-size: calc(12 * var(--px));
    font-style: italic;
    padding: 2px 6px;
  }

  .error-row {
    display: flex;
    align-items: center;
    gap: 6px;
    color: var(--intent-error);
    font-size: calc(12 * var(--px));
    padding: 2px 6px;
  }

  .error-text {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  /* Same shape as FileTree.svelte's root Retry and FileTreePanel.svelte's .filetree-ask-again. */
  .retry {
    flex-shrink: 0;
    padding: 0 8px;
    background: none;
    border: 1px solid var(--border);
    border-radius: 3px;
    color: var(--text-muted);
    cursor: pointer;
    font-size: calc(11 * var(--px));
  }
</style>
