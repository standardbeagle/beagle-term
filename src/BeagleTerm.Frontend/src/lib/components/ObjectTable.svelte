<script lang="ts">
  import { onMount } from 'svelte';
  import type { ObjectData, ObjectActionDef, ChildrenResultPayload, ColumnDef } from '$lib/types';
  import { send, on } from '$lib/stores/messages';
  import { tryRequest } from '$lib/stores/rpc';
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { transferStore, formatBytes as transferFormatBytes, calculateSpeed, formatSpeed } from '$lib/stores/transfer.svelte';
  import type { TransferEntry } from '$lib/stores/transfer.svelte';
  import { isTransferEligible } from '$lib/utils/source';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { getDropEligibilityError, validateDropFiles, getDropZoneLabel } from '$lib/utils/drop-upload';
  import DropZone from './DropZone.svelte';

  const overlayManager = getOverlayManager();

  interface Props {
    objects: ObjectData[];
    /** Session-manager id of the process that produced these objects. Tree expansion
     *  (sm:children) MUST run on the producing session so a WSL/SSH listing's children
     *  are listed on the same host — not the local default. Falls back to the active
     *  foreground process for callers that don't (yet) thread it. */
    sessionManagerId?: string;
  }

  let { objects, sessionManagerId }: Props = $props();

  // Track expanded states
  let treeExpandedRows = $state<Set<string>>(new Set());
  let infoExpandedRows = $state<Set<string>>(new Set());
  let loadingRows = $state<Set<string>>(new Set());
  let childrenCache = $state<Map<string, ObjectData[]>>(new Map());

  // Keyboard tree navigation (roving tabindex over the flattened visible rows).
  let focusedId = $state<string | null>(null);
  // @ts-ignore bound via bind:this in template
  let gridEl = $state<HTMLDivElement>(undefined!);

  // Live process updates
  let processUpdates = $state<Map<number, ProcessUpdateData>>(new Map());
  let watchedPids = $state<Set<number>>(new Set());
  let isWatching = $state(false);

  interface ProcessUpdateData {
    cpuPercent: number;
    workingSet: number;
    threadCount: number;
    handleCount: number;
    lastUpdate: number;
  }

  // Track active transfers per file path for inline progress
  let rowTransfers = $state<Map<string, string>>(new Map()); // path -> transferId

  // Detect remote session for showing download actions
  const isRemoteSession = $derived(() => {
    const proc = desktopStore.activeForegroundProcess;
    if (!proc) return false;
    return isTransferEligible(proc.sessionManagerId);
  });

  function isFileKind(kind: string): boolean {
    return kind === 'fileInfo' || kind === 'directoryInfo' || kind === 'fileEntry';
  }

  function requestDownload(obj: ObjectData) {
    const path = getPath(obj);
    if (!path) return;
    const sessionId = desktopStore.activeSessionId;
    if (!sessionId) return;
    send('transfer:download', { path, sessionId });
    // Track transfer for this path -- the transferStore will be updated
    // when transfer:started fires with the transferId from the backend
    rowTransfers = new Map(rowTransfers).set(path, 'pending');
  }

  function getRowTransfer(obj: ObjectData): TransferEntry | undefined {
    const path = getPath(obj);
    if (!path) return undefined;
    const transferId = rowTransfers.get(path);
    if (!transferId || transferId === 'pending') return undefined;
    return transferStore.get(transferId);
  }

  function isProcessKind(kind: string): boolean {
    return kind === 'process' || kind === 'processEntry';
  }

  // Check if we have process objects
  const hasProcesses = $derived(objects.some(obj => isProcessKind(obj.kind)));

  // Get PIDs from process objects
  function getProcessPids(): number[] {
    return objects
      .filter(obj => isProcessKind(obj.kind))
      .map(obj => {
        const pid = obj.properties?.Id ?? obj.properties?.ProcessId;
        return typeof pid === 'number' ? pid : parseInt(String(pid), 10);
      })
      .filter(pid => !isNaN(pid));
  }

  /**
   * Resolve {PropertyName} placeholders in an action template against an object's properties.
   */
  function resolveTemplate(template: string, obj: ObjectData): string {
    return template.replace(/\{(\w+)\}/g, (_, key) => {
      const val = obj.properties?.[key];
      return val != null ? String(val) : obj.displayName ?? '';
    });
  }

  /**
   * Dispatch a data-driven action from the backend.
   */
  function dispatchAction(action: ObjectActionDef, obj: ObjectData) {
    const resolved = resolveTemplate(action.value, obj);
    switch (action.actionType) {
      case 'execute':
        if (resolved) desktopStore.execute(resolved);
        break;
      case 'copy':
        if (resolved) navigator.clipboard.writeText(resolved);
        break;
      case 'edit':
        // Opens the editor overlay directly. This used to send `file:edit`, which no handler has
        // ever registered — the action silently did nothing. Routed through the overlay manager so
        // it lands in the same state `/edit` uses, rather than becoming a third way in.
        if (resolved) {
          const overlay = overlayManager.activeOverlay;
          if (overlay) overlayManager.openEditor(overlay, resolved);
        }
        break;
      case 'database':
        // The row's full path on the host of the session that produced this listing — the same
        // route as `edit`, pinned to the listing's own session rather than whatever is in front.
        if (resolved) {
          const overlay = overlayManager.activeOverlay;
          const smId = sessionManagerId ?? desktopStore.activeForegroundProcess?.sessionManagerId ?? null;
          if (overlay) overlayManager.openDatabase(overlay, resolved, { sessionManagerId: smId });
        }
        break;
      case 'download':
        requestDownload(obj);
        break;
    }
  }

  /**
   * Get actions for an object: backend-provided actions + frontend-only additions (download for remote).
   */
  function getActions(obj: ObjectData): ObjectActionDef[] {
    const actions = [...(obj.actions ?? [])];

    // Add download action for file-like objects on remote sessions
    if (isRemoteSession() && isFileKind(obj.kind)) {
      actions.push({
        icon: '⬇', label: 'Download', title: 'Download from remote',
        actionType: 'download', value: ''
      });
    }

    return actions;
  }

  function getPath(obj: ObjectData): string {
    return obj.path || (obj.properties?.FullName as string) || obj.displayName || '';
  }

  // --- Drop target: files and folders from the OS land in the LISTED directory ---

  /** A directory listing: every row is a file-system entry. Only those accept a drop. */
  const isFileListing = $derived(objects.length > 0 && objects.every((o) => isFileKind(o.kind)));

  /**
   * The directory this listing shows — the parent of its rows, which is the same for every row
   * of a `Get-ChildItem` — pinned from the rows themselves rather than read from the session's
   * live cwd, which may have moved on since. The cwd is only the fallback for a listing whose
   * rows carry no path.
   */
  const listedDirectory = $derived.by(() => {
    const first = objects[0] ? getPath(objects[0]) : '';
    const cut = Math.max(first.lastIndexOf('/'), first.lastIndexOf('\\'));
    if (cut > 0) return first.slice(0, cut);
    if (cut === 0) return first.slice(0, 1);
    const smId = sessionManagerId ?? desktopStore.activeForegroundProcess?.sessionManagerId;
    return sessionManagerStore.getCwd(smId) ?? '';
  });

  let dropDepth = $state(0);
  const showDropZone = $derived(isFileListing && dropDepth > 0);
  const dropLabel = $derived(getDropZoneLabel(undefined, listedDirectory));

  function onDropEnter(event: DragEvent) {
    if (!isFileListing || !event.dataTransfer?.types.includes('Files')) return;
    event.preventDefault();
    event.stopPropagation();
    dropDepth++;
  }

  function onDropOver(event: DragEvent) {
    if (!isFileListing || !event.dataTransfer?.types.includes('Files')) return;
    event.preventDefault();
    event.stopPropagation();
    event.dataTransfer.dropEffect = 'copy';
  }

  function onDropLeave() {
    dropDepth = Math.max(0, dropDepth - 1);
  }

  function onDrop(event: DragEvent) {
    if (!isFileListing) return;
    event.preventDefault();
    // Stop here: the terminal underneath has its own drop zone (the session's cwd), and a drop
    // on a listing means THIS directory, which is not necessarily where the session is now.
    event.stopPropagation();
    dropDepth = 0;
    if (!event.dataTransfer) return;

    const smId = sessionManagerId ?? desktopStore.activeForegroundProcess?.sessionManagerId;
    const eligibilityError = getDropEligibilityError(smId);
    if (eligibilityError) {
      desktopStore.addSystemInfo('(file drop)', eligibilityError);
      return;
    }
    const result = validateDropFiles(event.dataTransfer, { enforceSizeLimit: false });
    if (!result.ok) {
      desktopStore.addSystemInfo('(file drop)', result.error);
      return;
    }
    if (!listedDirectory) {
      desktopStore.addSystemInfo('(file drop)', 'Could not tell which directory this listing shows');
      return;
    }

    send('transfer:uploadTree', {
      localPaths: result.files.map((f) => f.path),
      targetDir: listedDirectory,
      sessionManagerId: smId,
      sessionId: desktopStore.activeSessionId ?? undefined
    });
    const names = result.files.map((f) => f.name + (f.isDirectory ? '/' : '')).join(', ');
    desktopStore.addSystemInfo(
      '(file drop)',
      `Uploading ${result.files.length} item${result.files.length > 1 ? 's' : ''} to ${listedDirectory}: ${names}`
    );
  }

  const columns = $derived(objects[0]?.columns ?? []);
  const hasColumns = $derived(columns.length > 0);

  onMount(() => {
    const unsubs: (() => void)[] = [];
    // transfer:complete schedules a delayed cleanup of the row-transfer map (see below); track
    // the timer ids so unmount clears them instead of a stray write hitting a torn-down component.
    const cleanupTimers = new Set<ReturnType<typeof setTimeout>>();

    // Track transfer:started to correlate file paths with transfer IDs
    unsubs.push(on<{ transferId: string; filename: string; direction: string }>('transfer:started', (payload) => {
      // Find the pending row transfer that matches this filename
      for (const [path, status] of rowTransfers.entries()) {
        if (status === 'pending' && path.endsWith(payload.filename)) {
          rowTransfers = new Map(rowTransfers).set(path, payload.transferId);
          break;
        }
      }
    }));

    // Clean up completed/errored transfers from row tracking after a delay
    unsubs.push(on<{ transferId: string }>('transfer:complete', (payload) => {
      const timerId = setTimeout(() => {
        cleanupTimers.delete(timerId);
        const next = new Map(rowTransfers);
        for (const [path, tid] of next.entries()) {
          if (tid === payload.transferId) next.delete(path);
        }
        rowTransfers = next;
      }, 3000);
      cleanupTimers.add(timerId);
    }));

    // `children:result` is awaited by toggleTreeExpand through the shared RPC layer — no
    // broadcast subscription needed, and a request that never answers now clears its spinner
    // instead of leaving the row loading forever.

    // Handle process updates
    unsubs.push(on<{
      pid: number;
      processName: string;
      cpuPercent: number;
      workingSet: number;
      threadCount: number;
      handleCount: number;
    }>('process:updated', (payload) => {
      processUpdates = new Map(processUpdates).set(payload.pid, {
        cpuPercent: payload.cpuPercent,
        workingSet: payload.workingSet,
        threadCount: payload.threadCount,
        handleCount: payload.handleCount,
        lastUpdate: Date.now()
      });
    }));

    // Handle process exit
    unsubs.push(on<{ pid: number }>('process:exited', (payload) => {
      processUpdates = new Map([...processUpdates].filter(([pid]) => pid !== payload.pid));
      watchedPids = new Set([...watchedPids].filter(p => p !== payload.pid));
    }));

    return () => {
      unsubs.forEach(u => u());
      cleanupTimers.forEach(id => clearTimeout(id));
      cleanupTimers.clear();
      // Stop watching when component unmounts
      if (isWatching) {
        send('process:unwatchAll', {});
      }
    };
  });

  async function toggleTreeExpand(obj: ObjectData) {
    if (!obj.isExpandable || !obj.path) return;

    if (treeExpandedRows.has(obj.id)) {
      treeExpandedRows = new Set([...treeExpandedRows].filter(r => r !== obj.id));
      return;
    }

    treeExpandedRows = new Set([...treeExpandedRows, obj.id]);
    if (childrenCache.has(obj.path)) return;

    const path = obj.path;
    loadingRows = new Set([...loadingRows, obj.id]);
    // Route children to the session that PRODUCED these objects, not the current
    // foreground process. They diverge when the listing is in scrollback while a
    // different (often local) session is foreground — which made a WSL/SSH listing's
    // children get listed on the local host (wrong schema + wrong data). The backend
    // defaults a missing sessionManagerId to the LOCAL session, so always send the
    // producing id; fall back to the foreground only when it wasn't threaded through.
    const smId = sessionManagerId ?? desktopStore.activeForegroundProcess?.sessionManagerId;

    const outcome = await tryRequest<ChildrenResultPayload>(
      'sm:children',
      { path, ...(smId ? { sessionManagerId: smId } : {}) },
      { resultTypes: ['children:result'] }
    );

    // The spinner clears on every route, including failure — a row that cannot be expanded
    // must stop claiming it is loading.
    loadingRows = new Set([...loadingRows].filter(id => id !== obj.id));
    if (!outcome.ok) {
      console.error(`[ObjectTable] sm:children("${path}") failed: ${outcome.error.message}`);
      return;
    }
    childrenCache = new Map(childrenCache).set(outcome.value.path, outcome.value.children);
  }

  function toggleInfoExpand(obj: ObjectData) {
    if (infoExpandedRows.has(obj.id)) {
      infoExpandedRows = new Set([...infoExpandedRows].filter(r => r !== obj.id));
    } else {
      infoExpandedRows = new Set([...infoExpandedRows, obj.id]);
    }
  }

  function getAlignClass(align?: string): string {
    if (align === 'right') return 'align-right';
    if (align === 'center') return 'align-center';
    return '';
  }

  /**
   * Resolve the value for a header column on a given row by COLUMN IDENTITY, not
   * grid position. Children fetched via sm:children can carry a different column
   * schema (count/order) than the root listing whose columns define the grid +
   * header; rendering their `columnValues` positionally made cells land under the
   * wrong headers and shifted the icons/actions cells out of alignment. Looking the
   * value up by the row's own column name (then its property bag, then displayName)
   * keeps every row aligned to the shared header regardless of its native shape.
   */
  function cellValue(obj: ObjectData, col: ColumnDef): string {
    const cols = obj.columns;
    if (cols && cols.length) {
      const idx = cols.findIndex(c => c.name === col.name);
      if (idx >= 0) return obj.columnValues?.[idx] ?? '';
    }
    const prop = obj.properties?.[col.name];
    if (prop != null) return formatValue(prop);
    if (col.name === 'Name') return obj.displayName ?? '';
    return '';
  }

  function formatValue(value: unknown): string {
    if (value === null || value === undefined) return '';
    if (typeof value === 'string') return value.length > 50 ? value.substring(0, 50) + '...' : value;
    if (Array.isArray(value)) return `[${value.length}]`;
    if (typeof value === 'object') return '{...}';
    return String(value);
  }

  function getKindIcon(kind: string, obj?: ObjectData): string {
    if (kind === 'fileEntry') {
      return obj?.properties?.IsDirectory ? '📁' : '📄';
    }
    const icons: Record<string, string> = {
      fileInfo: '📄',
      directoryInfo: '📁',
      process: '⚙️',
      generic: '📋',
      gitCommit: '●',
      gitBranch: '⑂',
      gitRemote: '☁',
      gitStatus: '◎',
      gitDiff: '±',
      gitStash: '⊟',
      gitReflog: '↺',
      gitBlame: '⊜',
      gitTag: '⚑',
      gitDag: '◆'
    };
    return icons[kind] || '📋';
  }

  function getChildren(obj: ObjectData): ObjectData[] {
    if (!obj.path) return [];
    return childrenCache.get(obj.path) ?? [];
  }

  // --- Keyboard tree navigation ------------------------------------------

  interface VisibleRow { obj: ObjectData; depth: number; parentId: string | null; }

  // Depth-first flattening of every currently-rendered row, in display order.
  // Mirrors the objectRow snippet's recursion so arrow-key indices line up
  // exactly with what's on screen.
  const visibleRows = $derived.by<VisibleRow[]>(() => {
    const acc: VisibleRow[] = [];
    const walk = (list: ObjectData[], depth: number, parentId: string | null) => {
      for (const obj of list) {
        acc.push({ obj, depth, parentId });
        if (treeExpandedRows.has(obj.id)) {
          const kids = getChildren(obj);
          if (kids.length) walk(kids, depth + 1, obj.id);
        }
      }
    };
    walk(objects, 0, null);
    return acc;
  });

  // Row that owns the single tab stop (roving tabindex). Falls back to the
  // first row so the tree is reachable via Tab before anything is focused.
  const effectiveFocusId = $derived(focusedId ?? visibleRows[0]?.obj.id ?? null);

  // A fresh command replaces `objects` — drop stale focus so we don't point at
  // a row that no longer exists.
  $effect(() => {
    objects;
    focusedId = null;
  });

  function focusRow(id: string | null) {
    focusedId = id;
    if (!id || !gridEl) return;
    requestAnimationFrame(() => {
      const el = gridEl?.querySelector<HTMLElement>(`[data-tree-row="${CSS.escape(id)}"]`);
      el?.focus();
      el?.scrollIntoView({ block: 'nearest' });
    });
  }

  function handleTreeKeydown(event: KeyboardEvent) {
    const action = keybindingsStore.matchTreeAction(event);
    if (!action) return;

    // Inner interactive controls own their own keys — typing in an input, activating
    // a button, arrow-stepping within a field. Never hijack ANY tree key (arrows,
    // Home/End, Enter/Space, the `i` info toggle) when focus is on one; previously
    // only tree:activate was exempted, so e.g. pressing `i` with a download button
    // focused toggled the info panel and inline inputs would lose keystrokes.
    const target = event.target as HTMLElement;
    const innerControl = target.closest('button, input, a, textarea, select');
    if (innerControl && innerControl !== gridEl) return;

    const rows = visibleRows;
    if (rows.length === 0) return;

    // First navigation key just selects the first row.
    if (focusedId === null) {
      event.preventDefault();
      focusRow(rows[0].obj.id);
      return;
    }

    let idx = rows.findIndex((r) => r.obj.id === focusedId);
    if (idx < 0) idx = 0;
    const row = rows[idx];

    event.preventDefault();
    event.stopPropagation();

    switch (action) {
      case 'tree:next':
        focusRow(rows[Math.min(idx + 1, rows.length - 1)].obj.id);
        break;
      case 'tree:prev':
        focusRow(rows[Math.max(idx - 1, 0)].obj.id);
        break;
      case 'tree:first':
        focusRow(rows[0].obj.id);
        break;
      case 'tree:last':
        focusRow(rows[rows.length - 1].obj.id);
        break;
      case 'tree:expand':
        if (row.obj.isExpandable && row.obj.path) {
          if (!treeExpandedRows.has(row.obj.id)) {
            toggleTreeExpand(row.obj); // open (loads children if needed)
          } else {
            const next = rows[idx + 1];
            if (next && next.parentId === row.obj.id) focusRow(next.obj.id);
          }
        }
        break;
      case 'tree:collapse':
        if (row.obj.isExpandable && treeExpandedRows.has(row.obj.id)) {
          toggleTreeExpand(row.obj); // close
        } else if (row.parentId) {
          focusRow(row.parentId); // step out to parent
        }
        break;
      case 'tree:activate':
        if (row.obj.isExpandable && row.obj.path) {
          toggleTreeExpand(row.obj);
        } else {
          toggleInfoExpand(row.obj);
        }
        break;
      case 'tree:info':
        toggleInfoExpand(row.obj);
        break;
    }
  }

  // Toggle live process watching
  function toggleWatching() {
    if (isWatching) {
      send('process:unwatchAll', {});
      isWatching = false;
      watchedPids = new Set();
      processUpdates = new Map();
    } else {
      const pids = getProcessPids();
      if (pids.length > 0) {
        send('process:watch', { pids });
        isWatching = true;
        watchedPids = new Set(pids);
      }
    }
  }

  // Get live CPU value for a process
  function getLiveCpu(obj: ObjectData): string | null {
    if (!isProcessKind(obj.kind)) return null;
    const pid = obj.properties?.Id ?? obj.properties?.ProcessId;
    const pidNum = typeof pid === 'number' ? pid : parseInt(String(pid), 10);
    const update = processUpdates.get(pidNum);
    if (update) {
      return update.cpuPercent.toFixed(1);
    }
    return null;
  }

  function getLiveMemory(obj: ObjectData): string | null {
    if (!isProcessKind(obj.kind)) return null;
    const pid = obj.properties?.Id ?? obj.properties?.ProcessId;
    const pidNum = typeof pid === 'number' ? pid : parseInt(String(pid), 10);
    const update = processUpdates.get(pidNum);
    if (update) {
      return formatBytes(update.workingSet);
    }
    return null;
  }

  // Check if a value was recently updated (within last 2 seconds)
  function isRecentlyUpdated(obj: ObjectData): boolean {
    if (!isProcessKind(obj.kind)) return false;
    const pid = obj.properties?.Id ?? obj.properties?.ProcessId;
    const pidNum = typeof pid === 'number' ? pid : parseInt(String(pid), 10);
    const update = processUpdates.get(pidNum);
    if (update) {
      return Date.now() - update.lastUpdate < 2000;
    }
    return false;
  }

  function formatBytes(bytes: number): string {
    if (bytes < 1024) return `${bytes} B`;
    if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
    if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
    return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
  }
