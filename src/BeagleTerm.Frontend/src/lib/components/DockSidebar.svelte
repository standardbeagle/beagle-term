<script lang="ts">
  import { neverSent } from '$lib/stores/late-delivery';
  import { hostLabelOf, hostTitleOf } from '$lib/utils/host-name';
  /**
   * The dock: everything running out of the way, as COLUMNS beside the desktop's tiles. Each column
   * has a type (dock-columns.ts) — a preview column shows each docked terminal's live screen, a
   * compact column a phone-sized icon with badges — so terminals sort by how closely they are
   * watched. The columns are the desktop's, held by its daemon (`desktop.setDockColumns`), and a
   * terminal's column is its placement's; widths and collapse are this window's. After the
   * columns, the Background column: the desktop's tasks, unplaced terminals,
   * background commands and PowerShell jobs.
   * An agent chat is a process, so a docked one is a card like any other. It replaced a second
   * right-hand panel ("Background Tasks") that listed the same kind of thing under another name —
   * see dock.svelte.ts.
   *
   * The background sections stay MOUNTED while the rail is hidden or collapsed: the job and
   * background-command lists hold their own subscriptions, and unmounting them would lose a job
   * that started while the rail was put away. Hidden is CSS, never `{#if}`.
   *
   * Mirrors {@link DesktopSidebar} on purpose — same card shape, same collapse behaviour, same
   * drag-to-resize with double-click to reset — because the two rails answer the same question
   * at two scales ("which workspace" on the left, "which process in it" on the right), and a
   * user should not have to learn two interaction models for one idea.
   *
   * `<aside>` rather than `<nav>`: the left rail is the app's primary navigation and owns that
   * landmark. This is complementary content about the active desktop.
   *
   * Note it is scoped to the ACTIVE desktop. Docking is per desktop, so switching tabs swaps
   * the rail's contents; a process docked on one desktop never appears under another.
   */
  import type { Desktop, DesktopProcess } from '$lib/types/desktop';
  import { ptyFillRequest } from '$lib/stores/pty-fill-request.svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { dockStore } from '$lib/stores/dock.svelte';
  import DockCard from './DockCard.svelte';
  import DockIcon from './DockIcon.svelte';
  import { processTitle } from '$lib/stores/process-title';
  import { messagesMenuItem, terminalIdsOf } from '$lib/stores/terminal-marks';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';
  import {
    DOCK_COLUMN_COLLAPSED_WIDTH,
    DOCK_COLUMN_LABEL,
    DOCK_VIEWS,
    DOCK_VIEW_LABEL,
    MAX_DOCK_COLUMNS,
    drawnColumns,
    isViewColumn,
    type DockColumn,
    type DockColumnType
  } from '$lib/utils/dock-columns';
  import SortableList from './SortableList.svelte';
  import TaskPanel from './TaskPanel.svelte';
  import BackgroundProcessList from './BackgroundProcessList.svelte';
  import BackgroundJobList from './BackgroundJobList.svelte';
  import { taskStore } from '$lib/stores/tasks.svelte';
  import { clearActionFor } from '$lib/stores/process-clear';
  import { endProcess } from '$lib/stores/process-close';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import StateRing from './StateRing.svelte';
  import { readonlyTerminals } from '$lib/stores/readonly-terminals.svelte';
  import { FEED_ENDED_EVIDENCE } from '$lib/utils/readonly-terminal';
  import { unplacedStore, unplacedLabel, type UnplacedHost, type UnplacedProcess } from '$lib/stores/unplaced.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { projectSummaryStore } from '$lib/stores/project-summary.svelte';
  import { send } from '$lib/stores/messages';
  import { processActivityState } from '$lib/utils/process-activity-state';
  import { processLineOf, processRingState } from '$lib/stores/process-identity';
  import { tellApart } from '$lib/utils/process-line';
  import { needsFirst, storedOrder } from '$lib/utils/list-order';
  import { askingPostsOf } from '$lib/utils/post-placement';
  import { posts } from '$lib/stores/posts.svelte';
  import { processActivity, type DaemonActivity } from '$lib/stores/process-activity.svelte';
  import { openTerminalAsChat } from '$lib/stores/claude-handover';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';
  import { entrySelection, moveSelection, selectionAfterRemoval } from '$lib/utils/dock-nav';
  import { tick, untrack } from 'svelte';
  import { processDrag } from '$lib/stores/process-drag-live';
  import { dropIndex } from '$lib/utils/drag-sort';

  // The desktop's chats, for the cards of its agent processes.
  const overlayManager = getOverlayManager();

  interface Props {
    desktop: Desktop;
    onForeground: (processId: string) => void;
    /** Esc on a docked card: the keyboard goes back to where it was before the dock (App). */
    onLeave?: () => void;
  }

  let { desktop, onForeground, onLeave }: Props = $props();

  /**
   * A card's click (or Enter, or its ↗): the process leaves the dock, drops in at the END of the
   * desktop's process list and comes to the front — bringing a docked process to the front is
   * what undocks it (process-state.svelte.ts foregroundProcess; the daemon moves its row to the
   * end). A suspended one is resumed (`fg`) on the way. A terminal takes the whole content area:
   * the card was a glance at it, and asking to see it means the terminal, not one block among a
   * transcript.
   *
   * A terminal tile goes back INTO the main panel instead when a shell there can hold it
   * (inline-pty-dock.ts mergeTile): undocking returns it to where it was, not to a tab of its own.
   */
  function undockToFront(proc: DesktopProcess) {
    // The keyboard follows the process to the front; Esc has nothing to go back to any more.
    dockStore.rememberReturn(null);
    if (proc.type === 'pty' && desktopStore.canMergeTerminal(desktop.id, proc.id)) {
      // The card goes with the tile (the reconcile below drops ids no process has). It comes back
      // as an ordinary block in the transcript, not filling the view, and takes the keyboard: the
      // user asked to see it.
      const merged = desktopStore.mergeTerminal(desktop.id, proc.id);
      if (merged.ok) {
        centerFocus.giveToAttach(desktop.id, merged.daemonProcessId);
        return;
      }
    }
    if (proc.type === 'pty') ptyFillRequest.request(desktop.id, proc.id);
    onForeground(proc.id);
    // Undocked even when the foreground could not take it (it was already in front, docked as a
    // desktop's only process): a click on a card always empties that card.
    if (dockStore.isDocked(desktop.id, proc.id)) dockStore.undock(desktop.id, proc.id);
  }

  let resizing = $state(false);
  let stopDrag: (() => void) | null = null;

  let processListRef: ReturnType<typeof BackgroundProcessList> | undefined;
  let jobListRef: ReturnType<typeof BackgroundJobList> | undefined;

  /** Which background card is expanded; the lists share it so one opens at a time. */
  let expandedSection = $state<string | null>(null);
  let processRunning = $state(0);
  let processTotal = $state(0);
  let jobRunning = $state(0);
  let jobTotal = $state(0);

  /** A docked card's × (process-clear.ts): a docked pane is never on screen, so its tombstones'
   * own Dismiss was unreachable and a "session lost" card could not be got rid of at all. */
  function clearFor(processId: string): { onClear?: () => void; clearLabel?: string } {
    const action = clearActionFor(desktop.id, processId);
    return action ? { onClear: action.run, clearLabel: action.label } : {};
  }

  /** The × for a running card: the one Close (process-close.ts), which asks first when it ends running work. */
  /** "Open as chat panel": the daemon moves the terminal's Claude conversation into a /claude chat beside it. */
  async function openAsChat(proc: DesktopProcess, terminalId: string) {
    await openTerminalAsChat({ processId: terminalId, sessionManagerId: proc.sessionManagerId }, {
      confirm: (question) => confirm(question),
      open: (chatProcessId, sessionManagerId) => {
        overlayManager?.getOrCreateOverlay(desktop.id).openChat('claude',
          { attachProcessId: chatProcessId, ...(sessionManagerId ? { sessionManagerId } : {}) },
          { ownerProcessId: proc.id });
      },
      notify: (message) => notificationStore.showToast('Could not open Claude as a chat', message, 'error')
    });
  }

  function shutDown(proc: DesktopProcess) {
    endProcess(desktop.id, proc.id);
  }

  // Terminals running on a connected host that no desktop shows (unplaced.svelte.ts). Listed under
  // the ACTIVE desktop's dock, because they belong to none: "never fully leaves the UI".
  $effect(() => unplacedStore.start());
  const unplacedHosts = $derived(unplacedStore.hosts);
  const unplacedCount = $derived(unplacedStore.count);

  // Each host's project.summary: the compact icons' CPU and memory badges read it (DockIcon).
  $effect(() => projectSummaryStore.start());

  /** The window's session manager for a terminal, when it is connected to it. */
  function managerOf(p: UnplacedProcess) {
    return sessionManagerStore.getSessionManager(p.sessionManagerId);
  }

  /**
   * Whether the window can reach a terminal to show or end it. A request names its session
   * manager, and one the window does not know is routed to this computer's daemon — right for a
   * terminal here (a `bctl op start` one, in the CLI's own session), never for another host's.
   */
  function canReach(p: UnplacedProcess, host: UnplacedHost) {
    return host.uri === null || !!managerOf(p);
  }

  function unplacedRing(p: UnplacedProcess) {
    const daemon = (['needs-input', 'working', 'idle'].includes(p.state) ? p.state : 'unknown') as DaemonActivity;
    return processActivityState({ isAgent: false, exited: false, daemon, suspended: false, executing: false });
  }

  function showHere(p: UnplacedProcess, host: UnplacedHost) {
    if (!canReach(p, host)) return;
    const sm = managerOf(p);
    // On its own host, the way a session's own terminals are (process-state.svelte.ts).
    const source: DesktopProcess['source'] = sm?.connectionKind && sm.connectionKind !== 'local' && sm.connectionUri
      ? { kind: sm.connectionKind, uri: sm.connectionUri } : undefined;
    // Into this desktop's main panel when a shell there runs in its session; a tile otherwise.
    if (!p.readonly && desktopStore.showTerminalInline(desktop.id, {
      processId: p.processId, sessionManagerId: p.sessionManagerId, command: p.command, args: p.args ?? []
    })) {
      unplacedStore.forget(p.processId);
      return;
    }
    const shown = desktopStore.adoptTerminal(desktop.id, {
      processId: p.processId, sessionManagerId: p.sessionManagerId, command: p.command,
      args: p.args ?? [], title: p.title ?? null, ...(p.readonly ? { readonly: true } : {})
    }, source);
    if (shown && p.readonly) readonlyTerminals.note(p.processId, p.evidence === FEED_ENDED_EVIDENCE);
    if (shown) unplacedStore.forget(p.processId);
  }

  function endUnplaced(p: UnplacedProcess, host: UnplacedHost) {
    if (!canReach(p, host)) return;
    const where = host.label ?? (host.uri ? host.key : 'this computer');
    if (!confirm(`End "${unplacedLabel(p)}" on ${where}? This stops what it is running.`)) return;
    // Not sent (the page's link is down): it still runs, so it stays listed.
    if (neverSent(send('process:kill', { processId: p.processId, sessionManagerId: p.sessionManagerId }))) return;
    unplacedStore.forget(p.processId);
  }

  const taskCount = $derived(taskStore.tasksFor(desktop.id).length);
  const columns = $derived(dockStore.columnsFor(desktop.id));

  /**
   * Resolve ids to live processes, dropping any that no longer exist. Rendering is driven by
   * the DESKTOP's process list rather than by the stored ids alone, so a stale id can never
   * render an empty card — the store is reconciled separately, and this stays correct even
   * before that runs.
   */
  function live(ids: readonly string[]): DesktopProcess[] {
    return ids
      .map((id) => desktop.processes.find((p) => p.id === id))
      .filter((p): p is NonNullable<typeof p> => p !== undefined);
  }

  /** This desktop's process in hand, over the dock or not (see "Dropping a full-size process here"). */
  const drop = $derived(processDrag.current?.desktopId === desktop.id ? processDrag.current : null);

  /** Each drawn column's docked processes, in the user's order (dock-columns.ts drawnColumns: the view, less what is closed). */
  const drawnList = $derived(dockStore.drawnFor(desktop.id));
  /** Every column is closed: while a process is in hand, one still comes out to take it. */
  const noneDrawn = $derived(drawnList.length === 0);
  const byColumn = $derived((noneDrawn && drop ? drawnColumns(columns, dockStore.view, []).slice(0, 1) : drawnList)
    .map((d) => {
      const stored = live(dockStore.dockedInDrawn(desktop.id, d));
      // What needs the user is drawn first; the rest keep the user's own order, and a drag writes that order back.
      return { column: d.column, stored: stored.map((p) => p.id), processes: needsFirst(stored, needsUser) };
    }));

  function chatOf(p: DesktopProcess) {
    return p.type === 'agent' ? overlayManager?.overlayStates.get(desktop.id)?.chatForProcess(p.id) : undefined;
  }

  function needsUser(p: DesktopProcess): boolean {
    return askingPostsOf(posts.all, [p.daemonProcessId]).length > 0 || processRingState(p, { chat: chatOf(p), executing: false }) === 'needs-input';
  }

  /** Docked, and in no drawn column: counted in the status bar, which brings them back, and says when one needs the user. */
  const undrawn = $derived.by(() => {
    const shown = new Set(drawnList.flatMap((d) => dockStore.dockedInDrawn(desktop.id, d)));
    return live(dockStore.dockedFor(desktop.id)).filter((p) => !shown.has(p.id));
  });
  const undrawnNeeding = $derived(undrawn.filter(needsUser).length);

  /** The commands a peeled-out panel names as its pane (pane-tabs): their cards go by the program's name. */
  const besidePanels = $derived(new Set(desktopStore.desktops.flatMap((d) => d.processes)
    .flatMap((p) => (p.type === 'panel' && p.panelHostProcessId ? [p.panelHostProcessId] : []))));

  /** What tells cards that read the same apart, over the whole dock: two columns show one desktop. */
  const twins = $derived(tellApart(byColumn.flatMap((c) => c.processes).map((p) => ({ key: p.id, line: processLineOf(p, chatOf(p), { besidePanels: besidePanels.has(p.id) }) }))));

  /** Every docked process, column by column: the keyboard walks them in this order. */
  const dockedProcesses = $derived(byColumn.flatMap((c) => c.processes));

  // --- Columns: menus, resize, collapse, moves (dockStore; the daemon keeps the columns) ---------

  function columnName(c: DockColumn, i: number): string {
    if (isViewColumn(c.id)) return c.type === 'compact' ? 'Icons' : 'Minis';
    // Its place among the desktop's columns, the same while another is closed.
    const at = columns.findIndex((x) => x.id === c.id);
    return columns.length > 1 ? `${DOCK_COLUMN_LABEL[c.type]} ${(at < 0 ? i : at) + 1}` : DOCK_COLUMN_LABEL[c.type];
  }

  /** A tile's menu: move it to another column (the keyboard and touch way), bring it back, end it. */
  function tileMenu(proc: DesktopProcess): ContextMenuItem[] {
    const here = dockStore.columnOf(desktop.id, proc.id);
    // A view draws every column as one: moving between them would show nothing.
    const movable = dockStore.view === 'both';
    const items: ContextMenuItem[] = columns
      .map((c, i) => ({ c, i }))
      .filter(({ c }) => movable && c.id !== here)
      .map(({ c, i }) => ({
        label: `Move to ${columnName(c, i)}`,
        testId: `dock-move-to-${c.id}`,
        action: () => dockStore.moveToColumn(desktop.id, proc.id, c.id)
      }));
    if (movable && columns.length < MAX_DOCK_COLUMNS) {
      for (const type of ['preview', 'compact'] as DockColumnType[]) {
        items.push({
          label: `Move to a new ${DOCK_COLUMN_LABEL[type]} column`,
          testId: `dock-move-to-new-${type}`,
          action: () => {
            const id = dockStore.addColumn(desktop.id, type);
            if (id) dockStore.moveToColumn(desktop.id, proc.id, id);
          }
        });
      }
    }
    items.push({ label: 'Bring to front', testId: 'dock-tile-restore', action: () => undockToFront(proc) });
    // A terminal the daemon says runs Claude Code: continue its conversation as a /claude chat. The daemon decides
    // whether it may (not mid-turn; background work only once the user saw what stops) and ends the CLI itself.
    for (const terminalId of terminalIdsOf(proc)) {
      if (processActivity.get(terminalId)?.agent !== 'claude') continue;
      items.push({ label: 'Open as chat panel', testId: 'dock-open-as-chat', action: () => { void openAsChat(proc, terminalId); } });
    }
    const clear = clearActionFor(desktop.id, proc.id);
    if (clear) items.push({ label: clear.label, testId: 'dock-clear', action: clear.run });
    else items.push({ label: 'Shut down…', testId: 'dock-shutdown', action: () => shutDown(proc) });
    const card = () => document.querySelector<HTMLElement>(`[data-testid="dock-card"][data-process-id="${CSS.escape(proc.id)}"]`);
    return [...messagesMenuItem(terminalIdsOf(proc), processTitle(proc), card), ...items];
  }

  /** A column's menu: its type, its place, a new column, collapse, and removing it. */
  function columnMenu(c: DockColumn, at: number): ContextMenuItem[] {
    const items: ContextMenuItem[] = [];
    const hide = { label: 'Hide this column', testId: 'dock-column-menu-hide', action: () => dockStore.hideColumn(desktop.id, c.id) };
    if (isViewColumn(c.id)) return [hide];
    const i = Math.max(at, columns.findIndex((x) => x.id === c.id));
    for (const type of ['preview', 'compact'] as DockColumnType[]) {
      if (type !== c.type) {
        items.push({ label: `Show as ${DOCK_COLUMN_LABEL[type]}`, testId: `dock-column-type-${type}`,
          action: () => dockStore.setColumnType(desktop.id, c.id, type) });
      }
    }
    if (i > 0) items.push({ label: 'Move column left', testId: 'dock-column-left', action: () => dockStore.moveColumn(desktop.id, c.id, -1) });
    if (i < columns.length - 1) items.push({ label: 'Move column right', testId: 'dock-column-right', action: () => dockStore.moveColumn(desktop.id, c.id, 1) });
    if (columns.length < MAX_DOCK_COLUMNS) {
      items.push({ label: 'Add a Preview column', testId: 'dock-column-add-preview', action: () => dockStore.addColumn(desktop.id, 'preview') });
      items.push({ label: 'Add a Compact column', testId: 'dock-column-add-compact', action: () => dockStore.addColumn(desktop.id, 'compact') });
    }
    items.push(hide);
    items.push({
      label: dockStore.isColumnCollapsed(c.id) ? 'Expand column' : 'Collapse column to a strip',
      action: () => dockStore.setColumnCollapsed(c.id, !dockStore.isColumnCollapsed(c.id))
    });
    if (columns.length > 1) {
      items.push({
        label: i === 0 ? 'Remove column (its terminals move to the next)' : 'Remove column (its terminals move to the first)',
        testId: 'dock-column-remove',
        action: () => dockStore.removeColumn(desktop.id, c.id)
      });
    }
    return items;
  }

  /** The dock's own menu: what it shows, and putting it away. The column heads speak only for their column. */
  function dockMenu(): ContextMenuItem[] {
    return [
      ...DOCK_VIEWS.map((v) => ({
        label: `${dockStore.view === v && undrawn.length === 0 ? '✓ ' : ''}${DOCK_VIEW_LABEL[v]}`,
        testId: `dock-view-${v}`,
        action: () => dockStore.setView(v)
      })),
      ...(hiddenCount > 0 ? [{ label: `Show the ${hiddenCount} hidden`, testId: 'dock-show-hidden', action: () => dockStore.showHidden(desktop.id) }] : []),
      { label: backgroundDrawn ? 'Hide the Background column' : 'Show the Background column', testId: 'dock-menu-background',
        action: () => dockStore.setBackgroundColumn(backgroundDrawn ? 'hidden' : 'shown') }
    ];
  }

  function openDockMenu(e: MouseEvent) {
    const r = (e.currentTarget as HTMLElement).getBoundingClientRect();
    columnMenuAt = {
      x: r.left, y: r.bottom + 2, label: 'What the dock shows',
      items: [...dockMenu(), ...(sole ? columnMenu(sole.column, 0) : [])]
    };
  }

  let columnMenuAt = $state<{ x: number; y: number; items: ContextMenuItem[]; label: string } | null>(null);

  function openColumnMenu(e: MouseEvent, c: DockColumn, i: number) {
    const r = (e.currentTarget as HTMLElement).getBoundingClientRect();
    columnMenuAt = { x: r.left, y: r.bottom + 2, items: columnMenu(c, i), label: `${columnName(c, i)} column` };
  }

  function columnCollapsed(c: DockColumn): boolean {
    return narrow || dockStore.isColumnCollapsed(c.id);
  }

  function toggleColumn(c: DockColumn) {
    dockStore.setColumnCollapsed(c.id, !dockStore.isColumnCollapsed(c.id));
  }

  /** A column's left-edge drag: wider leftward, as the rail grows. Double-click resets it. */
  function startColumnResize(e: PointerEvent, c: DockColumn) {
    e.preventDefault();
    const startX = e.clientX;
    const startWidth = dockStore.columnWidth(c);
    resizing = true;
    const el = e.currentTarget as HTMLElement;
    el.setPointerCapture?.(e.pointerId);
    function onMove(ev: PointerEvent) {
      dockStore.setColumnWidth(c, startWidth - (ev.clientX - startX));
    }
    function finish() {
      el.removeEventListener('pointermove', onMove);
      el.removeEventListener('pointerup', finish);
      el.removeEventListener('pointercancel', finish);
      stopDrag = null;
      resizing = false;
    }
    stopDrag = finish;
    el.addEventListener('pointermove', onMove);
    el.addEventListener('pointerup', finish);
    el.addEventListener('pointercancel', finish);
  }

  // A tile dragged between columns: which column is under it, for the drop mark and the drop.
  let dragOverColumn = $state<string | null>(null);

  function columnBodyAt(x: number, y: number): HTMLElement | null {
    const bodies = asideEl?.querySelectorAll<HTMLElement>('.dock-column[data-column-id]') ?? [];
    for (const el of bodies) if (within(el.getBoundingClientRect(), x, y)) return el;
    return null;
  }

  /** The docked card in `columnId` a drop at `y` lands before (null: the column's end). */
  function beforeAt(columnId: string, y: number, exceptId: string): string | null {
    const col = asideEl?.querySelector<HTMLElement>(`.dock-column[data-column-id="${CSS.escape(columnId)}"]`);
    for (const el of col?.querySelectorAll<HTMLElement>('[data-sortable-id]') ?? []) {
      const id = el.dataset.sortableId!;
      if (id === exceptId) continue;
      const r = el.getBoundingClientRect();
      if (y < r.top + r.height / 2) return id;
    }
    return null;
  }

  /** A tile released outside its own column: into the column under it, or out onto the desktop. */
  function dropTileOutside(id: string, at: { x: number; y: number }) {
    const target = columnBodyAt(at.x, at.y)?.dataset.columnId;
    if (target) {
      dockStore.moveToColumn(desktop.id, id, target, beforeAt(target, at.y, id));
      return;
    }
    if (overDesktop(at.x, at.y)) dropOutside(id);
  }

  /** Outside a column = anywhere a release leaves it: another column, or the desktop. */
  function outsideColumn(columnId: string) {
    return (x: number, y: number) => {
      const el = columnBodyAt(x, y);
      if (el) return el.dataset.columnId !== columnId;
      return overDesktop(x, y);
    };
  }

  // --- The dock's key context (keybindings.svelte.ts `dock`, entered with Ctrl+Shift+F) ---
  let asideEl = $state<HTMLElement | null>(null);
  /** The card the keyboard is on. Per view: a desktop switch starts again from the entry card. */
  let selectedId = $state<string | null>(null);
  const cardIds = $derived(dockedProcesses.map((p) => p.id));
  /** The one card Tab lands on (roving tabindex). */
  const tabStop = $derived(
    selectedId && cardIds.includes(selectedId) ? selectedId : entrySelection(cardIds, dockStore.lastDockedFor(desktop.id))
  );

  function cardEl(id: string): HTMLElement | null {
    return asideEl?.querySelector<HTMLElement>(`.dock-card[data-process-id="${CSS.escape(id)}"]`) ?? null;
  }

  function focusCard(id: string) {
    selectedId = id;
    void tick().then(() => cardEl(id)?.focus());
  }

  // Ctrl+Shift+F (App focusDock → dockStore.requestFocus): put the keyboard on the asked card. A
  // request is acted on once, and only by the dock showing its desktop.
  let handledFocusSeq = 0;
  $effect(() => {
    const req = dockStore.focusRequest;
    if (!req || req.seq === handledFocusSeq || req.desktopId !== desktop.id) return;
    handledFocusSeq = req.seq;
    untrack(() => focusCard(req.processId));
  });

  /** Delete on a card: what its × does — clear what is gone, else shut it down (asks first). */
  async function removeFromKeyboard(proc: DesktopProcess) {
    const after = selectionAfterRemoval(cardIds, proc.id);
    const action = clearActionFor(desktop.id, proc.id);
    if (action) action.run();
    else shutDown(proc);
    await tick();
    if (desktop.processes.some((p) => p.id === proc.id) && dockStore.isDocked(desktop.id, proc.id)) {
      focusCard(proc.id); // declined, or still closing: stay on it
    } else if (after) {
      focusCard(after);
    } else {
      onLeave?.();
    }
  }

  function onDockKey(e: KeyboardEvent) {
    // The card's own Enter/Space (undock) and its Esc-closes-details come first.
    if (e.defaultPrevented) return;
    const target = e.target as HTMLElement | null;
    if (!target?.classList?.contains('dock-card')) return; // a button inside a card keeps its keys
    const action = keybindingsStore.matchDockAction(e);
    const proc = dockedProcesses.find((p) => p.id === target.dataset.processId);
    if (!action || !proc) return;
    e.preventDefault();
    e.stopPropagation();
    switch (action) {
      case 'dock:undock': undockToFront(proc); break;
      case 'dock:shutdown': void removeFromKeyboard(proc); break;
      case 'dock:leave': onLeave?.(); break;
      default: {
        const next = moveSelection(cardIds, proc.id, action);
        if (next) focusCard(next);
      }
    }
  }

  function onDockFocusIn(e: FocusEvent) {
    const target = e.target as HTMLElement | null;
    const id = target?.classList?.contains('dock-card') ? target.dataset.processId : undefined;
    if (id) selectedId = id;
  }

  // Drop ids for processes the desktop no longer has. Done as an effect rather than during
  // render so the store is never written to while deriving what to draw.
  $effect(() => {
    const live = desktop.processes.map((p) => p.id);
    dockStore.reconcile(desktop.id, live);
  });

  /** Background work that is not a docked process: commands and jobs. A docked agent chat is a
   *  docked process, so it is a card above, not a background item. */
  const backgroundCount = $derived(processTotal + jobTotal);
  /** What is docked, drawn or not: closing every column must not read as an empty dock, which puts itself away. */
  const dockedHere = $derived(dockedProcesses.length + undrawn.length);
  /** Notifications are not counted: they have the bell, and they are not running work. */
  const contentCount = $derived(dockedHere + taskCount + backgroundCount + unplacedCount);
  /** What the Background column holds: its strip's badge. */
  const backgroundItems = $derived(taskCount + backgroundCount + unplacedCount);
  /** How the user wants the Background column; whether it takes any room is `backgroundDrawn`. */
  const backgroundMode = $derived(dockStore.backgroundColumn);
  const backgroundDrawn = $derived(dockStore.backgroundDrawn);
  /** Everything hidden here: docked terminals in closed columns, and what a hidden Background column holds. */
  const hiddenCount = $derived(undrawn.length + dockStore.backgroundHiddenItems);
  const unplacedNeeding = $derived(unplacedHosts.flatMap((h) => h.processes).filter((p) => p.state === 'needs-input').length);
  $effect(() => dockStore.setHiddenDocked(hiddenCount, undrawnNeeding + (dockStore.backgroundHiddenItems > 0 ? unplacedNeeding : 0)));

  // The status bar reads the count for its indicator; the store shows the rail only for what the
  // user put there (docked processes, tasks) — never for work that comes and goes with process state.
  $effect(() => {
    dockStore.setContentCount(contentCount, desktop.id, dockedHere + taskCount, backgroundItems);
  });

  function stopAll() {
    processListRef?.killAll();
    jobListRef?.stopAll();
  }

  /** Clears finished background commands and jobs. Docked processes — agent chats included —
   *  are left alone: ending one stays its own deliberate act. */
  function clearAll() {
    processListRef?.clearAll();
    jobListRef?.clearAll();
  }

  // --- Dropping a full-size process here (process-drag.svelte.ts) ---------------------------
  // A pane's title, a panel's grip or a rail row carries a process over the dock; a release here
  // docks it through dockProcess (the Ctrl+Shift+D path) at the place it was dropped. Only this
  // desktop's process counts: the dock shows the active desktop.
  /** Put away, the dock comes out as its strip while a process is in hand, so there is a place to drop it. */
  const dropOnly = $derived(!!drop && (!dockStore.visible || noneDrawn));
  /** Drawn as the strip: collapsed by choice, put away with docked processes, or out only for a drop. */
  const narrow = $derived(dockStore.collapsed || dropOnly);
  /** Nothing of the dock is drawn: put away, or every column closed with no background work to show. */
  const away = $derived((!dockStore.visible || (noneDrawn && (dockStore.collapsed || !backgroundDrawn))) && !drop);
  /**
   * One column on screen: its head and the dock's bar would say the same thing twice, one above the other. The bar then
   * speaks for both — the column's name and count, one menu with both sets of lines — and the head is not drawn.
   */
  const sole = $derived(byColumn.length === 1 && !narrow && !dockStore.isColumnCollapsed(byColumn[0].column.id) ? byColumn[0] : null);
  /** Where a process carried in from a pane lands: a column, before one of its cards. */
  function insertAtIn(columnId: string, ids: readonly string[]): number | null {
    const target = drop?.overDock ? drop.column : null;
    if (!target || target.column !== columnId) return null;
    if (!target.before) return ids.length;
    const at = ids.indexOf(target.before);
    return at < 0 ? ids.length : at;
  }

  function within(r: DOMRect | undefined, x: number, y: number): boolean {
    return !!r && r.width > 0 && x >= r.left && x <= r.right && y >= r.top && y <= r.bottom;
  }

  $effect(() => {
    const desktopId = desktop.id;
    return processDrag.registerDock({
      desktopId,
      contains: (x, y) => within(asideEl?.getBoundingClientRect(), x, y),
      indexAt: (y, exceptId) => {
        const mids = [...(asideEl?.querySelectorAll<HTMLElement>('.dock-column [data-sortable-id]') ?? [])]
          .filter((el) => el.dataset.sortableId !== exceptId)
          .map((el) => { const r = el.getBoundingClientRect(); return r.top + r.height / 2; });
        return dropIndex(mids, y);
      },
      columnAt: (x, y, exceptId) => {
        const id = columnBodyAt(x, y)?.dataset.columnId;
        return id ? { column: id, before: beforeAt(id, y, exceptId) } : null;
      }
    });
  });

  /** A docked card carried out over this desktop's content: a release there undocks it, as a click does. */
  function overDesktop(x: number, y: number): boolean {
    if (within(asideEl?.getBoundingClientRect(), x, y)) return false;
    const content = document.querySelector<HTMLElement>(`.desktop-content[data-desktop-id="${CSS.escape(desktop.id)}"]`);
    return within(content?.getBoundingClientRect(), x, y);
  }

  function dropOutside(id: string) {
    const proc = dockedProcesses.find((p) => p.id === id);
    if (proc) undockToFront(proc);
  }

  // A drag still in flight when this unmounts would strand two window listeners.
  $effect(() => () => stopDrag?.());

