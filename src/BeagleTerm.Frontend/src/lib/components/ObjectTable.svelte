<script lang="ts">
  import { flushSync, onMount } from 'svelte';
  import type { ObjectData, ObjectActionDef, ChildrenResultPayload, ColumnDef } from '$lib/types';
  import { send, on } from '$lib/stores/messages';
  import { tryRequest } from '$lib/stores/rpc';
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { transferStore, formatBytes, calculateSpeed, formatSpeed } from '$lib/stores/transfer.svelte';
  import type { TransferEntry } from '$lib/stores/transfer.svelte';
  import { isTransferEligible } from '$lib/utils/source';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { getDropEligibilityError, validateDropFiles, getDropZoneLabel } from '$lib/utils/drop-upload';
  import { pickLocalPaths, type PickKind } from '$lib/utils/pick-local-paths';
  import { parentDirectory } from '$lib/utils/host-path';
  import { buildActionCommand, findSessionProcess, processIdOf, resolveActionValue } from '$lib/utils/object-actions';
  import DropZone from './DropZone.svelte';

  const overlayManager = getOverlayManager();

  interface Props {
    objects: ObjectData[];
    /** Session-manager id of the process that produced these objects. Everything a row can
     *  do — expand, run a command, download, open, watch — MUST happen on the producing
     *  session, so a WSL/SSH listing acts on its own host and not on whichever session is in
     *  front by the time the user clicks. Falls back to the active foreground process only
     *  for callers that don't (yet) thread it. */
    sessionManagerId?: string;
  }

  let { objects, sessionManagerId }: Props = $props();

  /** The session these rows belong to: the one that produced them, when the caller said. */
  function producingSessionManagerId(): string | undefined {
    return sessionManagerId ?? desktopStore.activeForegroundProcess?.sessionManagerId;
  }

  /**
   * The process to act through for a row action, or null when the session that produced the
   * listing is no longer held by any process. Null is final: the action is refused, never
   * rerouted to the foreground session — that is how an old listing came to download from
   * another host and run Stop-Process there.
   */
  function producingProcess(): { desktopId: string; processId: string } | null {
    if (!sessionManagerId) return desktopStore.captureExecutionTarget();
    return findSessionProcess(desktopStore.desktops, desktopStore.activeDesktopId, sessionManagerId);
  }

  const SESSION_GONE = 'The session that produced this listing is no longer connected.';

  // Track expanded states
  let treeExpandedRows = $state<Set<string>>(new Set());
  let infoExpandedRows = $state<Set<string>>(new Set());
  let loadingRows = $state<Set<string>>(new Set());
  let childrenCache = $state<Map<string, ObjectData[]>>(new Map());

  // Keyboard tree navigation (roving tabindex over the flattened visible rows).
  let focusedId = $state<string | null>(null);
  // @ts-ignore bound via bind:this in template
  let gridEl = $state<HTMLDivElement>(undefined!);

  // Live process updates. The watch is THIS table's: its id is on every message, so two tables
  // watching at once neither read each other's numbers nor end each other's watch.
  const watchId = crypto.randomUUID();
  let processUpdates = $state<Map<number, ProcessUpdateData>>(new Map());
  // One poll's `process:updated` messages, applied together (see the handler). Plain: not rendered.
  const pendingProcessUpdates = new Map<number, ProcessUpdateData>();
  let processUpdateTimer: ReturnType<typeof setTimeout> | null = null;
  const PROCESS_UPDATE_BATCH_MS = 50;
  let watchedPids = $state<Set<number>>(new Set());
  let isWatching = $state(false);
  let watchError = $state<string | null>(null);
  // Plain, not $state: read in the unmount teardown, where signals show pre-batch values.
  let watchRequested = false;

  interface ProcessUpdateData {
    /** Null when the host will not disclose the process's CPU time. */
    cpuPercent: number | null;
    workingSet: number;
    threadCount: number;
    handleCount: number;
    lastUpdate: number;
  }

  // Track active transfers per file path for inline progress
  let rowTransfers = $state<Map<string, string>>(new Map()); // path -> transferId

  // Download is offered when the session the rows came from is remote.
  const isRemoteSession = $derived(() => isTransferEligible(producingSessionManagerId()));

  function isFileKind(kind: string): boolean {
    return kind === 'fileInfo' || kind === 'directoryInfo' || kind === 'fileEntry';
  }

  function requestDownload(obj: ObjectData) {
    const path = getPath(obj);
    if (!path) return;
    const smId = producingSessionManagerId();
    if (!smId) return;
    // Track transfer for this path -- the transferStore will be updated
    // when transfer:started fires with the transferId from the backend
    rowTransfers = new Map(rowTransfers).set(path, 'pending');
    // Followed to its end: a download refused before it starts has no transfer:started to
    // resolve the pending row, which then showed "pending" forever.
    // Bound to its transfer by the request's own reply (onStarted), not by matching a filename on a
    // broadcast: the matcher read `filename` where the backend sends `fileName`, never matched, and
    // the row sat on "Starting download..." for good — even after the download had finished.
    void transferStore.run('transfer:download', { path, sessionManagerId: smId }, {
      onStarted: (transferId) => {
        if (rowTransfers.get(path) === 'pending') rowTransfers = new Map(rowTransfers).set(path, transferId);
      }
    }).then((outcome) => {
      if (outcome.ok || rowTransfers.get(path) !== 'pending') return;
      const next = new Map(rowTransfers);
      // With an id the row shows the store's failed entry (reason + what to retry).
      if (outcome.transferId && transferStore.get(outcome.transferId)) next.set(path, outcome.transferId);
      else next.delete(path);
      rowTransfers = next;
    });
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
      .map(processIdOf)
      .filter((pid): pid is number => pid !== null);
  }

  function refuseAction(action: ObjectActionDef, reason: string) {
    desktopStore.addSystemError(`(${action.label})`, reason);
  }

  /**
   * Dispatch a data-driven action from the backend.
   */
  function dispatchAction(action: ObjectActionDef, obj: ObjectData) {
    if (action.actionType === 'execute') {
      // The command is built from fixed text plus quoted literals (never row text spliced into
      // a template), and runs on the session that produced the row. Raw PowerShell, not bash
      // mode: the quoting above is PowerShell's.
      const built = buildActionCommand(action, obj);
      if (!built.ok) return refuseAction(action, built.reason);
      const target = producingProcess();
      if (!target) return refuseAction(action, SESSION_GONE);
      desktopStore.executeOn(target, built.command, false);
      return;
    }

    const resolved = resolveActionValue(action.value, obj);
    switch (action.actionType) {
      case 'copy':
        if (resolved) navigator.clipboard.writeText(resolved);
        break;
      case 'edit':
      case 'view':
        // Opens the overlay directly, owned by the process whose session listed the file. Edit
        // used to send `file:edit`, which no handler has ever registered, and View was sent to
        // the session as the text `/view "<path>"`, which only the prompt understands — both
        // silently did nothing. Routed through the overlay manager so they land in the same
        // state `/edit` and `/view` use.
        if (resolved) {
          const overlay = overlayManager.activeOverlay;
          const target = producingProcess();
          if (!target) return refuseAction(action, SESSION_GONE);
          if (!overlay) return;
          if (action.actionType === 'edit') overlayManager.openEditor(overlay, resolved, { ownerProcessId: target.processId });
          else overlayManager.openViewer(overlay, resolved, { ownerProcessId: target.processId });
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
    const parent = parentDirectory(objects[0] ? getPath(objects[0]) : '');
    return parent || (sessionManagerStore.getCwd(producingSessionManagerId()) ?? '');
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

    startUpload(
      result.files.map((f) => f.path),
      result.files.map((f) => f.name + (f.isDirectory ? '/' : '')),
      smId
    );
  }

  /**
   * Sends local paths to the directory this listing shows, and says how it ended under the heading
   * that started it. Shared by the drop and the Upload buttons: they differ only in how the paths
   * were chosen.
   */
  function startUpload(localPaths: string[], names: string[], smId: string | undefined) {
    const target = listedDirectory;
    // Captured at the start: a refusal arrives later and belongs in this tab, not the one in front.
    const origin = desktopStore.captureExecutionTarget() ?? undefined;
    void transferStore.run('transfer:uploadTree', {
      localPaths,
      targetDir: target,
      sessionManagerId: smId
    }).then((outcome) => {
      // Said under the same heading as the "Uploading…" line below; a refused upload used to
      // leave that line as the last word.
      if (outcome.ok) return;
      if (outcome.error === 'Cancelled') desktopStore.addSystemInfo('(file drop)', `Upload to ${target} cancelled`, origin);
      else desktopStore.addSystemError('(file drop)', `Upload to ${target} failed: ${outcome.error}`, origin);
    });
    desktopStore.addSystemInfo(
      '(file drop)',
      `Uploading ${localPaths.length} item${localPaths.length > 1 ? 's' : ''} to ${target}: ${names.join(', ')}`
    );
  }

  /** The Upload buttons: the native picker instead of a drop. */
  async function pickAndUpload(kind: PickKind) {
    const smId = sessionManagerId ?? desktopStore.activeForegroundProcess?.sessionManagerId;
    const eligibilityError = getDropEligibilityError(smId);
    if (eligibilityError) {
      desktopStore.addSystemInfo('(file drop)', eligibilityError);
      return;
    }
    if (!listedDirectory) {
      desktopStore.addSystemInfo('(file drop)', 'Could not tell which directory this listing shows');
      return;
    }
    const picked = await pickLocalPaths(kind);
    if (!picked.ok) {
      desktopStore.addSystemError('(file drop)', picked.error);
      return;
    }
    if (picked.paths.length === 0) return;
    startUpload(picked.paths, picked.paths.map((p) => p.split(/[\\/]/).pop() || p), smId);
  }

  const columns = $derived(objects[0]?.columns ?? []);
  const hasColumns = $derived(columns.length > 0);

  onMount(() => {
    const unsubs: (() => void)[] = [];
    // transfer:complete schedules a delayed cleanup of the row-transfer map (see below); track
    // the timer ids so unmount clears them instead of a stray write hitting a torn-down component.
    const cleanupTimers = new Set<ReturnType<typeof setTimeout>>();

    // Track transfer:started to correlate file paths with transfer IDs
    unsubs.push(on<{ transferId: string; filename?: string; fileName?: string }>('transfer:started', (payload) => {
      // Fallback for a start this table did not request itself (its own requests bind through
      // run's onStarted). Both spellings: the backend sends `fileName`.
      const name = payload.filename ?? payload.fileName;
      if (!name) return;
      for (const [path, status] of rowTransfers.entries()) {
        if (status === 'pending' && path.endsWith(name)) {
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

    // Process metrics for THIS table's watch. Anything without our watchId is another table's,
    // or a PTY's `process:exited` (same message name, keyed by processId) — not ours.
    unsubs.push(on<{
      watchId?: string;
      pid: number;
      processName: string;
      cpuPercent: number | null;
      workingSet: number;
      threadCount: number;
      handleCount: number;
    }>('process:updated', (payload) => {
      if (payload.watchId !== watchId) return;
      // The host sends one message per watched pid per poll. Copying the whole map and flushing
      // the table for each was O(n) per message — O(n²) work every second for a listing of n
      // processes, for as long as Live was on. One poll's updates are applied together.
      pendingProcessUpdates.set(payload.pid, {
        cpuPercent: payload.cpuPercent,
        workingSet: payload.workingSet,
        threadCount: payload.threadCount,
        handleCount: payload.handleCount,
        lastUpdate: Date.now()
      });
      if (processUpdateTimer !== null) return;
      processUpdateTimer = setTimeout(() => {
        if (processUpdateTimer !== null) cleanupTimers.delete(processUpdateTimer);
        processUpdateTimer = null;
        if (pendingProcessUpdates.size === 0) return;
        const next = new Map(processUpdates);
        for (const [pid, update] of pendingProcessUpdates) next.set(pid, update);
        pendingProcessUpdates.clear();
        processUpdates = next;
        flushSync();
      }, PROCESS_UPDATE_BATCH_MS);
      cleanupTimers.add(processUpdateTimer);
    }));

    unsubs.push(on<{ watchId?: string; pid: number }>('process:exited', (payload) => {
      if (payload.watchId !== watchId) return;
      pendingProcessUpdates.delete(payload.pid);
      processUpdates = new Map([...processUpdates].filter(([pid]) => pid !== payload.pid));
      watchedPids = new Set([...watchedPids].filter(p => p !== payload.pid));
      if (watchedPids.size === 0) isWatching = false; // the backend ends a watch with nothing left
      flushSync();
    }));

    // The host stopped answering, or cannot sample at all: say so instead of a frozen "Live".
    unsubs.push(on<{ watchId?: string; error: string }>('process:watchError', (payload) => {
      if (payload.watchId !== watchId) return;
      stopWatchingLocally();
      watchError = payload.error;
      flushSync();
    }));

    return () => {
      unsubs.forEach(u => u());
      cleanupTimers.forEach(id => clearTimeout(id));
      cleanupTimers.clear();
      processUpdateTimer = null;
      pendingProcessUpdates.clear();
      // End this table's watch — and only this table's.
      if (watchRequested) send('process:unwatch', { watchId });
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
      // On the row, not the console: an expand that failed used to look like an empty folder.
      // Collapsed again, so the next click on the arrow is the retry.
      childErrors = new Map(childErrors).set(obj.id, outcome.error.message);
      treeExpandedRows = new Set([...treeExpandedRows].filter(r => r !== obj.id));
      flushSync();
      return;
    }
    if (childErrors.has(obj.id)) {
      const next = new Map(childErrors);
      next.delete(obj.id);
      childErrors = next;
    }
    childrenCache = new Map(childrenCache).set(outcome.value.path, outcome.value.children);
  }

  /** The last failed `sm:children` per row, shown under it until an expand succeeds. */
  let childErrors = $state<Map<string, string>>(new Map());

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

  function stopWatchingLocally() {
    watchRequested = false;
    isWatching = false;
    watchedPids = new Set();
    processUpdates = new Map();
  }

  // Toggle live process watching
  function toggleWatching() {
    watchError = null;
    if (isWatching) {
      send('process:unwatch', { watchId });
      stopWatchingLocally();
    } else {
      const pids = getProcessPids();
      if (pids.length > 0) {
        // Sampled on the host that listed these pids: the same number names a different
        // process — or none — on any other machine, this one included.
        send('process:watch', { watchId, pids, sessionManagerId: producingSessionManagerId() });
        watchRequested = true;
        isWatching = true;
        watchedPids = new Set(pids);
      }
    }
  }

  function liveUpdate(obj: ObjectData): ProcessUpdateData | undefined {
    if (!isProcessKind(obj.kind)) return undefined;
    const pid = processIdOf(obj);
    return pid === null ? undefined : processUpdates.get(pid);
  }

  // Get live CPU value for a process
  function getLiveCpu(obj: ObjectData): string | null {
    const cpu = liveUpdate(obj)?.cpuPercent;
    return cpu == null ? null : cpu.toFixed(1);
  }

  function getLiveMemory(obj: ObjectData): string | null {
    const update = liveUpdate(obj);
    return update ? formatBytes(update.workingSet) : null;
  }

  // Check if a value was recently updated (within last 2 seconds)
  function isRecentlyUpdated(obj: ObjectData): boolean {
    const update = liveUpdate(obj);
    return update ? Date.now() - update.lastUpdate < 2000 : false;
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
    onblur={(e) => {
      // Focus leaving the tree (the next command, Ctrl+/, a click elsewhere) drops the
      // highlight; moving between rows or into a row's own buttons and inputs keeps it.
      // This used to happen only as a side effect of every process update re-copying
      // `objects`, which reset focusedId in every table on the page.
      const next = e.relatedTarget as Node | null;
      if (!next || !gridEl?.contains(next)) focusedId = null;
    }}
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
        {formatBytes(rowTransfer.bytesTransferred)} / {formatBytes(rowTransfer.totalBytes)}
        {#if speed > 0} &middot; {formatSpeed(speed)}{/if}
      </span>
      <!-- A download whose host stops answering must not hold the row for good: Cancel ends it
           here at once (transferStore.cancel), whatever the host does with the request. -->
      <button
        type="button"
        class="transfer-row-cancel"
        data-testid="transfer-row-cancel"
        title="Cancel download"
        onclick={(e) => { e.stopPropagation(); transferStore.cancel(rowTransfer.transferId); }}
      >&#x2715;</button>
    </div>
  {:else if rowTransfer && rowTransfer.status === 'cancelled'}
    <div class="transfer-row-progress transfer-row-error">
      <span class="transfer-row-x">&#x25A0;</span>
      <span class="transfer-row-label">Download cancelled</span>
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

  {#if childErrors.has(obj.id) && !isLoading}
    <div class="children-error" role="alert" data-testid="children-error" style="margin-left: {depth * 16 + 32}px">
      Could not list contents: {childErrors.get(obj.id)}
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
    {#if isFileListing && isRemoteSession()}
      <div class="transfer-actions">
        <button type="button" class="transfer-action" onclick={() => pickAndUpload('files')}
          title="Upload files from this computer to the directory shown">⬆ Upload files</button>
        <button type="button" class="transfer-action" onclick={() => pickAndUpload('folders')}
          title="Upload folders from this computer to the directory shown">⬆ Upload folder</button>
      </div>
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
        {:else if watchError}
          <span class="watching-count watch-error" role="status">Live updates stopped: {watchError}</span>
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
  .transfer-actions {
    display: flex;
    gap: 6px;
    padding: 4px 6px;
  }
  .transfer-action {
    background: transparent;
    color: var(--text-secondary, inherit);
    border: 1px solid var(--border-color, rgba(128, 128, 128, 0.35));
    border-radius: 4px;
    padding: 2px 8px;
    font-size: 0.8em;
    cursor: pointer;
  }
  .transfer-action:hover {
    background: var(--bg-hover, rgba(128, 128, 128, 0.15));
  }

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

  .watch-error {
    color: var(--intent-error);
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

  .children-error {
    grid-column: 1 / -1;
    color: var(--intent-error);
    font-size: 0.85em;
    padding: 2px var(--spacing-sm);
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

  .transfer-row-cancel {
    background: none;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-muted);
    cursor: pointer;
    font-size: 0.85em;
    line-height: 1;
    padding: 1px 5px;
  }

  .transfer-row-cancel:hover {
    color: var(--intent-error);
    border-color: var(--intent-error);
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
