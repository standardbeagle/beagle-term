<script lang="ts">
  /**
   * The Sessions lens's "Open desktops" tree (spec v11 §4.1, §5.1, §5.3): one level-1 row per
   * open desktop, and under an expanded one its children — processes, terminals and turns, agent
   * chats, tasks — as level-2 rows, from the rail graph.
   *
   * Owns the rail's keys for this tree (the `rail` context): one roving tab stop, arrows, expand
   * and collapse, open-and-go / open-and-stay, and Rule 1 — a destructive key acts on the focused
   * row's own type or does nothing, never on "the active desktop". App.svelte's capture listener
   * yields to this handler (`routeRailKey`). Expansion and the focused row live in `railStore`, not
   * the DOM, so they survive a collapse of the rail and a lens switch (no-dom-state).
   *
   * Keeps every contract the E2E suite reads (§9.1): the tree element is still `.tab-bar`, and
   * only desktop rows are `.tab` — `.tab-bar .tab` counts desktops.
   */
  import { flushSync, tick, untrack } from 'svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { environmentStore } from '$lib/stores/environment.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { endingOf } from '$lib/stores/desktop-shared';
  import { sessionStore } from '$lib/stores/session.svelte';
  import { attentionStore } from '$lib/stores/attention.svelte';
  import { openDesktop, openNode } from '$lib/utils/rail-open';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { keybindingsStore, type RailAction } from '$lib/stores/keybindings.svelte';
  import { desktopRowKey, hostNoteRowKey, moreRowKey, railClock, railGraph, railStore } from '$lib/stores/rail.svelte';
  import { uriHost } from '$lib/utils/source';
  import { collapseHome, isCaseInsensitivePlatform } from '$lib/utils/path-display';
  import { desktopConnectionIndicator } from '$lib/utils/desktop-aggregate';
  import { visibleChildren, type RailNode } from '$lib/utils/rail-nodes';
  import { RAIL_KEYS_ATTR, isTextEntry, recoverFocus } from '$lib/utils/rail-keys';
  import type { Desktop } from '$lib/types/desktop';
  import DesktopRow, { type DesktopRowHost } from './DesktopRow.svelte';
  import NodeRow from './NodeRow.svelte';
  import HostNoteRow from './HostNoteRow.svelte';
  import {
    hostLabelOf,
    hostNote,
    hostReconnect,
    performHostAct,
    type HostActName,
    type HostNote
  } from '$lib/utils/connection-summary';
  import { hostDesktopsStore } from '$lib/stores/host-desktops.svelte';
  import type { ContextMenuItem } from '../ContextMenu.svelte';
  import { dockStore } from '$lib/stores/dock.svelte';
  import { clearActionFor } from '$lib/stores/process-clear';
  import { buildProcessMenu } from '$lib/utils/process-menu';

  interface Props {
    collapsed: boolean;
    renamingDesktopId: string | null;
    onRenameRequest: (desktopId: string | null) => void;
    onDesktopMenu: (e: MouseEvent, desktopId: string) => void;
    /** Put focus on the work surface of the desktop just opened (Rule 3). */
    onFocusWork?: () => void;
    /** Esc: back to where the user came from. */
    onLeave?: () => void;
    /** Opens a menu of plain items at a point (a host note's acts). */
    onMenu?: (x: number, y: number, items: ContextMenuItem[]) => void;
    /** Opens the connection doctor for a host URI (a host note's Diagnose…). */
    onDiagnose?: (uri: string) => void;
    /** `/`: open the filter (§5.2). */
    onFilter?: () => void;
  }

  let { collapsed, renamingDesktopId, onRenameRequest, onDesktopMenu, onFocusWork, onLeave, onMenu, onDiagnose, onFilter }: Props = $props();
  const hostActs = hostReconnect();

  const graph = railGraph();
  // Absent only where the tree is mounted without the app (component tests): chats then cannot be opened.
  let overlayManager: ReturnType<typeof getOverlayManager> | undefined;
  try {
    overlayManager = getOverlayManager();
  } catch {
    overlayManager = undefined;
  }

  let treeEl: HTMLDivElement | undefined = $state();

  type NoteRow = { key: string; hostKey: string; note: HostNote };

  type Row =
    | { kind: 'desktop'; key: string; desktopId: string }
    | { kind: 'host'; key: string; desktopId: string; hostKey: string; note: HostNote }
    | { kind: 'node'; key: string; desktopId: string; node: RailNode }
    | { kind: 'more'; key: string; desktopId: string; hidden: number };

  /**
   * A desktop's host notes (§4.2): one per remote host it runs on that is not connected, or whose
   * reconnect is in flight or just concluded. First among its children: the host being down is
   * what every row under it is about.
   */
  function notesOf(desktopId: string): NoteRow[] {
    const out: NoteRow[] = [];
    for (const h of graph.hostsOf(desktopId)) {
      const note = hostNote(hostLabelOf(h.key, h.label), graph.hostCell(h.key), hostActs.view(h.key));
      if (note) out.push({ key: hostNoteRowKey(desktopId, h.key), hostKey: h.key, note });
    }
    return out;
  }

  /** What each desktop shows under it right now: nothing unless expanded on a wide rail. */
  const children = $derived.by(() => {
    const out = new Map<string, { notes: NoteRow[]; shown: RailNode[]; hidden: number }>();
    if (collapsed) return out;
    for (const d of desktopStore.desktops) {
      if (!railStore.isExpanded(d.id)) continue;
      const nodes = graph.nodesOf(d.id);
      const page = railStore.isShowingAll(d.id) ? { shown: nodes, hidden: 0 } : visibleChildren(nodes);
      out.set(d.id, { notes: notesOf(d.id), ...page });
    }
    return out;
  });

  /** Every row in screen order: what the arrows walk and what the tab stop picks from. */
  const rows = $derived.by<Row[]>(() => {
    const out: Row[] = [];
    for (const d of desktopStore.desktops) {
      out.push({ kind: 'desktop', key: desktopRowKey(d.id), desktopId: d.id });
      const c = children.get(d.id);
      if (!c) continue;
      for (const n of c.notes) out.push({ kind: 'host', key: n.key, desktopId: d.id, hostKey: n.hostKey, note: n.note });
      for (const node of c.shown) out.push({ kind: 'node', key: node.key, desktopId: d.id, node });
      if (c.hidden > 0) out.push({ kind: 'more', key: moreRowKey(d.id), desktopId: d.id, hidden: c.hidden });
    }
    return out;
  });

  /** The one row with tabindex=0: the last focused, else the active desktop, else the first. */
  const tabStop = $derived.by(() => {
    const focused = railStore.focusedKey;
    if (focused && rows.some((r) => r.key === focused)) return focused;
    const active = desktopStore.activeDesktopId;
    return active ? desktopRowKey(active) : rows[0]?.key ?? null;
  });

  // Ages tick only while some child row is on screen.
  const showsChildren = $derived(children.size > 0);
  $effect(() => {
    if (!showsChildren) return;
    return railClock.acquire();
  });

  // --- Focus -------------------------------------------------------------------------------------

  /** Focus was in this tree and has not left it for somewhere else (plain: nothing renders it). */
  let focusInTree = false;
  let prevKeys: string[] = [];

  function rowEl(key: string): HTMLElement | null {
    return treeEl?.querySelector<HTMLElement>(`[data-row-key="${CSS.escape(key)}"]`) ?? null;
  }

  function focusKey(key: string | null) {
    if (!key) return;
    railStore.setFocused(key);
    flushSync();
    rowEl(key)?.focus();
  }

  /** Ctrl+Shift+B: the row last focused in this lens, else the active desktop's. */
  export function focusRail(): boolean {
    const key = tabStop;
    if (!key) return false;
    focusKey(key);
    return true;
  }

  export function hasFocus(): boolean {
    return !!treeEl && treeEl.contains(document.activeElement);
  }

  function onFocusIn(e: FocusEvent) {
    focusInTree = true;
    const key = (e.target as HTMLElement).closest<HTMLElement>('[data-row-key]')?.dataset.rowKey;
    if (key && key !== railStore.focusedKey) railStore.setFocused(key);
  }

  function onFocusOut(e: FocusEvent) {
    const left = e.target as HTMLElement;
    const to = e.relatedTarget as Node | null;
    if (to && treeEl?.contains(to)) return;
    // Focus that went somewhere real has left; focus lost because its row was REMOVED has not.
    queueMicrotask(() => {
      if (left.isConnected && !treeEl?.contains(document.activeElement)) focusInTree = false;
    });
  }

  // Focus recovery: the focused row went away (a desktop closed, a child ended, a desktop folded).
  $effect(() => {
    const keys = rows.map((r) => r.key);
    untrack(() => {
      const focused = railStore.focusedKey;
      const before = prevKeys;
      prevKeys = keys;
      if (!focused || keys.includes(focused) || !before.includes(focused)) return;
      const next = recoverFocus(before, keys, focused, (k) => k.startsWith('desktop:'));
      railStore.setFocused(next);
      const lostFocus = !document.activeElement || document.activeElement === document.body;
      if (focusInTree && lostFocus && next) {
        void tick().then(() => {
          if (!document.activeElement || document.activeElement === document.body) rowEl(next)?.focus();
        });
      }
    });
  });

  // --- Acts --------------------------------------------------------------------------------------

  function activateDesktop(desktopId: string, go: boolean) {
    openDesktop(desktopId);
    if (go) onFocusWork?.();
  }

  function activateNode(node: RailNode, go: boolean) {
    // A chat asks for focus as it is selected; open-and-stay takes it straight back below.
    openNode(node.activate, overlayManager);
    if (go) {
      if (node.activate.to !== 'chat') onFocusWork?.();
    } else {
      const key = node.key;
      void tick().then(() => rowEl(key)?.focus());
    }
  }

  function showMore(desktopId: string) {
    const at = rows.findIndex((r) => r.key === moreRowKey(desktopId));
    railStore.showAllOf(desktopId);
    flushSync();
    // The row that took "+ n more"'s place: the first child it had hidden.
    focusKey(rows[at]?.key ?? desktopRowKey(desktopId));
  }

  function closeDesktop(desktopId: string) {
    if (desktopStore.desktops.length <= 1) return;
    desktopStore.closeDesktop(desktopId);
  }

  function openMenu(desktopId: string) {
    const el = rowEl(desktopRowKey(desktopId));
    const r = el?.getBoundingClientRect();
    const e = new MouseEvent('contextmenu', { clientX: (r?.left ?? 0) + 24, clientY: r?.bottom ?? 0, cancelable: true });
    onDesktopMenu(e, desktopId);
  }

  function hostAct(desktopId: string, hostKey: string, act: HostActName) {
    performHostAct(act, hostKey, {
      desktopId,
      diagnose: (uri) => onDiagnose?.(uri),
      newDesktop: (uri) => hostDesktopsStore.createOn(uri)
    });
  }

  /** A host note's acts as a menu: the pointer's way to the ones Enter does not perform. */
  function hostMenuItems(desktopId: string, hostKey: string, note: HostNote): ContextMenuItem[] {
    return note.acts.map((a) => ({
      label: a.label,
      disabled: a.disabled,
      action: () => hostAct(desktopId, hostKey, a.act)
    }));
  }

  // --- Processes: managed here (the process taskbar that did this is gone) ---------------------

  /*
   * The open desktop unfolds in the rail when a process is added to it and it comes to hold more
   * than one — the moment the process taskbar used to appear — so the new process is on screen
   * where processes are switched. Only on that crossing, on the desktop in front, and never on
   * first sight: the rail still starts folded (§5.3), and a desktop the user folds stays folded.
   */
  const processCounts = new Map<string, number>();
  $effect(() => {
    const active = desktopStore.activeDesktopId;
    const seen = new Set<string>();
    for (const d of desktopStore.desktops) {
      seen.add(d.id);
      const now = d.processes.length;
      const before = processCounts.get(d.id);
      processCounts.set(d.id, now);
      if (before !== undefined && before <= 1 && now > 1 && d.id === active) {
        untrack(() => railStore.setExpanded(d.id, true));
      }
    }
    for (const id of processCounts.keys()) if (!seen.has(id)) processCounts.delete(id);
  });

  /** The row whose title is being edited. */
  let renamingKey = $state<string | null>(null);

  /**
   * The desktop process a child row presents: a process row's own, or the agent process a chat
   * row is the view of. A chat that is not a desktop process (an overlay chat) and a terminal
   * block inside a shell present none, and get no process menu.
   */
  function processOf(desktopId: string, node: RailNode): string | undefined {
    const id = node.kind === 'process' ? node.processId
      : node.kind === 'agent' ? node.ownerProcessId ?? undefined
      : undefined;
    if (!id) return undefined;
    const proc = desktopStore.desktops.find((d) => d.id === desktopId)?.processes.find((p) => p.id === id);
    if (!proc) return undefined;
    // A chat row presents its process only when that process IS the chat.
    return node.kind === 'agent' && proc.type !== 'agent' ? undefined : id;
  }

  function closeProcess(desktopId: string, processId: string) {
    desktopStore.killProcess(desktopId, processId);
  }

  function processMenuItems(desktopId: string, node: RailNode, processId: string): ContextMenuItem[] {
    const proc = desktopStore.desktops.find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId);
    if (!proc) return [];
    const docked = dockStore.isDocked(desktopId, processId);
    const smState = sessionManagerStore.getStateForProcess(proc);
    const clear = clearActionFor(desktopId, processId);
    return buildProcessMenu(
      {
        type: proc.type,
        docked,
        remote: sessionManagerStore.isRemoteProcess(proc),
        disconnected: smState === 'disconnected' || smState === 'failed',
        connecting: proc.connectionStatus === 'Connecting...',
        ...(clear ? { clear: { label: clear.label, removesProcess: clear.removesProcess } } : {})
      },
      {
        rename: () => { renamingKey = node.key; },
        toggleDock: () => {
          dockStore.toggle(desktopId, processId);
          // Restoring brings it forward too: back on the desktop but out of sight reads as nothing.
          if (docked) openNode({ to: 'process', desktopId, processId });
        },
        detach: () => { if (proc.sessionManagerId) void sessionManagerStore.disconnect(proc.sessionManagerId, endingOf(desktopId, proc)); },
        clear: () => clear?.run(),
        close: () => closeProcess(desktopId, processId)
      }
    );
  }

  function openProcessMenu(desktopId: string, node: RailNode, at?: { x: number; y: number }) {
    const processId = processOf(desktopId, node);
    if (!processId) return;
    const r = rowEl(node.key)?.getBoundingClientRect();
    onMenu?.(at?.x ?? (r?.left ?? 0) + 24, at?.y ?? r?.bottom ?? 0, processMenuItems(desktopId, node, processId));
  }

  function renameProcess(desktopId: string, processId: string, name: string) {
    desktopStore.renameProcess(desktopId, processId, name);
  }

  function endRename(key: string) {
    if (renamingKey !== key) return;
    renamingKey = null;
    // Back on the row, not on <body>, for a keyboard user who was in the field.
    void tick().then(() => rowEl(key)?.focus());
  }

  function openHostMenu(row: Extract<Row, { kind: 'host' }>, at?: { x: number; y: number }) {
    const r = rowEl(row.key)?.getBoundingClientRect();
    const x = at?.x ?? (r?.left ?? 0) + 24;
    const y = at?.y ?? r?.bottom ?? 0;
    onMenu?.(x, y, hostMenuItems(row.desktopId, row.hostKey, row.note));
  }

  /** Enter on a host note: its first act, unless that act is already running. */
  function runPrimary(row: Extract<Row, { kind: 'host' }>) {
    const primary = row.note.acts[0];
    if (primary && !primary.disabled) hostAct(row.desktopId, row.hostKey, primary.act);
  }

  /** The first-press notice for a destructive key on a row it does not apply to (§5.1). */
  function consumed(keyName: string, does: string) {
    railStore.noteConsumedKey(keyName, `${keyName} ${does}. Focus a desktop row to do that.`);
  }

  function run(action: RailAction, row: Row, e: KeyboardEvent) {
    const at = rows.findIndex((r) => r.key === row.key);
    const isDesktop = row.kind === 'desktop';
    const expanded = isDesktop && !collapsed && railStore.isExpanded(row.desktopId);
    const hasKids = isDesktop && graph.aggregateOf(row.desktopId).total > 0;
    switch (action) {
      case 'rail:next': focusKey(rows[Math.min(rows.length - 1, at + 1)]?.key ?? null); break;
      case 'rail:prev': focusKey(rows[Math.max(0, at - 1)]?.key ?? null); break;
      case 'rail:first': focusKey(rows[0]?.key ?? null); break;
      case 'rail:last': focusKey(rows.at(-1)?.key ?? null); break;
      case 'rail:expand':
        if (!isDesktop || collapsed || !hasKids) break;
        if (!expanded) railStore.setExpanded(row.desktopId, true);
        else focusKey(rows[at + 1]?.key ?? null);
        break;
      case 'rail:collapse':
        if (isDesktop) { if (expanded) railStore.setExpanded(row.desktopId, false); }
        else focusKey(desktopRowKey(row.desktopId));
        break;
      case 'rail:open':
      case 'rail:open-stay': {
        const go = action === 'rail:open';
        if (row.kind === 'desktop') activateDesktop(row.desktopId, go);
        else if (row.kind === 'host') runPrimary(row);
        else if (row.kind === 'node') activateNode(row.node, go);
        else showMore(row.desktopId);
        break;
      }
      case 'rail:toggle':
        if (row.kind === 'desktop') { if (!collapsed && hasKids) railStore.toggleExpanded(row.desktopId); }
        else if (row.kind === 'host') runPrimary(row);
        else if (row.kind === 'node') activateNode(row.node, true);
        else showMore(row.desktopId);
        break;
      case 'rail:close':
        if (isDesktop) closeDesktop(row.desktopId);
        else consumed(e.key === 'Delete' ? 'Delete' : 'Ctrl+W', 'closes a desktop');
        break;
      case 'rail:rename':
        if (isDesktop && !collapsed) onRenameRequest(row.desktopId);
        else if (row.kind === 'node' && processOf(row.desktopId, row.node)) renamingKey = row.key;
        break;
      case 'rail:move-up':
      case 'rail:move-down': {
        if (!isDesktop) break;
        const from = desktopStore.desktops.findIndex((d) => d.id === row.desktopId);
        const to = from + (action === 'rail:move-up' ? -1 : 1);
        if (from < 0 || to < 0 || to >= desktopStore.desktops.length) break;
        desktopStore.reorderDesktops(from, to);
        flushSync();
        rowEl(row.key)?.focus();
        break;
      }
      case 'rail:undo': railStore.undoLast(); break;
      case 'rail:menu':
        if (isDesktop) openMenu(row.desktopId);
        else if (row.kind === 'host') openHostMenu(row);
        else if (row.kind === 'node') openProcessMenu(row.desktopId, row.node);
        break;
      case 'rail:leave': onLeave?.(); break;
      case 'rail:filter': onFilter?.(); break;
      case 'rail:consume': break;
    }
  }

  function onKeydown(e: KeyboardEvent) {
    const target = e.target as HTMLElement;
    // Rule 2: the rename field keeps native editing; the rail map is not consulted at all.
    if (e.isComposing || isTextEntry(target)) return;
    const action = keybindingsStore.matchRailAction(e);
    if (!action) return;
    const key = target.closest<HTMLElement>('[data-row-key]')?.dataset.rowKey;
    const row = key ? rows.find((r) => r.key === key) : undefined;
    if (!row) return;
    e.preventDefault();
    e.stopPropagation();
    run(action, row, e);
  }

  // --- Desktop row facts (unchanged from the card list) -------------------------------------------

  /** Where a desktop runs: its first remote session manager's host, else the kind (never empty). */
  function connectionInfo(desktop: Desktop): { host?: Omit<DesktopRowHost, 'state'>; color?: string } {
    for (const proc of desktop.processes) {
      const sm = proc.sessionManagerId ? sessionManagerStore.getSessionManager(proc.sessionManagerId) : undefined;
      const kind = sm?.connectionKind ?? 'local';
      if (kind === 'local') continue;
      const hostName = sm?.connectionUri ? uriHost(sm.connectionUri) : '';
      const profile = proc.connectionProfileId
        ? sessionStore.profiles.find((p) => p.id === proc.connectionProfileId)
        : undefined;
      return {
        host: { label: hostName || kind, title: hostName ? `${kind} ${hostName}` : kind, color: profile?.color },
        color: profile?.color
      };
    }
    return {};
  }

  // --- Drag to reorder ---------------------------------------------------------------------------

  let dragFromIndex = $state<number | null>(null);
  let dropTargetIndex = $state<number | null>(null);
  let dropPosition = $state<'above' | 'below' | null>(null);

  function handleDragStart(e: DragEvent, index: number) {
    dragFromIndex = index;
    if (e.dataTransfer) {
      e.dataTransfer.effectAllowed = 'move';
      e.dataTransfer.setData('text/plain', String(index));
    }
  }

  function handleDragOver(e: DragEvent, index: number) {
    if (dragFromIndex === null) return;
    e.preventDefault();
    if (e.dataTransfer) e.dataTransfer.dropEffect = 'move';
    const rect = (e.currentTarget as HTMLElement).getBoundingClientRect();
    dropTargetIndex = index;
    dropPosition = e.clientY < rect.top + rect.height / 2 ? 'above' : 'below';
  }

  function handleDragLeave() {
    dropTargetIndex = null;
    dropPosition = null;
  }

  function handleDrop(e: DragEvent, index: number) {
    e.preventDefault();
    if (dragFromIndex === null) return;
    const rect = (e.currentTarget as HTMLElement).getBoundingClientRect();
    let toIndex = e.clientY < rect.top + rect.height / 2 ? index : index + 1;
    if (dragFromIndex < toIndex) toIndex--;
    toIndex = Math.max(0, Math.min(desktopStore.desktops.length - 1, toIndex));
    desktopStore.reorderDesktops(dragFromIndex, toIndex);
    handleDragEnd();
  }

  function handleDragEnd() {
    dragFromIndex = null;
    dropTargetIndex = null;
    dropPosition = null;
  }