</script>

<aside
  bind:this={asideEl}
  class="dock-sidebar"
  class:hidden={away}
  class:collapsed={narrow}
  class:resizing
  class:drop-ready={!!drop}
  class:drop-only={dropOnly}
  class:drop-target={!!drop?.overDock}
  data-testid="dock-sidebar"
  data-drop-target={drop?.overDock || undefined}
  aria-label={drop ? 'Dock: release to dock this process here' : 'Dock'}
  aria-hidden={away}
>
  {#if !dropOnly && !noneDrawn}
    <!-- The dock's own controls, over all of it: each column's head speaks only for that column. -->
    <div class="dock-bar" class:strip={narrow} class:tight={sole?.column.type === 'compact'} data-testid="dock-bar" data-sole={sole ? '' : undefined}>
      {#if !narrow}
        {#if sole?.column.type === 'compact'}
          <!-- An icon wide: the count alone; what it is, is in the tooltip and the menu. -->
          <span class="dock-count bar-fill" title="{columnName(sole.column, 0)}: {sole.processes.length} docked">{sole.processes.length}</span>
        {:else if sole}
          <span class="dock-title">{columnName(sole.column, 0)}</span>
          <span class="dock-count" title="{sole.processes.length} docked here">{sole.processes.length}</span>
        {:else}
          <span class="dock-title">Dock</span>
        {/if}
        <button type="button" class="dock-icon-btn" data-testid="dock-view-menu" aria-haspopup="menu"
          aria-label={`What the dock shows: ${DOCK_VIEW_LABEL[dockStore.view]}`}
          title={`Shows: ${DOCK_VIEW_LABEL[dockStore.view]}`} onclick={openDockMenu}>⋯</button>
      {/if}
      <button type="button" class="dock-icon-btn dock-collapse" data-testid="dock-collapse"
        title={narrow ? 'Expand the dock' : 'Collapse the whole dock to a strip'}
        aria-label={narrow ? 'Expand dock' : 'Collapse dock'} aria-expanded={!narrow}
        onclick={() => dockStore.setCollapsed(!dockStore.collapsed)}>{narrow ? '«' : '»'}</button>
      {#if !narrow}
        <!-- Put the whole dock away. It stays away — across a reload and whatever arrives — until you ask for it:
             the status bar's ⋯ menu, Ctrl+Shift+F, or docking something yourself. -->
        <button type="button" class="dock-icon-btn dock-hide" data-testid="dock-hide"
          title="Hide the dock, all of it (⋯ > Show the dock in the status bar, or Ctrl+Shift+F, brings it back)"
          aria-label="Hide dock" onclick={() => dockStore.hide()}>{@render cross()}</button>
      {/if}
    </div>
  {/if}
  <!-- Docked cards sort by dragging (the whole card, or its handle) or Alt+Up/Down, and move between
       columns by dragging across or from their ⋯ menu. The arrows, Home/End, Enter, Delete and Esc
       are the dock's key context (onDockKey). -->
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div class="dock-columns" data-testid="dock-columns" onkeydown={onDockKey} onfocusin={onDockFocusIn}>
    {#if dockedProcesses.length > 0}
      <span class="sr-only" id="dock-keys-{desktop.id}">Arrow keys move between docked processes, Enter brings one back,
        Delete shuts it down, Escape goes back. The menu key opens a card's menu, which moves it to another column.</span>
    {/if}
    {#each byColumn as { column, processes, stored }, ci (column.id)}
      {@const collapsedCol = columnCollapsed(column)}
      {@const ids = processes.map((p) => p.id)}
      <section
        class="dock-column"
        data-testid="dock-column"
        data-column-id={column.id}
        data-column-type={column.type}
        class:collapsed={collapsedCol}
        class:drag-over={dragOverColumn === column.id || (drop?.overDock && drop.column?.column === column.id)}
        aria-label="{columnName(column, ci)} column, {processes.length} docked"
        style:width="{collapsedCol ? DOCK_COLUMN_COLLAPSED_WIDTH : dockStore.columnWidth(column)}px"
      >
        {#if !collapsedCol}
          <!-- svelte-ignore a11y_no_static_element_interactions -->
          <div
            class="dock-resize-handle"
            data-testid="dock-column-resize"
            onpointerdown={(e) => startColumnResize(e, column)}
            ondblclick={() => dockStore.resetColumnWidth(column)}
            title="Drag to resize · double-click to reset"
          ></div>
        {/if}
        {#if !sole}
        <div class="dock-column-head">
          {#if !collapsedCol}
            <!-- A compact column is an icon wide: its name is in the tooltip and the menu, not the head. -->
            <span class="dock-title" title="{columnName(column, ci)} column">{column.type === 'compact' ? '' : columnName(column, ci)}</span>
            <span class="dock-count" title="{processes.length} docked here">{processes.length}</span>
            <button type="button" class="dock-icon-btn" data-testid="dock-column-menu"
              aria-label="{columnName(column, ci)} column menu" aria-haspopup="menu"
              title="Column type, add or remove a column"
              onclick={(e) => openColumnMenu(e, column, ci)}>⋯</button>
          {/if}
          {#if collapsedCol && !narrow}
            <button type="button" class="dock-icon-btn dock-column-collapse" data-testid="dock-column-collapse"
              title="Expand this column" aria-label={`Expand ${columnName(column, ci)} column`}
              onclick={() => toggleColumn(column)}>‹</button>
          {/if}
          {#if !narrow}
            <!-- This column only: it takes no room, and nothing in it moves or ends. The status bar brings it back. -->
            <button type="button" class="dock-icon-btn" data-testid="dock-column-hide"
              title="Hide this column: its terminals keep running, and the status bar brings it back"
              aria-label={`Hide ${columnName(column, ci)} column`}
              onclick={() => dockStore.hideColumn(desktop.id, column.id)}>{@render cross()}</button>
          {/if}
        </div>
        {/if}
        <div class="dock-column-body">
          <SortableList
            items={processes}
            key={(p) => p.id}
            onReorder={(moved) => {
              const order = storedOrder(stored, ids, moved);
              dockStore.reorder(desktop.id, [...order, ...dockStore.dockedFor(desktop.id).filter((id) => !order.includes(id))]);
            }}
            showHandle={!collapsedCol && column.type === 'preview'}
            handleTestId="dock-drag-handle"
            label="{columnName(column, ci)} column"
            gap="6px"
            outside={outsideColumn(column.id)}
            onDropOutside={dropTileOutside}
            onDragMove={(at) => { dragOverColumn = at ? (columnBodyAt(at.x, at.y)?.dataset.columnId ?? null) : null; }}
            insertAt={insertAtIn(column.id, ids)}
          >
            {#snippet item(proc, meta)}
              {#if column.type === 'compact' && !collapsedCol}
                <DockIcon
                  process={proc}
                  twin={twins.get(proc.id)}
                  besidePanels={besidePanels.has(proc.id)}
                  desktopName={desktop.name}
                  dragging={meta.dragging}
                  isForeground={desktop.foregroundProcessId === proc.id}
                  executing={desktopStore.isProcessExecuting(proc.id)}
                  hasError={desktopStore.hasProcessError(proc.id)}
                  tabIndex={proc.id === tabStop ? 0 : -1}
                  describedBy="dock-keys-{desktop.id}"
                  onUndock={() => undockToFront(proc)}
                  menuItems={() => tileMenu(proc)}
                  chat={chatOf(proc)}
                />
              {:else}
                <DockCard
                  process={proc}
                  twin={twins.get(proc.id)}
                  besidePanels={besidePanels.has(proc.id)}
                  desktopName={desktop.name}
                  dragging={meta.dragging}
                  isForeground={desktop.foregroundProcessId === proc.id}
                  executing={desktopStore.isProcessExecuting(proc.id)}
                  hasError={desktopStore.hasProcessError(proc.id)}
                  collapsed={collapsedCol}
                  tabIndex={proc.id === tabStop ? 0 : -1}
                  describedBy="dock-keys-{desktop.id}"
                  onUndock={() => undockToFront(proc)}
                  {...clearFor(proc.id)}
                  onShutdown={() => shutDown(proc)}
                  screen="scaled"
                  menuItems={() => tileMenu(proc)}
                  chat={chatOf(proc)}
                />
              {/if}
            {/snippet}
          </SortableList>
          {#if processes.length === 0 && !collapsedCol}
            <div class="drop-hint" data-testid="dock-drop-hint" class:active={!!drop}>
              {drop ? 'Release to dock it here' : 'Drag a terminal here, or use a card\'s ⋯ menu'}
            </div>
          {/if}
        </div>
      </section>
    {/each}

    <!-- The Background column: work out of the way that is not a docked terminal. Mounted always
         (the lists subscribe in onMount). Empty, it takes no room. Holding something, it is as the user left it: in full,
         a strip with a count, or hidden and counted in the status bar. It comes and goes only once that has settled
         (BACKGROUND_SETTLE_MS): a terminal going back into the CLI flow is an Unplaced row for a moment, and following
         that dropped the column in and out and reflowed the desktop. -->
    <section
      class="dock-column dock-background"
      data-testid="dock-background"
      data-mode={backgroundMode}
      data-drawn={backgroundDrawn && !narrow ? '' : undefined}
      class:hidden-section={narrow || !backgroundDrawn}
      class:collapsed={backgroundMode === 'collapsed'}
      aria-label="Background work, {backgroundItems} {backgroundItems === 1 ? 'item' : 'items'}"
      style:width="{backgroundMode === 'collapsed' ? DOCK_COLUMN_COLLAPSED_WIDTH : dockStore.width}px"
    >
      <div class="dock-column-head">
        {#if backgroundMode === 'collapsed'}
          <button type="button" class="dock-icon-btn" data-testid="dock-background-expand"
            aria-label="Expand the Background column, {backgroundItems} {backgroundItems === 1 ? 'item' : 'items'}"
            onclick={() => dockStore.setBackgroundColumn('shown')}>‹</button>
          {#if backgroundItems > 0}
            <span class="dock-background-badge" data-testid="dock-background-badge" aria-hidden="true">{backgroundItems}</span>
          {/if}
          <button type="button" class="dock-icon-btn" data-testid="dock-background-hide"
            aria-label="Hide the Background column (the status bar brings it back)"
            title="Hide: what runs here keeps running, and the status bar brings it back"
            onclick={() => dockStore.setBackgroundColumn('hidden')}>{@render cross()}</button>
        {:else}
        <span class="dock-title">Background</span>
        {#if backgroundCount > 0}
          <button type="button" class="dock-action" onclick={clearAll}
            title="Clear finished background commands and jobs">Clear</button>
          {#if processRunning > 0 || jobRunning > 0}
            <button type="button" class="dock-action" onclick={stopAll}
              title="Stop running background commands and jobs">Stop</button>
          {/if}
        {/if}
        <button type="button" class="dock-icon-btn" data-testid="dock-background-collapse"
          aria-label="Collapse the Background column to a strip"
          onclick={() => dockStore.setBackgroundColumn('collapsed')}>›</button>
        <button type="button" class="dock-icon-btn" data-testid="dock-background-hide"
          aria-label="Hide the Background column (the status bar's ⋯ menu brings it back)"
          onclick={() => dockStore.setBackgroundColumn('hidden')}>×</button>
        {/if}
      </div>
      <div class="dock-column-body">
        <TaskPanel desktopId={desktop.id} />

        {#if unplacedCount > 0}
          <!-- Terminals running on a connected host that no desktop shows. Show puts one on this
               desktop; from there it docks into any column like any other terminal. -->
          <section class="dock-unplaced" aria-label="Unplaced terminals" data-testid="dock-unplaced">
            <div class="unplaced-title" title="Running, but no desktop shows them">Unplaced</div>
            {#each unplacedHosts as host (host.key)}
              {#each host.processes as p (p.processId)}
                {@const reachable = canReach(p, host)}
                <div class="unplaced-row" data-testid="unplaced-row" data-process-id={p.processId}>
                  <StateRing state={unplacedRing(p)} announce={false} />
                  <div class="unplaced-text">
                    <span class="unplaced-name" title={[p.command, ...(p.args ?? [])].join(' ')}>{unplacedLabel(p)}</span>
                    {#if host.uri}<span class="unplaced-host" title={hostTitleOf(host.key, host.label)}>{hostLabelOf(host.key, host.label)}</span>{/if}
                  </div>
                  {#if p.usePty}
                    <button type="button" class="dock-action" disabled={!reachable} onclick={() => showHere(p, host)}
                      title={reachable ? 'Show it as a pane on this desktop' : 'Open a terminal on its host first'}>Show</button>
                  {/if}
                  <button type="button" class="dock-action" disabled={!reachable} onclick={() => endUnplaced(p, host)}
                    title={reachable ? 'End it' : 'Open a terminal on its host first'}>End</button>
                </div>
              {/each}
            {/each}
          </section>
        {/if}

        <div class="dock-section">
          <BackgroundProcessList
            bind:this={processListRef}
            {expandedSection}
            onExpandSection={(sec) => { expandedSection = sec; }}
            onCountChange={(r, t) => { processRunning = r; processTotal = t; }}
          />
          <BackgroundJobList
            bind:this={jobListRef}
            {expandedSection}
            onExpandSection={(sec) => { expandedSection = sec; }}
            onCountChange={(r, t) => { jobRunning = r; jobTotal = t; }}
          />
        </div>
      </div>
    </section>
  </div>
</aside>

{#snippet cross()}
  <svg viewBox="0 0 16 16" width="12" height="12" aria-hidden="true" focusable="false">
    <path d="M4 4l8 8M12 4l-8 8" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
  </svg>
{/snippet}

{#if columnMenuAt}
  <ContextMenu items={columnMenuAt.items} x={columnMenuAt.x} y={columnMenuAt.y} label={columnMenuAt.label}
    onClose={() => { columnMenuAt = null; }} />
{/if}

<style>
  /* The dock sits in the content area beside the desktop's tiles and takes its width from them, like
     a split: its columns side by side, each as wide as its type (and the user's resize) says. On a
     narrow window (a tablet) it never takes more than most of the row; past that it scrolls sideways. */
  .dock-sidebar {
    position: relative;
    flex-shrink: 0;
    display: flex;
    flex-direction: column;
    max-width: min(75%, calc(100vw - 260px));
    min-height: 0;
    background-color: var(--bg-secondary);
    border-left: 1px solid var(--border-color);
    overflow-x: auto;
    overflow-y: hidden;
  }

  .dock-sidebar.hidden { display: none; }

  /* Out only for a drop: the Background column has nothing to take. */
  .dock-sidebar.drop-only .dock-background { display: none; }

  /* A process carried over the dock: a static accent edge says a release docks it. */
  .dock-sidebar.drop-target {
    box-shadow: inset 0 0 0 2px var(--accent, #4a9eff);
  }

  /* As wide as the columns under it, never wider: it must not hold the dock open. */
  .dock-bar {
    flex: none;
    position: sticky;
    left: 0;
    width: 0;
    min-width: 100%;
    box-sizing: border-box;
    display: flex;
    align-items: center;
    gap: 2px;
    padding: 2px 4px 2px 8px;
    border-bottom: 1px solid var(--border-color);
  }
  .dock-bar .dock-title { flex: 1 1 0; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .dock-bar .bar-fill { flex: 1 1 0; min-width: 0; overflow: hidden; }
  /* An icon column may be no wider than its three buttons. */
  .dock-bar.tight { padding: 2px; }
  .dock-bar.strip { justify-content: center; padding: 2px; }

  .dock-columns {
    display: flex;
    flex-direction: row;
    min-height: 0;
    flex: 1;
  }

  .dock-column {
    position: relative;
    flex-shrink: 0;
    display: flex;
    flex-direction: column;
    min-height: 0;
    border-right: 1px solid var(--border-color);
  }

  .dock-column:last-child { border-right: none; }

  .dock-column.drag-over {
    background-color: color-mix(in srgb, var(--accent, #4a9eff) 10%, var(--bg-secondary));
    box-shadow: inset 0 0 0 1px var(--accent, #4a9eff);
  }

  .dock-sidebar.resizing .dock-column { transition: none; }

  .dock-background.hidden-section { display: none; }
  /* A strip: its head only. The body stays mounted (its lists report the count), just not drawn. */
  .dock-background.collapsed .dock-column-body { display: none; }

  .dock-background-badge {
    font-size: 10px;
    min-width: 16px;
    padding: 0 4px;
    border-radius: 8px;
    text-align: center;
    background: var(--accent, #4a9eff);
    color: var(--bg-primary, #fff);
  }

  .drop-hint {
    margin: 4px;
    padding: 12px 6px;
    border: 1px dashed var(--border-color);
    border-radius: 4px;
    text-align: center;
    font-size: 11px;
    color: var(--fg-muted);
  }

  .drop-hint.active { border-color: var(--accent, #4a9eff); color: inherit; }

  .dock-resize-handle {
    position: absolute;
    left: 0;
    top: 0;
    bottom: 0;
    width: 6px;
    cursor: ew-resize;
    z-index: 5;
    touch-action: none;
  }

  .dock-resize-handle:hover {
    background-color: var(--accent, #4a9eff);
    opacity: 0.5;
  }

  .dock-column-head {
    display: flex;
    flex-wrap: wrap; /* a compact column's buttons wrap rather than overflow its icon width */
    align-items: center;
    gap: 4px;
    padding: 4px 6px 4px 8px;
    border-bottom: 1px solid var(--border-color);
    min-height: 26px;
    box-sizing: border-box;
  }

  .dock-column.collapsed .dock-column-head {
    flex-direction: column;
    padding: 4px 2px;
  }

  .dock-title {
    font-size: 11px;
    text-transform: uppercase;
    letter-spacing: 0.04em;
    opacity: 0.7;
    flex: 1;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    min-width: 0;
  }

  .dock-count {
    font-size: 10px;
    opacity: 0.6;
  }

  .dock-icon-btn {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    background: none;
    border: 1px solid transparent;
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
    opacity: 0.75;
    font-size: 12px;
    padding: 1px 4px;
    min-width: 22px;
    min-height: 22px;
    line-height: 1;
  }

  .dock-icon-btn:hover,
  .dock-icon-btn:focus-visible {
    opacity: 1;
    border-color: var(--border-color);
  }

  /* The grip is for a hand that is about to move a card: there while the pointer or the keyboard is on the card. */
  @media (hover: hover) {
    .dock-column-body :global(.sortable-handle) { opacity: 0; }
    .dock-column-body :global(.sortable-item:hover .sortable-handle),
    .dock-column-body :global(.sortable-item:focus-within .sortable-handle) { opacity: 1; }
  }

  .dock-column-body {
    display: flex;
    flex-direction: column;
    gap: 4px;
    padding: 6px;
    overflow-y: auto;
    overflow-x: hidden;
    flex: 1;
    min-height: 0;
  }

  .dock-column.collapsed .dock-column-body { padding: 4px 2px; }

  .dock-action {
    background: none;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
    font-size: 10px;
    padding: 1px 6px;
    opacity: 0.8;
  }

  .dock-action:disabled {
    opacity: 0.4;
    cursor: default;
  }

  .dock-action:hover {
    opacity: 1;
    background-color: var(--bg-hover, rgba(255, 255, 255, 0.06));
  }

  .dock-unplaced {
    border-top: 1px solid var(--border-color);
    padding: 6px 4px;
  }

  .unplaced-title {
    font-size: 10px;
    text-transform: uppercase;
    letter-spacing: 0.05em;
    color: var(--fg-muted);
    padding: 0 4px 4px;
  }

  .unplaced-row {
    position: relative; /* the row's StateRing is drawn around the row, never the whole dock */
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 3px 4px;
    border-radius: 4px;
  }

  .unplaced-text {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
  }

  .unplaced-name {
    font-size: 12px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .unplaced-host {
    font-size: 10px;
    color: var(--fg-muted);
  }

  .sr-only {
    position: absolute;
    width: 1px;
    height: 1px;
    padding: 0;
    margin: -1px;
    overflow: hidden;
    clip: rect(0, 0, 0, 0);
    white-space: nowrap;
    border: 0;
  }
</style>
