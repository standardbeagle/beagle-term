<!--
  A directory listing (`Get-ChildItem`, ps-bash `ls` / `find`): every row a file-system entry. Five
  ways to look at it. Each listing keeps the mode picked in it (`ListingViewMode`, keyed by
  `viewKey`); one that never picked shows the `fileListing.defaultView` preference (⚙ opens it in
  Settings). What is expanded,
  selected and sorted belongs to the listing (`FileListingState`) so switching mode keeps it.

  Files and folders dropped on it, or picked with Upload, land in the directory it SHOWS — not the
  session's cwd, which may have moved on.
-->
<script lang="ts">
  import './file-listing.css';
  import { onMount } from 'svelte';
  import type { ObjectData } from '$lib/types';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { getDropZoneLabel } from '$lib/utils/drop-upload';
  import { parentDirectory } from '$lib/utils/host-path';
  import DropZone from '../DropZone.svelte';
  import { ObjectRowActions } from '../object-row-actions.svelte';
  import { humanSize, primaryAction, rowPath, summarize, type FileEntry, type SortKey } from './file-entry';
  import { FileListingState } from './file-listing-state.svelte';
  import { FILE_VIEW_MODES, ListingViewMode, fileViewModeStore } from './file-view-mode.svelte';
  import { settingsDialog } from '$lib/stores/settings-dialog.svelte';
  import FileLongView from './FileLongView.svelte';
  import FileGridView from './FileGridView.svelte';
  import FileColumnsView from './FileColumnsView.svelte';
  import FileTilesView from './FileTilesView.svelte';
  import FilePopoverLayer from './FilePopoverLayer.svelte';
  import { FilePopovers } from './file-popovers.svelte';
  import ServeMenu from '../ServeMenu.svelte';
  import { hasServeEntries, serveStore } from '$lib/stores/serve.svelte';
  import ContextMenu from '../ContextMenu.svelte';
  import { uiActionsStore } from '$lib/stores/ui-actions.svelte';
  import { actionContextItems } from '$lib/stores/ui-actions-wiring';
  import { desktopStore } from '$lib/stores/desktop.svelte';

  interface Props {
    objects: ObjectData[];
    /** Session-manager id of the process that produced the listing: every action runs there. */
    sessionManagerId?: string;
    /** Stable identity of this listing (execution + output group): keeps its own view mode across a desktop switch. */
    viewKey?: string;
    /** Shown inside the file viewer: a file opened from here returns to this folder when closed. */
    inViewer?: boolean;
    /** Where a file's View goes instead of the viewer overlay (a folder viewer panel opens it in a panel beside it). */
    onView?: (path: string) => void;
    /** Reads the folder again after an upload into it (the file viewer's folder). Without it, what was sent joins the rows. */
    onUploaded?: () => void;
    /** Rows drawn struck through, with `markedLabel` as their tooltip (an X-ray stage's dropped samples). */
    markedIds?: ReadonlySet<string>;
    markedLabel?: string;
  }

  let { objects, sessionManagerId, viewKey, inViewer = false, onView, onUploaded, markedIds, markedLabel }: Props = $props();

  const rowActions = new ObjectRowActions(() => sessionManagerId, () => inViewer, () => onView);
  const ls = new FileListingState(
    () => objects,
    () => sessionManagerId ?? rowActions.producingSessionManagerId(),
    () => ({ ids: markedIds, label: markedLabel }),
    () => (inViewer ? 'listing' : undefined),
    () => viewKey
  );

  const pop = new FilePopovers();

  const viewMode = new ListingViewMode(() => viewKey);
  const mode = $derived(viewMode.current);
  const isRemote = $derived(rowActions.isRemote);
  const summary = $derived(summarize(ls.baseEntries));

  /** The directory this listing shows: the parent of its rows, else the session's cwd. */
  const listedDirectory = $derived.by(() => {
    const parent = parentDirectory(objects[0] ? rowPath(objects[0]) : '');
    return parent || (sessionManagerStore.getCwd(rowActions.producingSessionManagerId()) ?? '');
  });
  const rootLabel = $derived(listedDirectory.split(/[\\/]/).filter(Boolean).pop() ?? listedDirectory);
  /** Uploads go to the folder being browsed in grid / tiles, else the listed one. */
  const uploadTarget = $derived(
    (mode === 'grid' || mode === 'tiles') && ls.browseFolder?.fullPath ? ls.browseFolder.fullPath : listedDirectory
  );

  // "Serve" for the folder the listing shows (docs/features/serve.md). The host is asked when the listing is pointed
  // at or focused — not for every listing in scrollback — and the button shows only once it says there is something.
  const listingSm = $derived(rowActions.producingSessionManagerId());
  const listingServe = $derived(serveStore.get(listingSm, listedDirectory));
  let serveMenu = $state<{ x: number; y: number } | null>(null);
  const SERVE_HINT_MS = 30_000;

  // The listed folder's actions (docs/features/ui-actions.md), asked at the same moment as Serve: the button shows once
  // its host says some apply here.
  const listingPlace = $derived({ sessionManagerId: listingSm, target: 'folder' as const, path: listedDirectory });
  const listingActions = $derived(listedDirectory ? actionContextItems(listingPlace).map((i) => ({ ...i, separatorBefore: false })) : []);
  let actionsMenu = $state<{ x: number; y: number } | null>(null);

  function askServe() {
    if (!listedDirectory) return;
    void serveStore.ensure(listingSm, listedDirectory, SERVE_HINT_MS);
    void uiActionsStore.ensure(listingPlace, SERVE_HINT_MS);
  }

  function openActionsMenu(event: MouseEvent) {
    const r = (event.currentTarget as HTMLElement).getBoundingClientRect();
    actionsMenu = { x: r.left, y: r.bottom + 2 };
  }

  function openServeMenu(event: MouseEvent) {
    const r = (event.currentTarget as HTMLElement).getBoundingClientRect();
    serveMenu = { x: r.left, y: r.bottom + 2 };
  }

  let dropDepth = $state(0);
  /** The long view is too narrow for its size or modified column: sorting by them moves here. */
  let longHidesSort = $state(false);
  const dropLabel = $derived(getDropZoneLabel(undefined, uploadTarget));

  /** Sends files to the folder shown, and shows them in it once they are there. */
  async function uploadHere(send: (targetDir: string) => Promise<string[]>) {
    // Taken now: the user may open another folder while the files go.
    const [target, listed] = [uploadTarget, uploadTarget === listedDirectory];
    const origin = ls.uploadOrigin(rowActions.producingSessionManagerId());
    const names = await send(target);
    if (!names.length) return;
    if (listed && onUploaded) {
      onUploaded();
      await ls.readOpenAgain(names, origin);
    } else await ls.showUploaded(target, names, listed, origin);
  }

  function hasFiles(event: DragEvent): boolean {
    return !!event.dataTransfer?.types.includes('Files');
  }

  function onDropEnter(event: DragEvent) {
    if (!hasFiles(event)) return;
    event.preventDefault();
    event.stopPropagation();
    dropDepth++;
  }

  function onDropOver(event: DragEvent) {
    if (!hasFiles(event)) return;
    event.preventDefault();
    event.stopPropagation();
    if (event.dataTransfer) event.dataTransfer.dropEffect = 'copy';
  }

  function onDrop(event: DragEvent) {
    event.preventDefault();
    // Stop here: the terminal underneath has its own drop zone (the session's cwd), and a drop on
    // a listing means THIS directory.
    event.stopPropagation();
    dropDepth = 0;
    void uploadHere((dir) => rowActions.drop(event, dir));
  }

  /** "Open" from a folder's menu: expand in place, step into it, or open the next column. */
  function openFolder(entry: FileEntry) {
    if (mode === 'grid' || mode === 'tiles') ls.openFolder(entry);
    else if (mode === 'columns') {
      const pane = ls.columnPanes.findIndex((p) => p.entries.some((x) => x.id === entry.id));
      if (pane >= 0) ls.selectInColumn(pane, entry);
    } else void ls.toggleExpand(entry);
  }

  function openLabel(entry: FileEntry): string {
    if (mode === 'long' || mode === 'tree') return ls.expanded.has(entry.id) ? 'Collapse' : 'Expand';
    return 'Open';
  }

  /** A file's primary action (view, else edit). False when it has none. */
  function activate(entry: FileEntry): boolean {
    const action = primaryAction(entry);
    if (!action) return false;
    rowActions.dispatch(action, entry.obj);
    return true;
  }

  const SORTS: { key: SortKey; label: string }[] = [
    { key: 'none', label: 'as listed' },
    { key: 'name', label: 'name' },
    { key: 'ext', label: 'extension' },
    { key: 'size', label: 'size' },
    { key: 'mtime', label: 'modified' }
  ];

  function onSortChange(event: Event) {
    const key = (event.currentTarget as HTMLSelectElement).value as SortKey;
    ls.sort = { key, desc: key === 'size' || key === 'mtime' };
  }

  function totalSize(bytes: number): string {
    const h = humanSize(bytes);
    return `${h.num}${h.unit || ' B'}`;
  }

  onMount(() => {
    void fileViewModeStore.ensureLoaded();
    const detachViewMode = viewMode.attach();
    const stopActions = rowActions.start();
    return () => {
      detachViewMode();
      stopActions();
      pop.destroy();
      ls.destroy();
    };
  });
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div
  class="object-table-wrapper file-listing drop-target mode-{mode}"
  data-testid="file-listing"
  data-file-mode={mode}
  ondragenter={onDropEnter}
  ondragover={onDropOver}
  ondragleave={() => { dropDepth = Math.max(0, dropDepth - 1); }}
  ondrop={onDrop}
  onpointerdown={(ev) => { pop.notePointer(ev); pop.onScroll(); }}
  onpointerenter={askServe}
  onfocusin={askServe}