</script>

{#snippet objectRow(obj: ObjectData, depth: number)}
  {@const isTreeExpanded = treeExpandedRows.has(obj.id)}
  {@const isInfoExpanded = infoExpandedRows.has(obj.id)}
  {@const isLoading = loadingRows.has(obj.id)}
  {@const children = getChildren(obj)}
  {@const actions = getActions(obj)}
  {@const hasProperties = obj.properties && Object.keys(obj.properties).length > 0}
  {@const liveCpu = getLiveCpu(obj)}
  {@const liveMemory = getLiveMemory(obj)}
  {@const recentlyUpdated = isRecentlyUpdated(obj)}
  {@const rowTransfer = getRowTransfer(obj)}
  {@const isTransferPending = isFileKind(obj.kind) && rowTransfers.has(getPath(obj)) && rowTransfers.get(getPath(obj)) === 'pending'}

  <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
  <div
    class="row"
    class:expanded={isTreeExpanded || isInfoExpanded}
    class:nested={depth > 0}
    class:live-updated={recentlyUpdated}
    class:focused={focusedId === obj.id}
    role="treeitem"
    data-tree-row={obj.id}
    aria-level={depth + 1}
    aria-selected={focusedId === obj.id}
    aria-expanded={obj.isExpandable ? isTreeExpanded : undefined}
    tabindex={effectiveFocusId === obj.id ? 0 : -1}
    onfocus={() => { focusedId = obj.id; }}
  >
    <div class="cell icons" style="padding-left: {depth * 16}px">
      {#if obj.isExpandable}
        <button
          type="button"
          class="icon-btn tree-btn"
          class:loading={isLoading}
          onclick={() => toggleTreeExpand(obj)}
          title="Expand contents"
        >
          {#if isLoading}
            <span class="spinner">↻</span>
          {:else}
            <span class="expand-icon">{isTreeExpanded ? '▼' : '▶'}</span>
          {/if}
        </button>
      {:else}
        <span class="icon-placeholder"></span>
      {/if}
      <span class="kind-icon">{getKindIcon(obj.kind, obj)}</span>
      {#if hasProperties}
        <button
          type="button"
          class="icon-btn info-btn"
          class:active={isInfoExpanded}
          onclick={() => toggleInfoExpand(obj)}
          title="Show properties"
        >
          ⓘ
        </button>
      {/if}
    </div>
    {#each columns as col (col.name)}
      {#if (col.name === 'CPU' || col.name === 'CpuPercent') && liveCpu !== null}
        <div class="cell {getAlignClass(col.align)} live-value">{liveCpu}</div>
      {:else if col.name === 'MemoryResident' && liveMemory !== null}
        <div class="cell {getAlignClass(col.align)} live-value">{liveMemory}</div>
      {:else}
        <div class="cell {getAlignClass(col.align)}">{cellValue(obj, col)}</div>
      {/if}
    {/each}
    <div class="cell actions-cell">
      {#each actions as action}
        <button
          type="button"
          class="action-btn"
          onclick={() => dispatchAction(action, obj)}
          title={action.title}
        >
          {action.icon}
        </button>
      {/each}
    </div>
  </div>

  {#if isTransferPending}
    <div class="transfer-row-progress">
      <span class="transfer-row-spinner">&#x21BB;</span>
      <span class="transfer-row-label">Starting download...</span>
    </div>
  {:else if rowTransfer && rowTransfer.status === 'active'}
    {@const percent = rowTransfer.totalBytes > 0 ? Math.round((rowTransfer.bytesTransferred / rowTransfer.totalBytes) * 100) : 0}
    {@const speed = calculateSpeed(rowTransfer.speedSamples)}
    <div class="transfer-row-progress">
      <div class="transfer-row-bar">
        <div class="transfer-row-fill" style="width: {percent}%"></div>
      </div>
      <span class="transfer-row-stats">
        {transferFormatBytes(rowTransfer.bytesTransferred)} / {transferFormatBytes(rowTransfer.totalBytes)}
        {#if speed > 0} &middot; {formatSpeed(speed)}{/if}
      </span>
    </div>
  {:else if rowTransfer && rowTransfer.status === 'complete'}
    <div class="transfer-row-progress transfer-row-done">
      <span class="transfer-row-check">&#x2713;</span>
      <span class="transfer-row-label">Downloaded</span>
    </div>
  {:else if rowTransfer && rowTransfer.status === 'error'}
    <div class="transfer-row-progress transfer-row-error">
      <span class="transfer-row-x">&#x2717;</span>
      <span class="transfer-row-label">{rowTransfer.error ?? 'Download failed'}</span>
    </div>
  {/if}

  {#if isInfoExpanded && hasProperties}
    <div class="info-panel" style="margin-left: {depth * 16 + 32}px">
      <div class="info-header">
        <span class="info-type">{obj.typeName}</span>
      </div>
      {#if actions.length > 0}
        <div class="info-actions">
          {#each actions as action}
            <button
              type="button"
              class="info-action-btn"
              onclick={() => dispatchAction(action, obj)}
              title={action.title}
            >
              <span class="info-action-icon">{action.icon}</span>
              <span class="info-action-label">{action.label}</span>
            </button>
          {/each}
        </div>
      {/if}
      <div class="info-properties">
        {#each Object.entries(obj.properties ?? {}) as [key, value]}
          <div class="property-row">
            <span class="property-key">{key}</span>
            <span class="property-value">{formatValue(value)}</span>
          </div>
        {/each}
      </div>
    </div>
  {/if}

  {#if isTreeExpanded && children.length > 0}
    {#each children as child (child.id)}
      {@render objectRow(child, depth + 1)}
    {/each}
  {/if}
{/snippet}

{#if hasColumns}
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div
    class="object-table-wrapper"
    class:drop-target={isFileListing}
    ondragenter={onDropEnter}
    ondragover={onDropOver}
    ondragleave={onDropLeave}
    ondrop={onDrop}
  >
    {#if showDropZone}
      <DropZone label={dropLabel} />
    {/if}
    {#if hasProcesses}
      <div class="live-controls">
        <button
          type="button"
          class="live-toggle"
          class:active={isWatching}
          onclick={toggleWatching}
          title={isWatching ? 'Stop live updates' : 'Start live updates'}
        >
          <span class="live-dot" class:pulsing={isWatching}></span>
          {isWatching ? 'Live' : 'Fixed'}
        </button>
        {#if isWatching}
          <span class="watching-count">{watchedPids.size} processes</span>
        {/if}
      </div>
    {/if}
    <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
    <div
      class="object-grid"
      style="--cols: {columns.length + 2}"
      bind:this={gridEl}
      role="tree"
      aria-label="Object navigator"
      tabindex="-1"
      onkeydown={handleTreeKeydown}
    >
      <!-- Header -->
      <div class="row header">
        <div class="cell icons"></div>
        {#each columns as col}
          <div class="cell {getAlignClass(col.align)}" style={col.width ? `width: ${col.width}ch` : ''}>
            {col.label}
          </div>
        {/each}
        <div class="cell actions-cell"></div>
      </div>

      <!-- Data rows -->
      {#each objects as obj (obj.id)}
        {@render objectRow(obj, 0)}
      {/each}
    </div>
  </div>
{:else}
  {#each objects as obj (obj.id)}
    {@const actions = getActions(obj)}
    {@const isInfoExpanded = infoExpandedRows.has(obj.id)}
    {@const hasProperties = obj.properties && Object.keys(obj.properties).length > 0}
    <div class="fallback-row">
      <span class="kind-icon">{getKindIcon(obj.kind, obj)}</span>
      {#if hasProperties}
        <button
          type="button"
          class="icon-btn info-btn"
          class:active={isInfoExpanded}
          onclick={() => toggleInfoExpand(obj)}
          title="Show properties"
        >
          ⓘ
        </button>
      {/if}
      <span class="fallback-name">{obj.displayName}</span>
      <span class="fallback-actions">
        {#each actions as action}
          <button
            type="button"
            class="action-btn"
            onclick={() => dispatchAction(action, obj)}
            title={action.title}
          >
            {action.icon}
          </button>
        {/each}
      </span>
    </div>
    {#if isInfoExpanded && hasProperties}
      <div class="info-panel" style="margin-left: 32px">
        <div class="info-header">
          <span class="info-type">{obj.typeName}</span>
        </div>
        {#if actions.length > 0}
          <div class="info-actions">
            {#each actions as action}
              <button
                type="button"
                class="info-action-btn"
                onclick={() => dispatchAction(action, obj)}
                title={action.title}
              >
                <span class="info-action-icon">{action.icon}</span>
                <span class="info-action-label">{action.label}</span>
              </button>
            {/each}
          </div>
        {/if}
        <div class="info-properties">
          {#each Object.entries(obj.properties ?? {}) as [key, value]}
            <div class="property-row">
              <span class="property-key">{key}</span>
              <span class="property-value">{formatValue(value)}</span>
            </div>
          {/each}
        </div>
      </div>
    {/if}
  {/each}
{/if}

<style>
  .object-table-wrapper {
    display: flex;
    flex-direction: column;
  }

  /* The drop overlay positions against the listing, not the whole terminal. */
  .object-table-wrapper.drop-target {
    position: relative;
  }

  .live-controls {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-xs) var(--spacing-sm);
    background: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
  }

  .live-toggle {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    padding: 4px 10px;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.15s;
  }

  .live-toggle:hover {
    background: var(--bg-hover);
    color: var(--fg-primary);
  }

  .live-toggle.active {
    background: color-mix(in srgb, var(--accent-green) 15%, var(--bg-secondary));
    border-color: var(--accent-green);
    color: var(--accent-green);
  }

  .live-dot {
    width: 8px;
    height: 8px;
    border-radius: 50%;
    background: var(--fg-muted);
    transition: background-color 0.15s;
  }

  .live-toggle.active .live-dot {
    background: var(--accent-green);
  }

  .live-dot.pulsing {
    animation: pulse-dot 1.5s ease-in-out infinite;
  }

  @keyframes pulse-dot {
    0%, 100% { opacity: 1; transform: scale(1); }
    50% { opacity: 0.6; transform: scale(0.85); }
  }

  .watching-count {
    font-size: 0.8em;
    color: var(--fg-muted);
  }

  .object-grid {
    display: grid;
    grid-template-columns: auto repeat(calc(var(--cols) - 2), minmax(0, 1fr)) auto;
    margin: var(--spacing-xs) 0;
    font-size: var(--font-size);
    font-family: var(--font-mono);
  }

  .row {
    display: grid;
    grid-template-columns: subgrid;
    grid-column: 1 / -1;
    transition: background-color 0.1s;
  }

  .row:hover:not(.header) {
    background-color: var(--bg-hover);
  }

  .row.header {
    position: sticky;
    top: 0;
    background-color: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
    color: var(--fg-secondary);
    font-weight: 500;
  }

  .row.expanded {
    background-color: var(--bg-secondary);
  }

  .row:focus {
    outline: none;
  }

  .row.focused {
    background-color: color-mix(in srgb, var(--accent-blue) 18%, var(--bg-secondary));
    box-shadow: inset 2px 0 0 var(--accent-blue);
  }

  .row.nested {
    background-color: color-mix(in srgb, var(--bg-secondary) 50%, transparent);
  }

  .row.live-updated {
    animation: flash-update 0.5s ease-out;
  }

  @keyframes flash-update {
    0% { background-color: color-mix(in srgb, var(--accent-green) 20%, transparent); }
    100% { background-color: transparent; }
  }

  .live-value {
    color: var(--accent-green);
    font-weight: 500;
  }

  .cell {
    padding: var(--spacing-xs) var(--spacing-sm);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .cell.icons {
    display: flex;
    align-items: center;
    gap: 2px;
    padding-right: 4px;
  }

  .cell.actions-cell {
    display: flex;
    align-items: center;
    justify-content: flex-end;
    gap: 2px;
    opacity: 0;
    transition: opacity 0.15s;
  }

  .row:hover .actions-cell {
    opacity: 1;
  }

  .icon-btn {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 1.2em;
    height: 1.2em;
    padding: 0;
    background: transparent;
    border: none;
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.8em;
    cursor: pointer;
    transition: color 0.1s;
  }

  .icon-btn:hover {
    color: var(--fg-primary);
  }

  .tree-btn .expand-icon {
    font-size: 0.7em;
  }

  .tree-btn.loading .spinner {
    animation: spin 0.8s linear infinite;
  }

  @keyframes spin {
    from { transform: rotate(0deg); }
    to { transform: rotate(360deg); }
  }

  .icon-placeholder {
    width: 1.2em;
    display: inline-block;
  }

  .kind-icon {
    font-size: 0.9em;
  }

  .action-btn {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    padding: 2px 6px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.8em;
    cursor: pointer;
    transition: all 0.1s;
  }

  .action-btn:hover {
    background-color: var(--bg-hover);
    border-color: var(--accent-blue);
    color: var(--fg-primary);
  }

  .info-btn {
    font-size: 0.85em;
    opacity: 0.6;
    transition: opacity 0.1s;
  }

  .info-btn:hover,
  .info-btn.active {
    opacity: 1;
    color: var(--accent-blue);
  }

  .info-panel {
    grid-column: 1 / -1;
    background-color: var(--bg-secondary);
    border-left: 2px solid var(--accent-blue);
    padding: var(--spacing-sm);
    margin: var(--spacing-xs) 0;
  }

  .info-header {
    margin-bottom: var(--spacing-xs);
    padding-bottom: var(--spacing-xs);
    border-bottom: 1px solid var(--border-color);
  }

  .info-type {
    font-size: 0.85em;
    color: var(--fg-secondary);
    font-style: italic;
  }

  .info-actions {
    display: flex;
    flex-wrap: wrap;
    gap: var(--spacing-xs);
    margin-bottom: var(--spacing-sm);
    padding-bottom: var(--spacing-sm);
    border-bottom: 1px solid var(--border-color);
  }

  .info-action-btn {
    display: inline-flex;
    align-items: center;
    gap: var(--spacing-xs);
    padding: var(--spacing-xs) var(--spacing-sm);
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-primary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.15s;
  }

  .info-action-btn:hover {
    background: var(--bg-hover);
    border-color: var(--accent-blue);
  }

  .info-action-icon {
    font-size: 1em;
  }

  .info-action-label {
    color: var(--fg-secondary);
  }

  .info-action-btn:hover .info-action-label {
    color: var(--fg-primary);
  }

  .info-properties {
    display: grid;
    grid-template-columns: auto 1fr;
    gap: 2px var(--spacing-md);
    font-size: 0.9em;
  }

  .property-row {
    display: contents;
  }

  .property-key {
    color: var(--accent-cyan);
    white-space: nowrap;
  }

  .property-value {
    color: var(--fg-primary);
    word-break: break-word;
  }

  .align-right {
    text-align: right;
  }

  .align-center {
    text-align: center;
  }

  .fallback-row {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-xs) 0;
  }

  .fallback-row:hover {
    background-color: var(--bg-hover);
  }

  .fallback-name {
    flex: 1;
  }

  .fallback-actions {
    display: flex;
    gap: 2px;
    opacity: 0;
    transition: opacity 0.15s;
  }

  .fallback-row:hover .fallback-actions {
    opacity: 1;
  }

  .transfer-row-progress {
    grid-column: 1 / -1;
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 2px var(--spacing-sm) 4px calc(var(--spacing-sm) + 32px);
    font-size: 0.8em;
    color: var(--fg-muted);
    font-family: var(--font-mono);
  }

  .transfer-row-bar {
    flex: 1;
    max-width: 200px;
    height: 4px;
    background-color: var(--bg-tertiary);
    border-radius: 2px;
    overflow: hidden;
  }

  .transfer-row-fill {
    height: 100%;
    background-color: var(--accent);
    border-radius: 2px;
    transition: width 0.3s ease;
  }

  .transfer-row-stats {
    white-space: nowrap;
  }

  .transfer-row-spinner {
    animation: spin 0.8s linear infinite;
    display: inline-block;
  }

  .transfer-row-done {
    color: var(--intent-success);
  }

  .transfer-row-check {
    font-weight: 700;
  }

  .transfer-row-error {
    color: var(--intent-error);
  }

  .transfer-row-x {
    font-weight: 700;
  }

  .transfer-row-label {
    white-space: nowrap;
  }
</style>