</script>

<!--
  role="tree": each desktop is a level-1 treeitem and its children a group it owns (§5.3). It holds
  rows and nothing else (aria-required-children): the empty state and the not-open list sit beside
  it in the panel, which is what scrolls. With no rows yet it is aria-busy.
-->
<!-- svelte-ignore a11y_interactive_supports_focus -->
<div
  bind:this={treeEl}
  class="sidebar-cards tab-bar"
  role="tree"
  aria-label="Open desktops"
  aria-busy={desktopStore.desktops.length === 0}
  {...{ [RAIL_KEYS_ATTR]: '' }}
  onkeydown={onKeydown}
  onfocusin={onFocusIn}
  onfocusout={onFocusOut}
>
  {#each desktopStore.desktops as desktop, idx (desktop.id)}
    {@const worstState = sessionManagerStore.getWorstStateForProcesses(desktop.processes)}
    {@const hasRemote = sessionManagerStore.hasRemoteProcesses(desktop.processes)}
    {@const isActive = desktop.id === desktopStore.activeDesktopId}
    {@const urgency = attentionStore.urgencyFor(desktop.id)}
    {@const connInfo = connectionInfo(desktop)}
    {@const connection = desktopConnectionIndicator(hasRemote, worstState)}
    {@const fgProc = isActive ? desktop.processes.find((p) => p.id === desktop.foregroundProcessId) : null}
    {@const fgSm = fgProc?.sessionManagerId ? sessionManagerStore.getSessionManager(fgProc.sessionManagerId) : null}
    {@const fgEnv = fgProc?.sessionId ? environmentStore.getInfo(fgProc.sessionId) : null}
    {@const kids = children.get(desktop.id)}
    {@const groupId = `rail-children-${desktop.id}`}
    <DesktopRow
      {desktop}
      {isActive}
      {collapsed}
      executing={desktopStore.isDesktopExecuting(desktop.id)}
      hasError={desktopStore.hasDesktopError(desktop.id)}
      needsInput={urgency === 'needs-input'}
      hasNews={urgency === 'news'}
      unreadCount={desktopStore.getDesktopUnreadCount(desktop.id)}
      canClose={desktopStore.desktops.length > 1}
      connectionIndicator={connection}
      host={hasRemote && connInfo.host ? { ...connInfo.host, state: connection } : undefined}
      profileColor={connInfo.color}
      gitBranch={isActive ? fgEnv?.gitBranch : undefined}
      cwd={isActive
        ? collapseHome(
            sessionManagerStore.getCwd(fgProc?.sessionManagerId),
            fgSm?.env?.home ?? fgEnv?.home,
            isCaseInsensitivePlatform(fgSm?.env?.platform ?? fgEnv?.platform),
          ) || undefined
        : undefined}
      renameRequested={renamingDesktopId === desktop.id}
      tabStop={tabStop === desktopRowKey(desktop.id)}
      aggregate={graph.aggregateOf(desktop.id)}
      expanded={!!kids}
      {groupId}
      posinset={idx + 1}
      setsize={desktopStore.desktops.length}
      onToggle={() => railStore.toggleExpanded(desktop.id)}
      onActivate={() => activateDesktop(desktop.id, true)}
      onClose={() => desktopStore.closeDesktop(desktop.id)}
      onRename={(newName) => desktopStore.renameDesktop(desktop.id, newName)}
      onRenameHandled={() => onRenameRequest(null)}
      onContextMenu={(e) => onDesktopMenu(e, desktop.id)}
      dragging={dragFromIndex === idx}
      dropPosition={dropTargetIndex === idx ? dropPosition : null}
      onDragStart={(e) => handleDragStart(e, idx)}
      onDragOver={(e) => handleDragOver(e, idx)}
      onDragLeave={handleDragLeave}
      onDrop={(e) => handleDrop(e, idx)}
      onDragEnd={handleDragEnd}
    />
    {#if kids}
      {@const setsize = kids.notes.length + kids.shown.length + (kids.hidden > 0 ? 1 : 0)}
      <div class="children" role="group" id={groupId} data-desktop-id={desktop.id} data-active={isActive || undefined}>
        {#each kids.notes as n, i (n.key)}
          <HostNoteRow
            note={n.note}
            rowKey={n.key}
            connectionKey={n.hostKey}
            tabStop={tabStop === n.key}
            posinset={i + 1}
            {setsize}
            onAct={(act) => hostAct(desktop.id, n.hostKey, act)}
            onMenu={(e) => openHostMenu({ kind: 'host', key: n.key, desktopId: desktop.id, hostKey: n.hostKey, note: n.note }, { x: e.clientX, y: e.clientY })}
          />
        {/each}
        {#each kids.shown as node, i (node.key)}
          {@const pid = processOf(desktop.id, node)}
          <NodeRow
            {node}
            now={railClock.now}
            tabStop={tabStop === node.key}
            posinset={kids.notes.length + i + 1}
            {setsize}
            onActivate={(n) => activateNode(n, true)}
            processId={pid}
            processType={pid ? desktop.processes.find((p) => p.id === pid)?.type : undefined}
            foreground={!!pid && desktop.foregroundProcessId === pid}
            onContextMenu={pid ? (e) => openProcessMenu(desktop.id, node, { x: e.clientX, y: e.clientY }) : undefined}
            onClose={pid ? () => closeProcess(desktop.id, pid) : undefined}
            renaming={!!pid && renamingKey === node.key}
            onRename={pid ? (name) => renameProcess(desktop.id, pid, name) : undefined}
            onRenameDone={() => endRename(node.key)}
          />
        {/each}
        {#if kids.hidden > 0}
          <!-- svelte-ignore a11y_click_events_have_key_events (the tree owns the keys) -->
          <div
            class="more"
            role="treeitem"
            aria-level={2}
            aria-selected={false}
            aria-posinset={setsize}
            aria-setsize={setsize}
            aria-label={`${kids.hidden} more. Enter to show them.`}
            tabindex={tabStop === moreRowKey(desktop.id) ? 0 : -1}
            data-row-key={moreRowKey(desktop.id)}
            onclick={() => showMore(desktop.id)}
          >+ {kids.hidden} more</div>
        {/if}
      </div>
    {/if}
  {/each}
</div>

<style>
  .sidebar-cards {
    display: flex;
    flex-direction: column;
  }

  /* The child indent is 32px with a 1px guide under the desktop's chevron (§7.4). */
  .children {
    position: relative;
    padding-left: 32px;
    margin-bottom: 2px;
  }

  .children::before {
    content: '';
    position: absolute;
    left: 19px;
    top: 0;
    bottom: 4px;
    width: 1px;
    background: var(--border);
  }

  .more {
    min-height: 26px;
    margin: 0 6px 0 0;
    padding: 4px 6px 4px 26px;
    border-radius: 4px;
    cursor: pointer;
    font-size: var(--fs-meta);
    line-height: 18px;
    color: var(--text-muted);
    outline: none;
  }

  .more:hover {
    background: var(--rail-hover);
    color: var(--text-primary);
  }

  .more:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }
</style>