>
  {#if dropDepth > 0}
    <DropZone label={dropLabel} />
  {/if}

  <div class="fl-toolbar">
    {#if listedDirectory}<span class="fl-path" title={listedDirectory}>{listedDirectory}</span>{/if}
    <span class="fl-summary" data-testid="file-listing-summary">
      {#if summary.dirs}<b>{summary.dirs}</b> {summary.dirs === 1 ? 'dir' : 'dirs'}{/if}{#if summary.dirs && summary.files}{' '}·{' '}{/if}{#if summary.files}<b>{summary.files}</b> {summary.files === 1 ? 'file' : 'files'}{#if summary.bytes}{' '}({totalSize(summary.bytes)}){/if}{/if}{#if !summary.dirs && !summary.files}empty{/if}
    </span>
    <span class="fl-spacer"></span>
    {#if hasServeEntries(listingServe)}
      <button type="button" class="fl-tool" data-testid="file-listing-serve" aria-haspopup="menu"
        title="Serve {listedDirectory}: its dev server, scripts or a static server, in a new terminal"
        onclick={openServeMenu}>▶ Serve ▸</button>
    {/if}
    {#if listingActions.length > 0}
      <button type="button" class="fl-tool" data-testid="file-listing-actions" aria-haspopup="menu"
        title="Actions for {listedDirectory}" onclick={openActionsMenu}>⚡ Actions ▸</button>
    {/if}
    {#if isRemote}
      <button type="button" class="fl-tool transfer-action" onclick={() => uploadHere((dir) => rowActions.pickAndUpload('files', dir))}
        title="Upload files from this computer to {uploadTarget || 'the directory shown'}">⬆ Upload files</button>
      <button type="button" class="fl-tool transfer-action" onclick={() => uploadHere((dir) => rowActions.pickAndUpload('folders', dir))}
        title="Upload folders from this computer to {uploadTarget || 'the directory shown'}">⬆ Upload folder</button>
    {/if}
    {#if mode !== 'long' || longHidesSort}
      <label class="fl-sort-label">
        <span class="sz-none">sort</span>
        <select class="fl-select" value={ls.sort.key} onchange={onSortChange} aria-label="Sort files">
          {#each SORTS as s (s.key)}<option value={s.key}>{s.label}</option>{/each}
        </select>
      </label>
    {/if}
    <div class="fl-modes" role="group" aria-label="View">
      {#each FILE_VIEW_MODES as m (m.mode)}
        <button type="button" class="fl-mode" data-file-mode-button={m.mode} aria-pressed={mode === m.mode}
          title={m.title} onclick={() => viewMode.choose(m.mode)}>{m.label}</button>
      {/each}
      <button type="button" class="fl-mode fl-mode-settings" data-testid="file-listing-settings"
        title="File listing settings — default view" aria-label="File listing settings"
        onclick={() => settingsDialog.open({ query: 'fileListing' })}>⚙</button>
    </div>
  </div>

  {#if mode === 'long' || mode === 'tree'}
    <FileLongView {ls} {rowActions} {pop} {isRemote} {rootLabel} variant={mode} onActivate={activate} bind:hidesSortable={longHidesSort} />
  {:else if mode === 'grid'}
    <FileGridView {ls} {rowActions} {pop} {isRemote} {rootLabel} onActivate={activate} />
  {:else if mode === 'columns'}
    <FileColumnsView {ls} {rowActions} {pop} {isRemote} onActivate={activate} />
  {:else}
    <FileTilesView {ls} {pop} {rootLabel} onActivate={activate} />
  {/if}

  {#if serveMenu && listingSm && listedDirectory}
    {@const beside = rowActions.producingProcess()}
    <ServeMenu sessionManagerId={listingSm} path={listedDirectory} x={serveMenu.x} y={serveMenu.y}
      onClose={() => (serveMenu = null)}
      place={{ desktopId: desktopStore.activeDesktopId, beside: beside?.desktopId === desktopStore.activeDesktopId ? beside.processId : null }} />
  {/if}

  {#if actionsMenu && listingActions.length > 0}
    <ContextMenu items={listingActions} x={actionsMenu.x} y={actionsMenu.y} label="Actions" onClose={() => (actionsMenu = null)} />
  {/if}

  <FilePopoverLayer {pop} now={ls.now} {rowActions} {isRemote} onOpen={openFolder} {openLabel} />
</div>

<style>
  .fl-sort-label { display: inline-flex; align-items: center; gap: 4px; }
</style>
