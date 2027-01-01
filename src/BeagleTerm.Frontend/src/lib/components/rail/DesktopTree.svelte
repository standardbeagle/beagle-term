<script lang="ts">
  /**
   * The Desktops lens's "Open desktops" tree (spec v11 §4.1, §5.1, §5.3): one level-1 row per
   * open desktop, and under an expanded one its children — processes, terminals and turns, agent
   * chats, tasks — as level-2 rows, from the rail graph.
   *
   * Owns the rail's keys for this tree (the `rail` context): one roving tab stop, arrows, expand
   * and collapse, open-and-go / open-and-stay, and Rule 1 — a destructive key acts on the focused
   * row's own type or does nothing, never on "the active desktop". The window's capture listener (window-keys.ts)
   * yields to this handler (`routeRailKey`). Expansion and the focused row live in `railStore`, not
   * the DOM, so they survive a collapse of the rail and a lens switch (no-dom-state).
   *
   * Keeps every contract the E2E suite reads (§9.1): the tree element is still `.tab-bar`, and
   * only desktop rows are `.tab` — `.tab-bar .tab` counts desktops.
   */
  import { flushSync, tick, untrack } from 'svelte';
  import { SvelteSet } from 'svelte/reactivity';
  import { dropIndex, moveTo } from '$lib/utils/drag-sort';
  import { listSlide } from '$lib/utils/list-slide.svelte';
  import { DRAG_INTERACTIVE, SETTLE_MS, startPointerDrag } from '$lib/utils/pointer-drag';
  import { processDrag } from '$lib/stores/process-drag-live';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { environmentStore } from '$lib/stores/environment.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { endingOf } from '$lib/stores/desktop-shared';
  import { sessionStore } from '$lib/stores/session.svelte';
  import { attentionStore } from '$lib/stores/attention.svelte';
  import { openDesktop, openNode } from '$lib/utils/rail-open';
  import { messagesMenuItem, terminalIdsOf } from '$lib/stores/terminal-marks';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { keybindingsStore, type RailAction } from '$lib/stores/keybindings.svelte';
  import { desktopRowKey, hostNoteRowKey, moreRowKey, railClock, railGraph, railStore } from '$lib/stores/rail.svelte';
  import { managerConnectionKey } from '$lib/utils/connection';
  import { hostComputerOf, hostTitleOf, isThisComputer, labelIsSystemName, parseSshKey } from '$lib/utils/host-name';
  import { desktopHomeHostKey } from '$lib/stores/desktop-home';
  import { processLineOf, processStateLine, terminalLineOf, terminalPlace } from '$lib/stores/process-identity';
  import { humanClock } from '$lib/stores/human-clock.svelte';
  import { stateLine, tellApart, type ProcessLine, type StateLine } from '$lib/utils/process-line';
  import { exitWords, outcomeAlerts } from '$lib/utils/run-outcome';
  import { oneLineRows, ownNameLines, railRoom, secondLinePx, type FitRow, type RailRoom } from '$lib/utils/rail-fit';
  import { typographyStore } from '$lib/theme/typography.svelte';
  import { together } from '$lib/utils/list-order';
  import type { ActivityState } from '$lib/utils/activity-state';
  import { copyText } from '$lib/utils/terminal-copy';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import PlaceCard from '../PlaceCard.svelte';
  import { collapseHome, isCaseInsensitivePlatform } from '$lib/utils/path-display';
  import { desktopConnectionIndicator } from '$lib/utils/desktop-aggregate';
  import { nodeProcessId, visibleChildren, workFocusOf, type RailNode } from '$lib/utils/rail-nodes';
  import { RAIL_KEYS_ATTR, isTextEntry, recoverFocus } from '$lib/utils/rail-keys';
  import type { Desktop, DesktopProcess } from '$lib/types/desktop';
  import DesktopRow, { type DesktopRowHost } from './DesktopRow.svelte';
  import { liveUpgradeStore } from '$lib/stores/live-upgrade.svelte';
  import { connectionStore, formatFailureReason, processConnectionKey } from '$lib/stores/connection.svelte';
  import NodeRow from './NodeRow.svelte';
  import HostNoteRow from './HostNoteRow.svelte';
  import { asksFirst,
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
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { desktopProjectLead, type ProjectLead } from '$lib/utils/desktop-project-lead';
  import { desktopBadges } from '$lib/terminal/activity-badges';
  import { agentProcesses } from '$lib/stores/agent-processes.svelte';
  import { clearActionFor } from '$lib/stores/process-clear';
  import EndedTileActions from '../EndedTileActions.svelte';
  import { consoleLinkWord, isConsole } from '$lib/stores/console-identity';
  import { buildProcessMenu } from '$lib/utils/process-menu';
  import { closeActFor, endProcess, processMenuFacts } from '$lib/stores/process-close';
  import { actionContextItems, actionRoute } from '$lib/stores/ui-actions-wiring';

  interface Props {
    collapsed: boolean;
    renamingDesktopId: string | null;
    onRenameRequest: (desktopId: string | null) => void;
    onDesktopMenu: (e: MouseEvent, desktopId: string) => void;
    /** Put focus on the work surface of the desktop just opened (Rule 3). */
    /** `restore`: a desktop was opened (not one of its processes): back to where focus was on it. */
    onFocusWork?: (opts?: { restore?: boolean; executionId?: string }) => void;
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
  const overlayManager: ReturnType<typeof getOverlayManager> | undefined = (() => {
    try {
      return getOverlayManager();
    } catch {
      return undefined;
    }
  })();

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

  /** How a program's row reads (process-line.ts); null for a row that is no program (a task, a command's turn). */
  function lineOf(desktop: Desktop, node: RailNode): ProcessLine | null {
    const id = nodeProcessId(node);
    const proc = id ? desktop.processes.find((p) => p.id === id) : undefined;
    if (node.kind === 'process' && proc) return processLineOf(proc);
    if (node.kind === 'agent' && proc?.type === 'agent') return processLineOf(proc, overlayManager?.overlayStates.get(desktop.id)?.chatForProcess(proc.id));
    if (node.kind === 'terminal' && node.pty && node.activityId) return terminalLineOf(node.activityId, node.title);
    return null;
  }

  /** The row's own status in the lists' vocabulary: what it needs, what it lost, or what it is doing and for how long. */
  function stateOf(desktop: Desktop, node: RailNode, now: number): StateLine | null {
    const lost = node.status === 'lost' ? 'lost' : node.status === 'unverified' ? "can't verify" : node.status === 'failed' ? 'failed' : null;
    if (lost) return { word: lost, tone: node.status === 'unverified' ? 'warn' : 'err' };
    if (node.status === 'exited') {
      const proc = desktop.processes.find((p) => p.id === nodeProcessId(node));
      return { word: exitWords(proc?.exitCode, proc?.exitOutcome), tone: outcomeAlerts(proc?.exitOutcome) ? 'err' : 'quiet' };
    }
    const state: ActivityState = node.status === 'needs' ? 'needs-input' : node.status === 'working' ? 'working' : node.status === 'disconnected' ? 'disconnected' : 'ready';
    const proc = desktop.processes.find((p) => p.id === nodeProcessId(node));
    const link = isConsole(proc) && state === 'ready' ? consoleLinkWord(proc!) : null;
    if (link) return { word: link, tone: 'quiet' };
    if (proc?.type === 'powershell') return state === 'ready' ? null : { word: state === 'needs-input' ? 'needs you' : state, tone: state === 'needs-input' ? 'needs' : 'quiet' };
    if (proc) return processStateLine(proc, state, now);
    const id = 'activityId' in node ? node.activityId ?? undefined : undefined;
    const daemon = processActivity.get(id);
    return stateLine({ state, now, why: daemon?.why, turnStartedAt: daemon?.turnStartedAt, since: processActivity.statusCell(id)?.since, silent: !daemon?.agent });
  }

  /** The list's own padding under its last row (`.sidebar-panel`). */
  const LIST_END_PX = 6;

  interface TreeRow { node: RailNode; line: ProcessLine | null; twin?: string }

  /**
   * The order they are drawn in: the desktop's console first, then the rest in the desktop's own order with those of one
   * project together. What a row is doing is no part of it: a click or a state change marks a row and moves none.
   */
  function arrange(desktop: Desktop, nodes: readonly RailNode[]): TreeRow[] {
    const lines = nodes.map((node) => ({ key: node.key as string, node, line: lineOf(desktop, node) }));
    const twins = tellApart(lines.flatMap((l) => (l.line ? [{ key: l.key, line: l.line }] : [])));
    const isCli = (n: RailNode) => n.kind === 'process' && isConsole(desktop.processes.find((p) => p.id === n.processId));
    const group = (l: (typeof lines)[number]) => (l.line?.leadIsProject ? l.line.lead : null);
    const cli = lines.filter((l) => isCli(l.node));
    const rest = together(lines.filter((l) => !isCli(l.node)), group);
    return [...cli, ...rest].map((l) => ({ node: l.node, line: l.line, twin: twins.get(l.key) }));
  }

  const agentIn = (node: RailNode) => ('activityId' in node && node.activityId ? processActivity.get(node.activityId)?.agent ?? null : null);

  /** The agent most of these rows run: it goes without saying, and only another one is named on its row. */
  function usualAgentOf(nodes: readonly RailNode[]): string | null {
    const count = new Map<string, number>();
    for (const n of nodes) { const a = agentIn(n); if (a) count.set(a, (count.get(a) ?? 0) + 1); }
    return [...count].sort((a, b) => b[1] - a[1])[0]?.[0] ?? null;
  }

  const sayAgent = (node: RailNode, usual: string | null) => usual !== null && agentIn(node) !== usual;

  /** What each desktop shows under it right now: nothing unless expanded on a wide rail. */
  const children = $derived.by(() => {
    const out = new Map<string, { notes: NoteRow[]; shown: RailNode[]; rows: TreeRow[]; hidden: number; late: readonly string[]; usualAgent: string | null }>();
    if (collapsed) return out;
    for (const d of desktopStore.desktops) {
      if (!railStore.isExpanded(d.id)) continue;
      const nodes = graph.nodesOf(d.id);
      const page = railStore.isShowingAll(d.id) ? { shown: nodes, hidden: 0, late: [] } : visibleChildren(nodes, railStore.keptLate(d.id));
      const arranged = arrange(d, page.shown);
      out.set(d.id, { notes: notesOf(d.id), shown: arranged.map((r) => r.node), rows: arranged, hidden: page.hidden, late: page.late, usualAgent: usualAgentOf(page.shown) });
    }
    return out;
  });

  // ── One line or two (rail-fit.ts) ─────────────────────────────────────────────────────────────────────────────────
  let oneLine = $state.raw<ReadonlySet<string>>(new Set());
  let listHeight = $state(0);
  let listWidth = $state(0);
  const textPx = $derived(typographyStore.current.uiSize);
  const room = $derived<RailRoom>(listWidth > 0 ? railRoom(listWidth, textPx) : 'all');
  const ownLines = $derived(ownNameLines(listWidth, textPx));
  const scrollerOf = (el: HTMLElement | undefined) => el?.closest<HTMLElement>('.sidebar-panel') ?? null;

  $effect(() => {
    const scroller = scrollerOf(treeEl);
    if (!scroller || typeof ResizeObserver === 'undefined') return;
    const watch = new ResizeObserver(() => { listHeight = scroller.clientHeight; listWidth = scroller.offsetWidth; });
    watch.observe(scroller);
    return () => watch.disconnect();
  });

  /** The rows that hold a line for where they work, though they have no title for it (NodeRow). Kept while their desktop is folded. */
  const holding = new SvelteSet<string>();
  const hasSecondLine = (r: TreeRow) => !!r.line && (!!r.line.about || !!r.line.branch || !!r.twin || holding.has(r.node.key));

  /** The rows with a second line to give, and everything else in the list, by key alone: a state is not in it. */
  const fitKeys = $derived([...children].flatMap(([id, c]) =>
    [id, ...c.notes.map((n) => n.key), ...c.rows.map((r) => (hasSecondLine(r) ? `${r.node.key}+` : r.node.key))]).sort().join('\n'));

  /** Fits the rows to the list's height when one comes or goes, or the height, the room or the text size changes, and at no other time. */
  $effect(() => {
    void fitKeys;
    const secondLine = secondLinePx(textPx);
    // In a narrow list the second line is the name's when it needs it: the list scrolls instead.
    if (room !== 'all') { oneLine = new Set(); return; }
    const available = listHeight;
    untrack(() => {
      if (!treeEl || available <= 0) return;
      const rows: FitRow[] = [...children.values()].flatMap((c) => c.rows)
        .filter(hasSecondLine)
        .map(({ node }) => ({ key: node.key, needs: node.status === 'needs', idleSince: idleSince(node) }));
      const content = document.createRange();
      content.selectNodeContents(scrollerOf(treeEl)!);
      const full = content.getBoundingClientRect().height + secondLine * rows.filter((r) => oneLine.has(r.key)).length;
      oneLine = oneLineRows(rows, full, available - LIST_END_PX, secondLine);
    });
  });

  function idleSince(node: RailNode): number | undefined {
    if (node.status !== 'quiet' || !('activityId' in node) || !node.activityId) return undefined;
    return processActivity.get(node.activityId)?.why?.ageFrom ?? processActivity.statusCell(node.activityId)?.since;
  }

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
    const releases = [railClock.acquire(), humanClock.acquire()];
    return () => { for (const release of releases) release(); };
  });

  // --- Focus -------------------------------------------------------------------------------------

  /** Focus was in this tree and has not left it for somewhere else. */
  let focusInTree = $state(false);
  let pointerInTree = $state(false);

  // A row past the tenth that was shown because it needed the user stays when it no longer does: it goes only once the
  // user has left its desktop and is not in the list, so no row leaves from under the pointer or the keyboard.
  $effect(() => {
    const inList = focusInTree || pointerInTree;
    const active = desktopStore.activeDesktopId;
    for (const d of desktopStore.desktops) {
      const late = children.get(d.id)?.late ?? [];
      untrack(() => {
        if (inList || d.id === active) railStore.keepLate(d.id, late);
        else railStore.letLateGo(d.id);
      });
    }
  });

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
    if (go) onFocusWork?.({ restore: true });
  }

  function activateNode(node: RailNode, go: boolean) {
    // A chat asks for focus as it is selected; open-and-stay takes it straight back below.
    openNode(node.activate, overlayManager);
    if (go) {
      if (node.activate.to !== 'chat') onFocusWork?.(workFocusOf(node.activate));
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
      confirm: (message) => confirm(message),
      diagnose: (uri) => onDiagnose?.(uri),
      newDesktop: (uri) => hostDesktopsStore.createOn(uri)
    });
  }

  /** A host note's acts as a menu: the pointer's way to the ones Enter does not perform. */
  function hostMenuItems(desktopId: string, hostKey: string, note: HostNote): ContextMenuItem[] {
    const acts: ContextMenuItem[] = note.acts.map((a) => ({
      label: a.label,
      disabled: a.disabled,
      action: () => hostAct(desktopId, hostKey, a.act)
    }));
    // The host's own actions, the ones scripts added for it (docs/features/ui-actions.md).
    const route = actionRoute(hostKey);
    const actions = route ? actionContextItems({ sessionManagerId: route, target: 'host' }) : [];
    return acts.length ? [...acts, ...actions] : actions.map((i) => ({ ...i, separatorBefore: false }));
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
   * The place card opened from a row's menu (`Location…`, Decision 2): the same card as the tile's `⋯ → Location…`,
   * anchored at the row. Its facts are read live, so the card follows the terminal while it is open.
   */
  let placeCardFor = $state<{ desktopId: string; processId: string; rowKey: string } | null>(null);
  const placeCard = $derived.by(() => {
    if (!placeCardFor) return null;
    const proc = desktopStore.desktops.find((d) => d.id === placeCardFor!.desktopId)?.processes.find((p) => p.id === placeCardFor!.processId);
    const anchor = rowEl(placeCardFor.rowKey);
    if (!proc || !anchor) return null;
    return { proc, anchor, place: terminalPlace(proc), hostLine: hostLabelOf(processConnectionKey(proc)) };
  });

  async function copyPlacePath(path: string | null) {
    if (!path) return;
    const ok = await copyText(path);
    notificationStore.showToast(ok ? 'Copied path' : 'Could not copy the path', ok ? path : '', ok ? 'info' : 'warning');
  }

  /**
   * The desktop process a child row presents: a process row's own, or the agent process a chat
   * row is the view of. A chat that is not a desktop process (an overlay chat) and a terminal
   * block inside a shell present none, and get no process menu.
   */
  function processOf(desktopId: string, node: RailNode): string | undefined {
    const id = nodeProcessId(node);
    if (!id) return undefined;
    const proc = desktopStore.desktops.find((d) => d.id === desktopId)?.processes.find((p) => p.id === id);
    if (!proc) return undefined;
    // A chat row presents its process only when that process IS the chat.
    return node.kind === 'agent' && proc.type !== 'agent' ? undefined : id;
  }

  /** Middle-click on a row: the same Close its menu offers (process-close.ts — asks before ending running work). */
  function closeProcess(desktopId: string, processId: string) {
    closeActFor(desktopId, processId)?.run();
  }

  function processMenuItems(desktopId: string, node: RailNode, processId: string): ContextMenuItem[] {
    const proc = desktopStore.desktops.find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId);
    const facts = processMenuFacts(desktopId, processId);
    if (!proc || !facts) return [];
    const docked = facts.docked;
    const clear = clearActionFor(desktopId, processId);
    return buildProcessMenu(
      facts,
      {
        rename: () => { renamingKey = node.key; },
        location: () => { placeCardFor = { desktopId, processId, rowKey: node.key }; },
        toggleDock: () => {
          // A docked terminal goes back into the main panel when it can (inline-pty-dock.ts).
          if (docked && desktopStore.canMergeTerminal(desktopId, processId)) {
            const outcome = desktopStore.mergeTerminal(desktopId, processId);
            if (outcome.ok) { openNode({ to: 'process', desktopId, processId: outcome.processId }); return; }
          }
          if (!docked) { desktopStore.dockProcess(desktopId, processId); return; }
          dockStore.undock(desktopId, processId);
          // Restoring brings it forward too: back on the desktop but out of sight reads as nothing.
          openNode({ to: 'process', desktopId, processId });
        },
        detach: () => {
          if (!proc.sessionManagerId) return;
          void sessionManagerStore.disconnect(proc.sessionManagerId, endingOf(desktopId, proc), { keepTerminal: true }).then(({ retained }) => {
            // Detach ends no work, so a session with work in it stays, and this tab on it. Said, or the press reads as dead.
            if (retained) notificationStore.showToast('Not detached', 'Work in its session may still be running, so it was kept. Close the tab to end it.', 'info');
          });
        },
        clear: () => clear?.run(),
        close: () => { endProcess(desktopId, processId); }
      }
    );
  }

  /** The keyboard's way to a row's unread messages (its mark is the pointer's): the first line of its menu. */
  function mailItems(node: RailNode): ContextMenuItem[] {
    const id = 'activityId' in node ? node.activityId : null;
    return id ? messagesMenuItem([id], node.title, () => rowEl(node.key)) : [];
  }

  /** A desktop's terminals that have no row of their own on screen: folded away, or past "+ n more". */
  function mailIdsOf(desktop: Desktop): string[] {
    const shown = new Set((children.get(desktop.id)?.shown ?? []).map((n) => ('activityId' in n ? n.activityId : null)));
    return desktop.processes.flatMap(terminalIdsOf).filter((id) => !shown.has(id));
  }

  function openProcessMenu(desktopId: string, node: RailNode, at?: { x: number; y: number }) {
    const processId = processOf(desktopId, node);
    const items = [...mailItems(node), ...(processId ? processMenuItems(desktopId, node, processId) : [])];
    if (items.length === 0) return;
    const r = rowEl(node.key)?.getBoundingClientRect();
    onMenu?.(at?.x ?? (r?.left ?? 0) + 24, at?.y ?? r?.bottom ?? 0, items);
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

  /** Enter on a host note: its first act, unless that act is already running; its menu when the user has to choose. */
  function runPrimary(row: Extract<Row, { kind: 'host' }>) {
    if (asksFirst(row.note)) { openHostMenu(row); return; }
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
        else if (row.kind === 'node' && processOf(row.desktopId, row.node) && !(row.node.kind === 'process' && row.node.console)) renamingKey = row.key;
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

  const badgesOf = (processes: readonly DesktopProcess[]) =>
    desktopBadges(processes, (id) => processActivity.telemetryCell(id)?.badges);

  /** The badge's tooltip, with what is wrong when its host failed ("WSL isn't responding — …"). */
  function withFailure(title: string, key: string | undefined): string {
    const cs = key ? connectionStore.getConnectionState(key) : undefined;
    return cs?.state === 'failed' ? `${title} · ${formatFailureReason(cs)}` : title;
  }

  /**
   * Where a desktop runs, said once at the end of its meta line (Decision 3): its HOME machine — the daemon's stored
   * fact, the host of its first terminal (`desktopHomeHostKey`). On a remote home the tag is the host's
   * `connection-badge` (its dot says the connection's state). A desktop at home on this computer that also runs
   * something remote keeps the tag of that remote host, as before: the tag is what says a remote connection is up.
   * Otherwise this computer is named in plain text, never as a connection badge (a local desktop has none).
   */
  /**
   * The project the desktop's row leads with (desktop-project-lead.ts): from the daemon's place of each of its terminals,
   * the foreground first. The host is never offered as one — it is named after the counts, by the host tag.
   */
  function projectLeadOf(desktop: Desktop, alreadySaid: readonly (string | undefined)[]): ProjectLead | null {
    const terminals = graph.nodesOf(desktop.id).flatMap((n) =>
      (n.kind === 'process' || n.kind === 'terminal') && n.activityId
        ? [{ place: processActivity.placeOf(n.activityId), foreground: n.kind === 'process' && n.processId === desktop.foregroundProcessId }]
        : []);
    return desktopProjectLead(terminals, alreadySaid);
  }

  function connectionInfo(desktop: Desktop): { host?: Omit<DesktopRowHost, 'state'>; home?: { label: string; title: string }; color?: string; key?: string } {
    const homeKey = desktopHomeHostKey(desktop);
    const same = (a: string | null | undefined) => !!a && a.trim().toLowerCase() === desktop.name.trim().toLowerCase();
    const remoteHome = !!homeKey && !isThisComputer(homeKey);
    const procs = remoteHome
      ? [...desktop.processes].sort((a, b) => Number(processConnectionKey(b) === homeKey) - Number(processConnectionKey(a) === homeKey))
      : desktop.processes;
    for (const proc of procs) {
      const sm = proc.sessionManagerId ? sessionManagerStore.getSessionManager(proc.sessionManagerId) : undefined;
      const kind = sm?.connectionKind ?? 'local';
      if (kind === 'local') continue;
      // The host by THE host-name rule, never the URI's address; the address is in the tooltip.
      const key = sm ? managerConnectionKey(sm) : undefined;
      const label = key ? hostLabelOf(key, sm?.hostLabel) : sm?.hostLabel ?? '';
      const tip = key ? hostTitleOf(key, sm?.hostLabel) : label;
      const profile = proc.connectionProfileId
        ? sessionStore.profiles.find((p) => p.id === proc.connectionProfileId)
        : undefined;
      // The tag says the host only when the row does not already: a desktop named after its host, this computer, or a
      // host known only by its system name (no alias) shows its status dot, the name in the tooltip.
      const quiet = !!key && (isThisComputer(key) || same(label) || same(hostComputerOf(key, sm?.hostLabel))
        || (!!parseSshKey(key) && labelIsSystemName(key, sm?.hostLabel)));
      return {
        host: { label: label || kind, title: label ? `${kind} ${tip}` : kind, color: profile?.color, quiet },
        color: profile?.color,
        key
      };
    }
    if (!homeKey) return {};
    const label = hostLabelOf(homeKey);
    return same(label) ? {} : { home: { label, title: hostTitleOf(homeKey) } };
  }

  // --- Dragging: desktops reorder, processes move to another desktop ---------------------------
  //
  // The press-to-drag gesture is the one SortableList uses (utils/pointer-drag.ts): a mouse or pen
  // drags after a few pixels, a touch after a short hold, and a press on a row's own controls
  // (chevron, more, close, the rename field) is never a drag. A tree is not a flat list — each
  // desktop is a treeitem followed by its group of children, and both must stay in the tree's ARIA
  // structure — so the tree lays its own rows out and shares the gesture and the placement maths
  // (utils/drag-sort.ts) rather than the list component.
  //
  // - A desktop row drags its whole block (row + children); the others slide aside as it passes
  //   their middles, and release sends ONE `desktop:reorder` (the daemon's LayoutService owns the
  //   order). Ctrl+Up / Ctrl+Down on a focused desktop do the same from the keyboard.
  // - A process row (a process, or a chat that is a desktop process) lifts and follows the pointer;
  //   released over another desktop's block it moves there, still running
  //   (desktopStore.moveProcess, the path tmux join-pane takes: `desktop:addProcess` onto the new
  //   desktop, which the LayoutService treats as a move). Released over the active desktop's dock it
  //   docks there (process-drag.svelte.ts). Released anywhere else it settles back. Processes
  //   are not reordered within a desktop: that order is the daemon's and it has no command for it.

  type DragState =
    | { kind: 'desktop'; id: string; order: string[]; dy: number }
    | { kind: 'process'; key: string; desktopId: string; processId: string; dy: number; target: string | null };

  /** A press on these is the control's own, never a drag (the row buttons are spans, §5.3). */
  const ROW_DRAG_IGNORE = `${DRAG_INTERACTIVE}, .chev, .acts, .activity-badge.pressable, .count-mark`;

  let drag = $state<DragState | null>(null);
  /** The row that was just dropped: it animates home instead of jumping. */
  let settlingKey = $state<string | null>(null);
  let settleTimer: ReturnType<typeof setTimeout> | null = null;
  /** Ends whatever drag or pending press is in flight (also on destroy). */
  let endDrag: (() => void) | null = null;

  /** The desktops in the order they are drawn: the drag's order while a desktop is in hand. */
  const shownDesktops = $derived.by(() => {
    const all = desktopStore.desktops;
    const d = drag;
    if (d?.kind !== 'desktop') return all;
    const byId = new Map(all.map((x) => [x.id, x] as const));
    // A desktop that arrived mid-drag goes at the end; one that left is skipped.
    const ordered = d.order.map((id) => byId.get(id)).filter((x): x is Desktop => x !== undefined);
    return [...ordered, ...all.filter((x) => !d.order.includes(x.id))];
  });

  const slide = listSlide(() => shownDesktops.map((d) => d.id));

  function blockEls(): HTMLElement[] {
    return treeEl ? [...treeEl.querySelectorAll<HTMLElement>(':scope > [data-desktop-block]')] : [];
  }

  function settle(key: string) {
    settlingKey = key;
    if (settleTimer) clearTimeout(settleTimer);
    settleTimer = setTimeout(() => { settlingKey = null; settleTimer = null; }, SETTLE_MS);
  }

  function pressDesktop(e: PointerEvent, desktopId: string) {
    if (e.button > 0 || desktopStore.desktops.length < 2) return;
    const block = (e.currentTarget as HTMLElement).closest<HTMLElement>('[data-desktop-block]');
    if (!block) return;
    endDrag?.();
    const startY = e.clientY;
    let startTop = 0;
    const cancel = startPointerDrag(e, {
      el: block,
      ignore: ROW_DRAG_IGNORE,
      onStart: () => {
        startTop = block.offsetTop;
        settlingKey = null;
        drag = { kind: 'desktop', id: desktopId, order: desktopStore.desktops.map((d) => d.id), dy: 0 };
      },
      onMove: (ev) => {
        const d = drag;
        if (d?.kind !== 'desktop') return;
        const mids = blockEls()
          .filter((el) => el !== block)
          .map((el) => el.offsetTop + el.offsetHeight / 2);
        const top = startTop + (ev.clientY - startY);
        const next = moveTo(d.order, desktopId, dropIndex(mids, top + block.offsetHeight / 2));
        let order = d.order;
        if (next.join('\u001f') !== order.join('\u001f')) {
          order = next;
          drag = { ...d, order };
          flushSync(); // lay the block out in its new slot before measuring the offset below
        }
        drag = { ...d, order, dy: top - block.offsetTop };
      },
      onEnd: (commit) => {
        endDrag = null;
        const final = shownDesktops.map((d) => d.id);
        drag = null;
        settle(desktopRowKey(desktopId));
        if (!commit) return;
        const from = desktopStore.desktops.findIndex((d) => d.id === desktopId);
        const to = final.indexOf(desktopId);
        if (from >= 0 && to >= 0 && from !== to) desktopStore.reorderDesktops(from, to);
      }
    });
    if (cancel) endDrag = cancel;
  }

  /** The open desktop whose block is under the pointer, other than `except`. */
  function desktopAt(x: number, y: number, except: string): string | null {
    const tree = treeEl?.getBoundingClientRect();
    if (tree && (x < tree.left || x > tree.right)) return null;
    for (const el of blockEls()) {
      const r = el.getBoundingClientRect();
      if (y >= r.top && y < r.bottom) {
        const id = el.dataset.desktopBlock ?? null;
        return id && id !== except ? id : null;
      }
    }
    return null;
  }

  function pressProcess(e: PointerEvent, desktopId: string, node: RailNode, processId: string) {
    // Another desktop to move to, or this desktop's dock to drop on (process-drag.svelte.ts: only
    // the active desktop's dock takes a drop).
    const canDock = desktopId === desktopStore.activeDesktopId;
    if (e.button > 0 || (desktopStore.desktops.length < 2 && !canDock)) return;
    const row = e.currentTarget as HTMLElement;
    // A console stays on its desktop (desktopStore.moveProcess refuses it), so no other desktop lights up to take it.
    const stays = desktopStore.desktops.find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId)?.type === 'powershell';
    endDrag?.();
    const startY = e.clientY;
    const cancel = startPointerDrag(e, {
      el: row,
      ignore: ROW_DRAG_IGNORE,
      onStart: () => {
        settlingKey = null;
        drag = { kind: 'process', key: node.key, desktopId, processId, dy: 0, target: null };
        // The row lifts itself; no chip follows the pointer.
        processDrag.begin(desktopId, processId, e.clientX, e.clientY, false);
      },
      onMove: (ev) => {
        const d = drag;
        if (d?.kind !== 'process') return;
        processDrag.move(ev.clientX, ev.clientY);
        const target = stays || processDrag.current?.overDock || processDrag.current?.pane ? null : desktopAt(ev.clientX, ev.clientY, desktopId);
        drag = { ...d, dy: ev.clientY - startY, target };
      },
      onEnd: (commit) => {
        endDrag = null;
        const d = drag;
        drag = null;
        const dropped = processDrag.end(commit);
        if (dropped) {
          settle(node.key);
          railStore.say(dropped === 'dock' ? `Docked ${node.title}.` : `Placed ${node.title}.`);
          return;
        }
        const target = commit && d?.kind === 'process' ? d.target : null;
        if (!target || !desktopStore.moveProcess(processId, target)) {
          settle(node.key);
          return;
        }
        // Show it where it landed: the target unfolds, and the move is said for a screen reader.
        railStore.setExpanded(target, true);
        const name = desktopStore.desktops.find((x) => x.id === target)?.name ?? 'the desktop';
        railStore.say(`Moved ${node.title} to ${name}.`);
      }
    });
    if (cancel) endDrag = cancel;
  }

  // A pane's header dragged over the rail: another desktop's row takes it (process-drag.svelte.ts
  // moves it there, as this tree's own row drag does).
  $effect(() => processDrag.registerDesktops({ desktopAt }));

  $effect(() => () => {
    endDrag?.();
    if (settleTimer) clearTimeout(settleTimer);
  });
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
  onpointerenter={() => (pointerInTree = true)}
  onpointerleave={() => (pointerInTree = false)}
>
  {#each shownDesktops as desktop, idx (desktop.id)}
    {@const worstState = sessionManagerStore.getWorstStateForProcesses(desktop.processes)}
    {@const hasRemote = sessionManagerStore.hasRemoteProcesses(desktop.processes)}
    {@const isActive = desktop.id === desktopStore.activeDesktopId}
    {@const urgency = attentionStore.urgencyFor(desktop.id)}
    {@const connInfo = connectionInfo(desktop)}
    {@const connection = desktopConnectionIndicator(hasRemote, worstState)}
    {@const projectLead = projectLeadOf(desktop, [connInfo.host?.label, connInfo.home?.label, desktop.name])}
    {@const fgProc = isActive ? desktop.processes.find((p) => p.id === desktop.foregroundProcessId) : null}
    {@const fgSm = fgProc?.sessionManagerId ? sessionManagerStore.getSessionManager(fgProc.sessionManagerId) : null}
    {@const fgEnv = fgProc?.sessionId ? environmentStore.getInfo(fgProc.sessionId) : null}
    {@const kids = children.get(desktop.id)}
    {@const groupId = `rail-children-${desktop.id}`}
    {@const lifted = drag?.kind === 'desktop' && drag.id === desktop.id}
    <!-- The block a desktop drag moves: its row and its children together. role="none" keeps the
         tree's treeitems and groups its own children for assistive tech. -->
    <div
      class="desktop-block"
      class:lifted
      class:settling={settlingKey === desktopRowKey(desktop.id)}
      role="none"
      data-desktop-block={desktop.id}
      style:transform={lifted && drag?.kind === 'desktop' ? `translateY(${drag.dy}px)` : null}
      animate:slide={{ held: lifted }}
    >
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
      {room}
      {ownLines}
      connectionIndicator={connection}
      host={hasRemote && connInfo.host
        ? { ...connInfo.host, title: withFailure(connInfo.host.title, connInfo.key), state: connection, upgrade: liveUpgradeStore.statusOf(connInfo.key), early: connectionStore.getEarlyBuild(connInfo.key) }
        : undefined}
      home={hasRemote ? undefined : connInfo.home}
      localUpgrade={hasRemote ? null : liveUpgradeStore.statusOf('local')}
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
      project={projectLead ?? undefined}
      badges={desktop.processes.length === 1 && !kids ? badgesOf(desktop.processes) : []}
      mailIds={mailIdsOf(desktop)}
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
      dragging={lifted}
      dropTarget={(drag?.kind === 'process' && drag.target === desktop.id) || processDrag.current?.desktop === desktop.id}
      onPressDrag={(e) => pressDesktop(e, desktop.id)}
    />
    {#if kids}
      {@const setsize = kids.notes.length + kids.shown.length + (kids.hidden > 0 ? 1 : 0)}
      <div class="children" role="group" id={groupId} data-desktop-id={desktop.id} data-active={isActive || undefined} class:tall={room === 'tall'}>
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
        {#each kids.rows as { node, line, twin }, i (node.key)}
          {@const pid = processOf(desktop.id, node)}
          {@const proc = pid ? desktop.processes.find((p) => p.id === pid) : undefined}
          <NodeRow
            {node}
            {line}
            {twin}
            sayAgent={sayAgent(node, kids.usualAgent)}
            oneLine={oneLine.has(node.key)}
            {room}
            heldLine={holding.has(node.key)}
            onHoldsLine={(holds) => { if (holds) holding.add(node.key); else holding.delete(node.key); }}
            stateSaid={line ? stateOf(desktop, node, humanClock.now) : null}
            now={railClock.now}
            tabStop={tabStop === node.key}
            posinset={kids.notes.length + i + 1}
            {setsize}
            onActivate={(n) => activateNode(n, true)}
            processId={pid}
            processType={proc?.type}
            process={proc}
            badges={proc ? badgesOf([proc]) : []}
            chat={proc?.type === 'agent' ? overlayManager?.overlayStates.get(desktop.id)?.chatForProcess(proc.id) : undefined}
            executing={!!proc && desktopStore.isProcessExecuting(proc.id)}
            desktopName={desktop.name}
            foreground={!!pid && desktop.foregroundProcessId === pid}
            onContextMenu={pid || mailItems(node).length ? (e) => openProcessMenu(desktop.id, node, { x: e.clientX, y: e.clientY }) : undefined}
            onClose={pid ? () => closeProcess(desktop.id, pid) : undefined}
            renaming={!!pid && renamingKey === node.key}
            onRename={pid ? (name) => renameProcess(desktop.id, pid, name) : undefined}
            onRenameDone={() => endRename(node.key)}
            onPressDrag={pid ? (e) => pressProcess(e, desktop.id, node, pid) : undefined}
            dragOffset={drag?.kind === 'process' && drag.key === node.key ? { x: 0, y: drag.dy } : null}
            settling={settlingKey === node.key}
            actions={pid && ((proc?.type === 'pty' && proc.state === 'exited') || (proc?.type === 'agent' && agentProcesses.isChatDead(desktop.id, pid))) ? endedActions : undefined}
          />
          {#snippet endedActions()}
            <EndedTileActions desktopId={desktop.id} processId={pid!} compact />
          {/snippet}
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
    </div>
  {/each}
</div>


{#if placeCard}
  <PlaceCard place={placeCard.place} anchor={placeCard.anchor} id="rail-place-card" hostLine={placeCard.hostLine}
    desktopId={placeCardFor?.desktopId ?? null} ownerProcessId={placeCard.proc.id}
    onCopy={() => void copyPlacePath(placeCard.place.cwd)}
    onEnter={() => {}}
    onLeave={() => {}}
    onClose={() => { const key = placeCardFor?.rowKey; placeCardFor = null; if (key) rowEl(key)?.focus(); }} />
{/if}

<style>
  .sidebar-cards {
    display: flex;
    flex-direction: column;
  }

  /* A flex column like the tree, so the rows' margins sit exactly as they did as its children. */
  .desktop-block {
    position: relative;
    display: flex;
    flex-direction: column;
  }

  /* In hand: above the blocks it passes; the row inside draws the shadow (DesktopRow). */
  .desktop-block.lifted {
    z-index: 10;
  }

  .desktop-block.settling {
    transition: transform 0.2s cubic-bezier(0.2, 0.8, 0.2, 1);
  }

  @media (prefers-reduced-motion: reduce) {
    .desktop-block.settling { transition: none; }
  }

  /* The child indent is 32px with a 1px guide under the desktop's chevron (§7.4). */
  .children {
    position: relative;
    padding-left: 32px;
    margin-bottom: 2px;
  }

  /* Too narrow for a project's name on one line (rail-fit.ts): the indent goes before the name does. */
  .children.tall { padding-left: 2px; }
  .children.tall::before { display: none; }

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
