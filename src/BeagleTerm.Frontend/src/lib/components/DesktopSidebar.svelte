<script lang="ts">
  import { newDesktop } from '$lib/stores/new-desktop.svelte';
  import { consoleUi } from '$lib/stores/console-ui.svelte';
  import { onMount, tick, untrack, type Snippet } from 'svelte';
  import { notices } from '$lib/stores/posts.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { restoreStatus } from '$lib/stores/restore-status.svelte';
  import { messagesMenuItem, terminalIdsOf } from '$lib/stores/terminal-marks';
  import { railStore, railGraph } from '$lib/stores/rail.svelte';
  import { onConnectionChange, send } from '$lib/stores/messages';
  import { loadUiPrefs } from '$lib/stores/ui-prefs';
  import {
    RAIL_HOME_TAB, RAIL_PREF_TABS, arrangeRail, moveTab, noArrangement, orderTabs, parseArrangement, resetArrangement, setTabHidden,
    type RailArrangement
  } from '$lib/utils/rail-arrange';
  import { contributeLeaderGroup } from '$lib/leader/tree';
  import DesktopTree from './rail/DesktopTree.svelte';
  import LensTabs, { type RailLens } from './rail/LensTabs.svelte';
  import RailArrange from './rail/RailArrange.svelte';
  import RailIcon from './rail/rail-icons.svelte';
  import NotOpenSection from './rail/NotOpenSection.svelte';
  import EndedSurfacesSection from './rail/EndedSurfacesSection.svelte';
  import RailFilter from './rail/RailFilter.svelte';
  import FilterResults from './rail/FilterResults.svelte';
  import { filterResults, matchCountText } from '$lib/utils/rail-filter';
  import { appFilterSources } from '$lib/stores/rail-filter-sources';
  import ConnectionStrip from './rail/ConnectionStrip.svelte';
  import InboxLens from './rail/InboxLens.svelte';
  import ProjectsLens from './rail/ProjectsLens.svelte';
  import BacklogLens from './rail/BacklogLens.svelte';
  import FleetLens from './fleet/FleetLens.svelte';
  import { inboxStore } from '$lib/stores/inbox.svelte';
  import { performInboxAct, actGoes } from '$lib/utils/inbox-open';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import ConnectionsPopover from './rail/ConnectionsPopover.svelte';
  import ConnectionDoctor from './ConnectionDoctor.svelte';
  import { hostDesktopsStore } from '$lib/stores/host-desktops.svelte';
  import { hostLabelOf, hostReconnect, hostUriOf, performHostAct } from '$lib/utils/connection-summary';
  import { appHostFacts, buildHostRows, type HostRow } from '$lib/utils/host-rows';
  import ContextMenu from './ContextMenu.svelte';
  import ConnectionPicker from './ConnectionPicker.svelte';
  import ConnectionEditor from './ConnectionEditor.svelte';
  import type { ContextMenuItem } from './ContextMenu.svelte';
  import type { ConnectionProfile } from '$lib/types';
  import { desktopShutdowns } from '$lib/stores/desktop-shutdowns.svelte';
  import { buildDesktopMenu } from '$lib/utils/desktop-menu';
  import { connectionStore, processConnectionKey } from '$lib/stores/connection.svelte';
  import { sameComputer } from '$lib/utils/host-name';
  import { countsForHome, homeKeyOfSource } from '$lib/utils/desktop-home';
  import { desktopHomeHostKey } from '$lib/stores/desktop-home';
  import type { Desktop } from '$lib/types/desktop';
  import {
    RAIL_COLLAPSED_WIDTH as COLLAPSED_WIDTH,
    RAIL_DEFAULT_WIDTH as DEFAULT_WIDTH,
    RAIL_MAX_WIDTH as MAX_WIDTH,
    RAIL_MIN_WIDTH as MIN_WIDTH,
    RAIL_PREF_COLLAPSED as PREF_KEY_COLLAPSED,
    RAIL_PREF_WIDTH as PREF_KEY_WIDTH,
    clampStoredRailWidth,
    railCrowdsWork
  } from '$lib/utils/rail-width';

  /** The first-run line (§2.2): shown once, gone for good on the first lens switch. */
  const PREF_KEY_INTRO = 'rail.lensIntroSeen';

  interface Props {
    onAttachSession?: () => void;
    /** Start another process on the active desktop (the connection picker): the desktop menu's "New Process…". */
    onNewProcess?: () => void;
    /** Put focus on the work surface (Enter on a rail row, §5.1 Rule 3). */
    onFocusWork?: (opts?: { restore?: boolean; executionId?: string }) => void;
    /** Esc in the rail: back to where focus came from. */
    onLeaveRail?: () => void;
    /** "Search everything in Go to…" from the filter's no-match state. */
    onGoto?: (query: string) => void;
    /** The app menu's button (≡), first in the header, collapsed or not. The window owns its acts. */
    menuButton?: Snippet;
  }

  let { onAttachSession, onNewProcess, onFocusWork, onLeaveRail, onGoto, menuButton }: Props = $props();
  let tree: DesktopTree | undefined = $state();
  let inboxLens: InboxLens | undefined = $state();
  let projectsLens: ProjectsLens | undefined = $state();
  let backlogLens: BacklogLens | undefined = $state();
  let fleetLens: FleetLens | undefined = $state();

  // --- Lenses (§2.2) -----------------------------------------------------------------------------
  // Built at script time, after the rail graph it derives from (below).
  railGraph();
  const inbox = inboxStore();
  /**
   * The rail's lenses. Projects joins in phase 3. The Inbox tab carries the eligible count — the
   * same number the pulse says and Ctrl+Alt+J walks — so the three can never disagree.
   */
  const LENSES = $derived<RailLens[]>([
    {
      id: 'inbox', label: 'Inbox', icon: 'inbox', count: inbox.eligible.length,
      tip: 'Inbox — what needs you, and what ended while you were not looking'
    },
    { id: 'sessions', label: 'Desktops', icon: 'sessions', tip: 'Desktops — what is open, and what runs on each' },
    { id: 'projects', label: 'Projects', icon: 'projects', tip: 'Projects — the same work, by repository' },
    { id: 'backlog', label: 'Backlog', icon: 'backlog', tip: 'Backlog — agent sessions queued per project, started as capacity frees' },
    { id: 'fleet', label: 'Fleet', icon: 'fleet', tip: 'Fleet — shared machines: load per host, what agents hold or wait for' }
  ]);

  /** Aborted when the sidebar goes: its preference requests answer nobody. */
  const lifetime = new AbortController();

  // --- The user's arrangement of them (rail-arrange.ts) ---------------------------------------------
  /** The open tab. */
  let lens = $state('sessions');
  let arrangement = $state<RailArrangement>(noArrangement());
  /** What the user did before the saved arrangement arrived: done again to that one, and only then saved. */
  let early: ((arr: RailArrangement) => RailArrangement)[] = [];
  let arrangementLoad: 'loading' | 'loaded' | 'failed' = 'loading';
  const tabs = $derived(arrangeRail(LENSES, arrangement, { selected: lens, needsUser: (t) => !!t.count }));
  let arrangeAt = $state<DOMRect | null>(null);
  let arrangeFrom: HTMLElement | null = null;

  function arrange(edit: (arr: RailArrangement) => RailArrangement) {
    arrangement = edit(arrangement);
    if (arrangementLoad === 'loaded') return saveArrangement();
    early.push(edit);
    if (arrangementLoad === 'failed') loadArrangement();
  }

  function saveArrangement() {
    send('ui:pref:set', { key: RAIL_PREF_TABS, value: JSON.stringify(arrangement) });
  }

  function loadArrangement() {
    arrangementLoad = 'loading';
    void loadUiPrefs([RAIL_PREF_TABS], (_key, value) => {
      arrangementLoad = 'loaded';
      arrangement = early.reduce((arr, edit) => edit(arr), parseArrangement(value));
      if (early.length > 0) saveArrangement();
      early = [];
    }, { signal: lifetime.signal, label: 'sidebar-tabs' }).then((ok) => { if (!ok) arrangementLoad = 'failed'; });
  }

  // What was done while the saved arrangement could not be read is on screen and not saved: read it once the wire is back.
  onMount(() => onConnectionChange(({ status }) => {
    if (status === 'connected' && arrangementLoad === 'failed' && early.length > 0) loadArrangement();
  }));

  function hideTab(id: string, hidden: boolean) {
    arrange((arr) => setTabHidden(arr, id, hidden));
    if (!hidden) return;
    // The open tab is always in the bar, so hiding it goes to the desktops.
    if (lens === id) selectLens(RAIL_HOME_TAB);
    const tab = LENSES.find((l) => l.id === id);
    if (tab?.count) railStore.notice(`${tab.label} will stay visible until you’ve dealt with the waiting items.`);
  }

  /** One step past the tab the user sees beside it: in the bar one that is shown, in the panel any. */
  function stepTab(id: string, step: 1 | -1, where: 'bar' | 'panel') {
    const all = LENSES;
    const known = all.map((l) => l.id);
    const now = { selected: lens, needsUser: (t: RailLens) => !!t.count };
    // Asked of the arrangement it is done to: a saved one that arrives later can hide another neighbour.
    const seenIn = (arr: RailArrangement) => (where === 'panel' ? all : arrangeRail(all, arr, now).shown);
    arrange((arr) => moveTab(known, arr, id, step, seenIn(arr).map((l) => l.id)));
    const among = seenIn(arrangement);
    const at = orderTabs(among, arrangement).findIndex((l) => l.id === id);
    railStore.say(`${among.find((l) => l.id === id)?.label} moved to position ${at + 1} of ${among.length}.`);
  }

  async function openArrange() {
    const at = document.activeElement as HTMLElement | null;
    arrangeFrom = at?.closest('.context-menu') ? menuOpener : at;
    setCollapsed(false);
    await tick();
    const header = navEl?.querySelector('.sidebar-header')?.getBoundingClientRect();
    const button = navEl?.querySelector('.new-btn')?.getBoundingClientRect();
    if (!header || !button) return;
    // Below where the tabs' own line goes (this one, its gap, that one, the padding): the bar it changes stays in
    // sight, and the panel doesn't jump under the pointer when hiding a tab makes room for the words.
    const bottom = Math.max(header.bottom, button.bottom + button.height + 14);
    arrangeAt = new DOMRect(header.left, header.top, header.width, bottom - header.top);
  }

  function closeArrange(returnFocus: boolean) {
    arrangeAt = null;
    if (!returnFocus) return;
    // What opened it can be gone: the More button, once every tab is back.
    if (arrangeFrom?.isConnected && arrangeFrom !== document.body) arrangeFrom.focus();
    else navEl?.querySelector<HTMLElement>('[role="tab"][aria-selected="true"]')?.focus();
  }

  const arrangeItem = (): ContextMenuItem => ({ label: 'Arrange tabs…', action: () => void openArrange(), separatorBefore: true });

  let moreOpen = $state(false);

  function openMore(button: HTMLButtonElement) {
    const at = button.getBoundingClientRect();
    button.focus();
    moreOpen = true;
    openContextMenu({
      x: at.left, y: at.bottom + 4,
      items: [...tabs.more.map((t) => ({ label: t.label, title: t.tip, action: () => showTab(t.id) })), arrangeItem()]
    });
  }

  /** A tab chosen under More joins the bar, and the keyboard goes to it: the More button can go with the choice. */
  function showTab(id: string) {
    selectLens(id);
    void tick().then(() => navEl?.querySelector<HTMLElement>('[role="tab"][aria-selected="true"]')?.focus());
  }

  function openTabMenu(e: MouseEvent, id: string) {
    e.preventDefault();
    const at = tabs.shown.findIndex((t) => t.id === id);
    const hidden = arrangement.hidden.includes(id);
    openContextMenu({
      x: e.clientX, y: e.clientY,
      items: [
        { label: 'Move left', disabled: at <= 0, action: () => stepTab(id, -1, 'bar') },
        { label: 'Move right', disabled: at === tabs.shown.length - 1, action: () => stepTab(id, 1, 'bar') },
        hidden
          ? { label: 'Keep in the sidebar', action: () => hideTab(id, false) }
          : { label: 'Hide', disabled: id === RAIL_HOME_TAB, action: () => hideTab(id, true) },
        arrangeItem()
      ]
    });
  }

  $effect(() => contributeLeaderGroup({
    id: 'view', label: 'view', mnemonic: 'v',
    items: [{
      id: 'rail:arrange', label: 'Arrange sidebar tabs', detail: 'Order them, or put some under More', mnemonic: 'a', seed: 0.5,
      run: () => void openArrange()
    }]
  }));

  let overlayManager: ReturnType<typeof getOverlayManager> | undefined;
  try {
    overlayManager = getOverlayManager();
  } catch {
    overlayManager = undefined;
  }

  let introSeen = $state(true);
  let introLoaded = false;
  /** Nothing opened yet beyond the desktop the app came with: the only time the hint has something to say. */
  const firstRun = $derived(desktopStore.desktops.length === 1 && desktopStore.desktops.every((d) => d.processes.length < 2));

  function selectLens(id: string) {
    if (id === lens) return;
    lens = id;
    if (!introSeen) {
      introSeen = true;
      if (introLoaded) send('ui:pref:set', { key: PREF_KEY_INTRO, value: 'true' });
    }
  }

  // A project's notice queue asked for (the Inbox's Read, a badge): it is shown in the Projects lens.
  $effect(() => {
    const seq = notices.panel?.seq;
    if (seq === undefined) return;
    untrack(() => {
      setCollapsed(false);
      selectLens('projects');
    });
  });

  // A lens asked for from outside (railStore.showLens — the status bar's Fleet and Projects).
  $effect(() => {
    const req = railStore.lensRequest;
    if (!req) return;
    untrack(() => {
      setCollapsed(false);
      selectLens(req.id);
    });
  });

  /** Ctrl+PageUp / Ctrl+PageDown anywhere in the rail (§5.1). */
  function stepLens(step: 1 | -1) {
    const bar = tabs.shown;
    const at = bar.findIndex((l) => l.id === lens);
    selectLens(bar[(at + step + bar.length) % bar.length].id);
    void tick().then(() => focusRail());
  }

  function handleRailKeydown(e: KeyboardEvent) {
    if (e.key === 'Escape' && overlaid && !e.defaultPrevented && !railStore.filterOpen) {
      e.preventDefault();
      openOver = false;
      onLeaveRail?.();
      return;
    }
    if (!e.ctrlKey || e.altKey || e.shiftKey) return;
    if (e.key !== 'PageUp' && e.key !== 'PageDown') return;
    e.preventDefault();
    stepLens(e.key === 'PageDown' ? 1 : -1);
  }

  /**
   * Ctrl+Alt+J and the pulse (§3.8): the next eligible Inbox item after the cursor. A thread is
   * opened where it lives; a request answered in a dialog has nowhere to go but its card, so the
   * Inbox opens on it (the rail first, if collapsed).
   */
  export async function goNextNeeding(): Promise<boolean> {
    const entry = inbox.advance();
    if (!entry) {
      railStore.say('Nothing needs you.');
      return false;
    }
    if (entry.open && actGoes(entry.open)) {
      performInboxAct(entry.open, { chats: overlayManager, focusWork: onFocusWork, say: (t) => railStore.say(t), notice: (t) => railStore.notice(t) });
      return true;
    }
    setCollapsed(false);
    if (railStore.filterOpen) railStore.closeFilter();
    selectLens('inbox');
    await tick();
    return (await inboxLens?.reveal(entry.key)) ?? false;
  }
  let filterField: RailFilter | undefined = $state();
  let filterList: FilterResults | undefined = $state();


  // --- The filter (§5.2): the field under the header, the results in place of the lens ---------
  const FILTER_LIST_ID = 'rail-filter-results';
  const results = $derived(railStore.filtering ? (filterResults(appFilterSources(), railStore.filterQuery) ?? []) : null);

  // The count is said as the query settles (§5.3): each keystroke replaces the last count still
  // waiting for its turn, so a fast typist hears the result of what they typed, not every step.
  $effect(() => {
    const list = results;
    const query = railStore.filterQuery;
    if (list === null) return;
    untrack(() => railStore.say(matchCountText(list.length, query), 'filter'));
  });

  /** `/` on a row, or the pinned button: the field opens (the rail first, if it was collapsed). */
  async function openFilter() {
    setCollapsed(false);
    railStore.openFilter();
    await tick();
    filterField?.focus(true);
  }

  /** Esc on a result: the filter goes and focus lands on the lens's tab stop. */
  async function clearFilterToLens() {
    railStore.closeFilter();
    await tick();
    tree?.focusRail();
  }

  function filterDown() {
    if (results && results.length > 0) filterList?.focusFirst();
    else if (!railStore.filtering) tree?.focusRail();
  }

  let sidebarWidth = $state(DEFAULT_WIDTH);
  let resizing = $state(false);
  let stopDrag: (() => void) | null = null;
  let prefsLoaded = $state(false);
  /** The user's choice, stored (`sidebar.collapsed`). */
  let collapsedPref = $state(false);
  /** Changed here before the stored one arrived: the user's stands, and is saved once it has. */
  let widthTouched = false;
  let collapsedTouched = false;
  /** The window's width, for {@link railCrowdsWork}. */
  let windowWidth = $state(typeof window === 'undefined' ? 0 : window.innerWidth);
  /** Opened over the work while the window is too narrow to give the rail its width. Never stored. */
  let openOver = $state(false);
  const crowded = $derived(railCrowdsWork(windowWidth, sidebarWidth));
  /** What is shown: in a narrow window the rail is collapsed unless opened over the work (rail-width.ts). */
  const collapsed = $derived(crowded ? !openOver : collapsedPref);
  const overlaid = $derived(crowded && openOver);
  function setCollapsed(value: boolean) {
    if (crowded) openOver = !value;
    else {
      collapsedTouched = true;
      collapsedPref = value;
    }
  }
  // A window that stops (or starts) being narrow drops an opening made for the other width.
  $effect(() => {
    void crowded;
    untrack(() => { openOver = false; });
  });
  // Opened over the work, it goes when the user goes back to the work: another desktop chosen, a press outside it.
  // The first desktop to arrive at start is nobody's choice: a rail opened while they loaded stays open.
  let desktopBefore: string | null = null;
  $effect(() => {
    const now = desktopStore.activeDesktopId;
    if (desktopBefore !== null && now !== desktopBefore) untrack(() => { openOver = false; });
    desktopBefore = now;
  });
  let navEl: HTMLElement | undefined = $state();
  function closeOverOnOutsidePress(e: PointerEvent) {
    if (!overlaid || !navEl || !(e.target instanceof Node) || navEl.contains(e.target)) return;
    // A menu or popover the rail opened is drawn outside it (ContextMenu, ConnectionsPopover): still the rail's.
    if (contextMenu || connectionsOpen || arrangeAt) return;
    openOver = false;
  }

  let contextMenu = $state<{ x: number; y: number; items: ContextMenuItem[] } | null>(null);
  /** The row the open menu is for: the press or the key that opened it left the keyboard there. */
  let menuOpener: HTMLElement | null = null;

  function openContextMenu(menu: { x: number; y: number; items: ContextMenuItem[] }) {
    menuOpener = document.activeElement as HTMLElement | null;
    contextMenu = menu;
  }

  /**
   * The keyboard goes back to the row the menu was opened on, unless the item already sent it
   * somewhere: it was on the menu, which is gone, and was left on nothing. A focus the item asked
   * for and that has yet to land (center-focus.svelte.ts) still lands. A tab (or More) that went with
   * the choice leaves it to the open tab.
   */
  function closeContextMenu() {
    const back = menuOpener;
    menuOpener = null;
    const lost = () => {
      const at = document.activeElement;
      return !at || at === document.body || !!at.closest('.context-menu');
    };
    const ofBar = !!back?.closest('.lens-bar');
    const giveBack = () => {
      if (!lost()) return;
      const to = back?.isConnected ? back : ofBar ? navEl?.querySelector<HTMLElement>('[role="tab"][aria-selected="true"]') : null;
      to?.focus({ preventScroll: true });
    };
    giveBack();
    contextMenu = null;
    moreOpen = false;
    // Docking can move the row in the list, and a moved element loses the focus.
    void tick().then(giveBack);
  }
  let renamingDesktopId = $state<string | null>(null);
  let pickerOpen = $state(false);
  let editorOpen = $state(false);
  /** A new profile to start Manage Connections on: the host the picker's "Save as profile…" named. */
  let editorDraft = $state<Partial<ConnectionProfile> | null>(null);
  let newBtnEl: HTMLButtonElement | undefined = $state();


  // --- Hosts (§4.2): the footer strip, its popover, and the doctor a Diagnose… opens -------------
  const hostActs = hostReconnect();
  const hostRows = $derived(buildHostRows(appHostFacts((key) => hostActs.view(key))));
  let connectionsOpen = $state(false);
  let stripEl: HTMLButtonElement | undefined = $state();
  let doctorUri = $state<string | null>(null);

  function closeConnections(returnFocus: boolean) {
    connectionsOpen = false;
    if (returnFocus) stripEl?.focus();
  }

  function newDesktopOn(row: HostRow) {
    closeConnections(false);
    if (row.key === 'local') {
      desktopStore.createDesktop();
      return;
    }
    const uri = hostUriOf(row.key);
    if (uri) {
      hostActs.clearOutcome(row.key);
      hostDesktopsStore.createOn(uri);
    }
  }

  function popoverAct(row: HostRow, act: Parameters<typeof performHostAct>[0]) {
    performHostAct(act, row.key, {
      label: row.label,
      confirm: (message) => confirm(message),
      diagnose: (uri) => { doctorUri = uri; },
      newDesktop: (uri) => { closeConnections(false); hostDesktopsStore.createOn(uri); }
    });
  }

  /**
   * "+ New" always opens the picker: its Host box is where someone with no saved profile — and no
   * ~/.ssh/config — connects to a host by name or address. It used to create a local desktop at
   * once whenever no profile was saved, so exactly those people never saw a way to connect.
   * Enter on the empty box targets this computer in the current console.
   */
  // The rail's + makes a desktop at once and asks only for its name (docs/features/cli.md, Decision 7). The connection
  // picker it opened is reached from the console's target dialog (Connect to another machine…).
  function handleNewClick() {
    newDesktop.create();
  }
  // The console's target dialog (Connect to another machine…) opens this picker, anchored here.
  $effect(() => {
    consoleUi.setConnectOther(() => { pickerOpen = true; });
    consoleUi.setDiagnose((uri) => { doctorUri = uri; });
    return () => { consoleUi.setConnectOther(null); consoleUi.setDiagnose(null); };
  });

  // Any connected session manager — local included, despite the name (today's behaviour). A plain
  // boolean: it was a derived FUNCTION, which works only for as long as every reader remembers
  // to call it.
  const hasConnectedRemotes = $derived(sessionManagerStore.getConnectedSessionManagerIds().length > 0);

  /** The machines a desktop's terminals run on, each once, as `Home machine:` choices (Decision 3). */
  function homeChoicesOf(desktop: Desktop): { key: string; label: string; current: boolean }[] {
    const homeKey = desktopHomeHostKey(desktop);
    const out: { key: string; label: string; current: boolean; conn: string }[] = [];
    for (const p of desktop.processes) {
      if (!countsForHome(p)) continue;
      const conn = processConnectionKey(p);
      if (out.some((c) => sameComputer(c.conn, conn))) continue;
      out.push({ key: homeKeyOfSource(p.source), label: hostLabelOf(conn), current: !!homeKey && sameComputer(homeKey, conn), conn });
    }
    return out.map(({ conn: _conn, ...c }) => c);
  }

  function handleDesktopContextMenu(e: MouseEvent, desktopId: string) {
    e.preventDefault();

    const desktop = desktopStore.desktops.find(d => d.id === desktopId);
    if (!desktop) return;

    const items = buildDesktopMenu(
      {
        desktops: desktopStore.desktops.map((d) => ({ id: d.id, name: d.name, processCount: d.processes.length })),
        desktopId,
        hasConnectedRemotes,
        hosts: railGraph().hostsOf(desktopId).map((h) => ({
          key: h.key,
          label: hostLabelOf(h.key, h.label),
          state: connectionStore.getConnectionState(h.key)?.state
        })),
        homeChoices: homeChoicesOf(desktop)
      },
      {
        confirm: (message) => confirm(message),
        rename: (id) => { renamingDesktopId = id; },
        create: (name) => { desktopStore.createDesktop(name); },
        close: (id) => desktopStore.closeDesktop(id),
        shutdown: (id) => void desktopShutdowns.one({ id, name: desktop.name }),
        reorder: (from, to) => desktopStore.reorderDesktops(from, to),
        attachSession: (id) => {
          desktopStore.setActiveDesktop(id);
          onAttachSession?.();
        },
        setHomeHost: (id, key) => desktopStore.setHomeHost(id, key),
        disconnectHost: (key, label) => performHostAct('disconnect', key, { label, confirm: (m) => confirm(m) }),
        ...(onNewProcess ? {
          newProcess: (id: string) => {
            desktopStore.setActiveDesktop(id);
            onNewProcess();
          }
        } : {})
      }
    );
    if (!items) return;
    const row = () => document.querySelector<HTMLElement>(`[data-row-key="${CSS.escape(`desktop:${desktopId}`)}"]`);
    const mail = messagesMenuItem(desktop.processes.flatMap(terminalIdsOf), desktop.name, row);

    openContextMenu({ x: e.clientX, y: e.clientY, items: [...mail, ...items] });
  }

  onMount(() => {
    // Only flip `prefsLoaded` once ALL keys have answered — otherwise the persist $effect fires
    // after the first reply and poisons the server with defaults for keys whose replies have not
    // arrived. A key that fails or goes silent leaves it false (nothing is persisted this
    // session) rather than overwriting a stored value nobody read; the requests are correlated
    // and bounded, so that is now an outcome instead of a wait that never ends.
    void loadUiPrefs([PREF_KEY_INTRO], (_key, value) => {
      introLoaded = true;
      // Switched before the answer came: already retired, and now persisted.
      if (introSeen && value !== 'true' && lens !== 'sessions') send('ui:pref:set', { key: PREF_KEY_INTRO, value: 'true' });
      else introSeen = value === 'true';
    }, { signal: lifetime.signal, label: 'sidebar-intro' });
    loadArrangement();
    void loadUiPrefs([PREF_KEY_WIDTH, PREF_KEY_COLLAPSED], (key, value) => {
      if (value == null) return;
      if (key === PREF_KEY_WIDTH) {
        // A stored width is the user's choice and is kept, clamped to today's range (§7.7): the
        // 264 default is for a fresh install, not a reason to override a width someone dragged.
        const w = clampStoredRailWidth(value);
        if (w !== null && !widthTouched) sidebarWidth = w;
      } else if (key === PREF_KEY_COLLAPSED) {
        if (!collapsedTouched) collapsedPref = value === 'true';
      }
    }, { signal: lifetime.signal, label: 'sidebar' }).then((complete) => {
      if (complete) prefsLoaded = true;
    });

    return () => lifetime.abort();
  });

  // Persist on change — only after the initial load completes so we don't
  // overwrite the stored value with the default before it arrives.
  $effect(() => {
    if (!prefsLoaded) return;
    send('ui:pref:set', { key: PREF_KEY_COLLAPSED, value: String(collapsedPref) });
  });

  $effect(() => {
    if (!prefsLoaded) return;
    send('ui:pref:set', { key: PREF_KEY_WIDTH, value: String(sidebarWidth) });
  });

  function handleResizeStart(e: MouseEvent) {
    e.preventDefault();
    resizing = true;

    const startX = e.clientX;
    const startWidth = sidebarWidth;

    function onMouseMove(ev: MouseEvent) {
      const rawWidth = startWidth + (ev.clientX - startX);
      if (rawWidth < MIN_WIDTH) {
        setCollapsed(true);
        finish();
        return;
      }
      widthTouched = true;
      sidebarWidth = Math.min(MAX_WIDTH, rawWidth);
    }

    function finish() {
      resizing = false;
      stopDrag = null;
      window.removeEventListener('mousemove', onMouseMove);
      window.removeEventListener('mouseup', finish);
    }

    stopDrag = finish;
    window.addEventListener('mousemove', onMouseMove);
    window.addEventListener('mouseup', finish);
  }

  // A drag still in flight when this unmounts would strand two window listeners.
  $effect(() => () => stopDrag?.());

  function handleResizeDblClick() {
    widthTouched = true;
    sidebarWidth = DEFAULT_WIDTH;
  }

  export function toggleCollapse() {
    setCollapsed(!collapsed);
  }

  /** Ctrl+Shift+B: focus the rail's last focused row (or the active desktop's). */
  export function focusRail(): boolean {
    if (railStore.filterOpen && filterField) {
      filterField.focus();
      return true;
    }
    if (lens === 'inbox' && !collapsed) return inboxLens?.focusFirst() ?? false;
    if (lens === 'projects' && !collapsed) return projectsLens?.focusFirst() ?? false;
    if (lens === 'backlog' && !collapsed) return backlogLens?.focusFirst() ?? false;
    if (lens === 'fleet' && !collapsed) return fleetLens?.focusFirst() ?? false;
    return tree?.focusRail() ?? false;
  }

  /** Focus is on one of the rail's rows, the filter field, or a result. */
  export function hasRailFocus(): boolean {
    return !!(tree?.hasFocus() || inboxLens?.hasFocus() || projectsLens?.hasFocus() || backlogLens?.hasFocus() || filterField?.hasFocus() || filterList?.hasFocus());
  }
</script>

<svelte:window bind:innerWidth={windowWidth} onpointerdown={closeOverOnOutsidePress} />

{#if overlaid}
  <!-- The collapsed rail's column stays: the open rail lies over the work, it does not push it. -->
  <div class="rail-spacer" aria-hidden="true" style:width="{COLLAPSED_WIDTH}px"></div>
{/if}

<!--
  <nav> rather than <div>: the rail is the app's primary navigation, and without a landmark its
  contents sit outside any region (axe-core "region"). Named "Workspace": it holds the lens
  switcher as well as the desktops, and "Desktops" is the name of the list inside it (§5.3).
-->
<!-- svelte-ignore a11y_no_noninteractive_element_interactions (Ctrl+PageUp/Down switch lenses
     from anywhere in the rail, §5.1; the keys are bubbled from its own controls) -->
<nav
  bind:this={navEl}
  class="sidebar"
  class:collapsed={collapsed}
  class:overlaid={overlaid}
  class:resizing={resizing}
  aria-label="Workspace"
  onkeydown={handleRailKeydown}
  style:width="{collapsed ? COLLAPSED_WIDTH : sidebarWidth}px"
>
  <div class="sidebar-content">
    <div class="sidebar-header">
      {@render menuButton?.()}
      {#if !collapsed}
        <LensTabs
          lenses={tabs.shown}
          selected={lens}
          onSelect={selectLens}
          onMore={tabs.more.length > 0 ? openMore : undefined}
          {moreOpen}
          onTabMenu={openTabMenu}
        />
      {/if}
      <button
        type="button"
        class="sidebar-btn new-btn tab-new"
        bind:this={newBtnEl}
        onclick={handleNewClick}
        aria-label="New desktop or connection"
        title="New desktop or connection"
      ><RailIcon name="plus" size={14} /></button>
    </div>
    {#if railStore.filterOpen && !collapsed}
      <RailFilter
        bind:this={filterField}
        controls={FILTER_LIST_ID}
        onOpenFirst={(go) => { filterList?.openFirst(go); }}
        onDown={filterDown}
        onLeave={() => { railStore.closeFilter(); onLeaveRail?.(); }}
      />
    {/if}
    {#if !collapsed && !introSeen && firstRun}
      <p class="lens-intro" data-testid="rail-lens-intro">Your desktops live here. Inbox collects what needs you.</p>
    {/if}
    <!-- No "needs you" banner here (core-state UI, Decision 7): the Inbox tab's badge and the status bar's one count
         carry it, and the Inbox lens is its home. Ctrl+Alt+J still goes to the next (goNextNeeding). -->
    <div class="panel-wrap">
    <!--
      Pinned top-right of the list, outside the scroller (§5.2): it sits over the first section
      line, which keeps 38px clear for it, so it never covers a row. The field replaces it.
    -->
    {#if !collapsed && !railStore.filterOpen}
      <button
        type="button"
        class="filter-pin"
        aria-label="Filter this list ( / )"
        title="Filter this list ( / )"
        data-testid="rail-filter-button"
        onclick={() => void openFilter()}
      ><RailIcon name="search" /></button>
    {/if}
    <div
      class="sidebar-panel"
      role="tabpanel"
      id="rail-panel-{collapsed ? 'sessions' : lens}"
      aria-labelledby={collapsed ? undefined : `rail-tab-${lens}`}
      aria-label={collapsed ? 'Desktops' : undefined}
    >
      <!--
        An empty list is ambiguous by itself: it looks identical whether the backend genuinely has
        no desktops (it never does — LayoutService guarantees one) or the layout request was lost.
        Saying which, with the same Retry the main area offers, is the difference between "loading"
        and a window the user assumes is broken.
      -->
      {#if desktopStore.desktops.length === 0}
        <div
          class="sidebar-empty"
          class:failed={restoreStatus.isBootstrapFailed}
          data-testid="sidebar-desktops-empty"
          role="status"
        >
          {#if restoreStatus.isBootstrapFailed}
            <span class="empty-title">Could not load your desktops.</span>
            {#if !collapsed && restoreStatus.error}<span class="empty-detail">{restoreStatus.error}</span>{/if}
            <button type="button" class="sidebar-retry" onclick={() => restoreStatus.retry()}>
              <RailIcon name="retry" />
              {#if !collapsed}<span>Retry</span>{/if}
            </button>
          {:else}
            <span class="empty-loading" aria-hidden="true"></span>
            {#if !collapsed}<span>Loading desktops…</span>{/if}
          {/if}
        </div>
      {/if}
      {#if results}
        <FilterResults
          bind:this={filterList}
          id={FILTER_LIST_ID}
          {results}
          query={railStore.filterQuery}
          onField={(select) => filterField?.focus(select)}
          onClear={() => void clearFilterToLens()}
          onGoto={(q) => onGoto?.(q)}
          {onFocusWork}
          onDiagnose={(uri) => { doctorUri = uri; }}
        />
      {/if}
      <!-- Hidden, not unmounted, while filtering: the tree's focus and expansion outlive a query. -->
      {#if lens === 'inbox' && !collapsed}
        <div class="lens-body" hidden={!!results}>
          <InboxLens bind:this={inboxLens} {onFocusWork} onLeave={onLeaveRail} />
        </div>
      {/if}
      {#if lens === 'projects' && !collapsed}
        <div class="lens-body" hidden={!!results}>
          <ProjectsLens
            bind:this={projectsLens}
            {onFocusWork}
            onLeave={onLeaveRail}
            onPlanOpen={() => { openOver = false; }}
            onMenu={(x, y, items) => openContextMenu({ x, y, items })}
          />
        </div>
      {/if}
      {#if lens === 'backlog' && !collapsed}
        <div class="lens-body" hidden={!!results}>
          <BacklogLens bind:this={backlogLens} {onFocusWork} onLeave={onLeaveRail} />
        </div>
      {/if}
      {#if lens === 'fleet' && !collapsed}
        <div class="lens-body" hidden={!!results}>
          <FleetLens bind:this={fleetLens} />
        </div>
      {/if}
      <!-- The collapsed rail is always the desktops: its icons are them. -->
      <div class="lens-body" hidden={!!results || (lens !== 'sessions' && !collapsed)} data-testid="rail-lens-body">
      {#if !collapsed && desktopStore.desktops.length > 0}
        <div class="sec" aria-hidden="true">
          <span>Open</span><span class="n">{desktopStore.desktops.length}</span><span class="line"></span>
        </div>
      {/if}
      <DesktopTree
        bind:this={tree}
        {collapsed}
        {renamingDesktopId}
        onRenameRequest={(id) => { renamingDesktopId = id; }}
        onDesktopMenu={handleDesktopContextMenu}
        {onFocusWork}
        onLeave={onLeaveRail}
        onMenu={(x, y, items) => openContextMenu({ x, y, items })}
        onDiagnose={(uri) => { doctorUri = uri; }}
        onFilter={() => void openFilter()}
      />

      <NotOpenSection {collapsed} />
      <EndedSurfacesSection {collapsed} />
      </div>
    </div>
    </div>
    <!--
      Slot A (§4.1): the close toast with its Undo, or a one-time key notice. Above the footer so
      it never covers a row; gone after 5s. Read aloud through the live region below, not here.
    -->
    {#if railStore.toast && !collapsed}
      {@const t = railStore.toast}
      <div class="rail-toast" data-testid="rail-toast" data-kind={t.kind}>
        <span class="rail-toast-text">{t.text}</span>
        {#if t.undo}
          <button type="button" class="rail-toast-btn" onclick={() => t.undo?.()}>Undo</button>
        {/if}
        <button type="button" class="rail-toast-x" aria-label="Dismiss" onclick={() => railStore.dismissToast()}>
          <RailIcon name="x" size={10} />
        </button>
      </div>
    {/if}
    <!-- The rail's one live region (§5.3): toasts, notices and the filter's count, at most one
         message per 2s (`rail-announcer`). -->
    <div class="sr-only" role="status" aria-live="polite" data-testid="rail-live">{railStore.announcement}</div>
    <!-- Slot B (§3.3): what the Inbox watches. Not shown at Inbox zero, which says it itself. -->
    {#if lens === 'inbox' && !collapsed && (inbox.lists.needs.length > 0 || inbox.lists.review.length > 0)}
      {@const closed = desktopStore.detachedDesktops.length}
      <div class="scope-line" data-testid="inbox-scope">
        {#if closed > 0}
          <span class="scope-long">Open here only · {closed} closed {closed === 1 ? 'desktop' : 'desktops'} not watched</span>
          <span class="scope-short">Open here · {closed} not watched</span>
          <button type="button" class="scope-view" onclick={() => selectLens('sessions')}>View</button>
        {:else}
          <span class="scope-long">Watching the desktops open here</span>
          <span class="scope-short">Open desktops</span>
        {/if}
      </div>
    {/if}
    <div class="sidebar-footer">
      <ConnectionStrip
        rows={hostRows}
        open={connectionsOpen}
        {collapsed}
        bind:el={stripEl}
        onToggle={() => { connectionsOpen = !connectionsOpen; }}
      />
      <button
        type="button"
        class="sidebar-btn collapse-btn"
        onclick={toggleCollapse}
        data-testid="rail-collapse"
        aria-label={collapsed ? 'Expand sidebar' : 'Collapse sidebar'}
        title={collapsed ? 'Expand sidebar' : 'Collapse sidebar'}
      ><RailIcon name={collapsed ? 'expand' : 'collapse'} /></button>
    </div>
  </div>
  {#if !collapsed}
    <!-- svelte-ignore a11y_no_static_element_interactions -->
    <div
      class="resize-handle"
      onmousedown={handleResizeStart}
      ondblclick={handleResizeDblClick}
    ></div>
  {/if}
</nav>

{#if contextMenu}
  <ContextMenu
    items={contextMenu.items}
    x={contextMenu.x}
    y={contextMenu.y}
    onClose={closeContextMenu}
  />
{/if}

{#if arrangeAt}
  <RailArrange
    tabs={orderTabs(LENSES, arrangement)}
    {arrangement}
    anchorRect={arrangeAt}
    onHide={hideTab}
    onMove={(id, step) => stepTab(id, step, 'panel')}
    onReset={() => arrange((arr) => resetArrangement(LENSES.map((l) => l.id), arr))}
    onClose={closeArrange}
  />
{/if}

{#if connectionsOpen && stripEl}
  <ConnectionsPopover
    rows={hostRows}
    anchorRect={stripEl.getBoundingClientRect()}
    {collapsed}
    onClose={closeConnections}
    onNewDesktop={newDesktopOn}
    onAct={popoverAct}
    onManage={() => { closeConnections(false); editorOpen = true; }}
  />
{/if}

{#if doctorUri}
  <div class="doctor-float" role="dialog" aria-label="Connection diagnostics" data-testid="rail-doctor">
    <ConnectionDoctor host={doctorUri} onClose={() => { doctorUri = null; }} />
  </div>
{/if}

{#if pickerOpen && newBtnEl}
  <ConnectionPicker
    anchorRect={newBtnEl.getBoundingClientRect()}
    {collapsed}
    onClose={() => { pickerOpen = false; }}
    onManageConnections={(draft) => { editorDraft = draft ?? null; editorOpen = true; }}
    onDiagnose={(uri) => { doctorUri = uri; }}
  />
{/if}

{#if editorOpen}
  <ConnectionEditor draft={editorDraft} onClose={() => { editorOpen = false; editorDraft = null; }} />
{/if}

<style>
  .sidebar {
    display: flex;
    flex-shrink: 0;
    background-color: var(--rail-bg);
    border-right: 1px solid var(--border);
    position: relative;
    overflow: hidden;
    font-family: var(--font-ui);
    font-size: var(--fs-title);
    color: var(--text-primary);
    transition: width 0.15s ease;
    /* Rows and phrases switch their wrapping on the rail's own width (§7.7). */
    container: rail / inline-size;
  }

  /* A narrow window (rail-width.ts railCrowdsWork): opened, the rail lies over the work, at most the window less the
     collapsed column, so the work beneath keeps its width and its terminals their size. */
  .sidebar.overlaid {
    position: absolute;
    top: 0;
    bottom: 0;
    left: 0;
    z-index: 40;
    max-width: calc(100vw - 48px);
    box-shadow: 4px 0 16px rgb(0 0 0 / 0.25);
  }

  .rail-spacer {
    flex-shrink: 0;
    border-right: 1px solid var(--border);
    background-color: var(--rail-bg);
  }

  .sidebar.resizing {
    transition: none;
    user-select: none;
  }

  .sidebar-content {
    display: flex;
    flex-direction: column;
    flex: 1;
    min-width: 0;
    overflow: hidden;
  }

  .sidebar-header {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 8px 8px 6px;
    /* The tabs take a line of their own when their words fit there and not beside the buttons (LensTabs). */
    flex-wrap: wrap;
  }

  .new-btn {
    margin-left: auto;
  }

  /* Five tab icons between the menu and New: at the usual spacing they touch in the narrowest rail, and the Inbox's
     number has no room. Wider than this, both fit with the usual spacing. */
  @container rail (max-width: 230px) {
    .sidebar:not(.collapsed) .sidebar-header {
      gap: 2px;
      padding-inline: 4px;
    }
  }

  .sidebar.collapsed .new-btn {
    margin-left: 0;
  }

  .sidebar.collapsed .sidebar-header {
    /* 48px holds one button across: the menu stacks over New. */
    flex-flow: column nowrap;
    justify-content: center;
    padding: 8px 0 6px;
  }

  /* The list panel: the scroller and, over it, the pinned filter button (§5.2). */
  .panel-wrap {
    position: relative;
    flex: 1;
    min-height: 0;
    display: flex;
    flex-direction: column;
  }

  .sidebar-panel {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    overflow-x: hidden;
    padding-bottom: 6px;
  }

  .lens-intro {
    margin: 4px 10px 2px;
    font-size: var(--fs-meta);
    color: var(--text-muted);
  }

  .scope-line {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 4px 10px;
    border-top: 1px solid var(--border);
    font-size: var(--fs-meta);
    color: var(--text-muted);
    container-type: inline-size;
    white-space: nowrap;
    overflow: hidden;
  }

  .scope-short {
    display: none;
  }

  @container (max-width: 230px) {
    .scope-long { display: none; }
    .scope-short { display: inline; }
  }

  .scope-view {
    margin-left: auto;
    padding: 0 6px;
    border: 0;
    background: none;
    color: var(--text-primary);
    font: inherit;
    cursor: pointer;
    text-decoration: underline;
  }

  .scope-view:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  .lens-body[hidden] {
    display: none;
  }

  /* 24px hit area, 12px glyph, 4px from the top and 8px from the right. */
  .filter-pin {
    position: absolute;
    top: 4px;
    right: 8px;
    z-index: 3;
    width: 24px;
    height: 24px;
    display: grid;
    place-items: center;
    padding: 0;
    border: none;
    border-radius: 4px;
    background: transparent;
    color: var(--text-muted);
    cursor: pointer;
  }

  .filter-pin:hover {
    color: var(--text-primary);
    background: var(--surface-hover);
  }

  .filter-pin:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  /* A section line (§7.2): sticky, and 38px kept clear on the right for the filter button. */
  .sec {
    position: sticky;
    top: 0;
    z-index: 2;
    display: flex;
    align-items: center;
    gap: 6px;
    min-height: 30px;
    padding: 10px 38px 4px 14px;
    box-sizing: border-box;
    background: var(--rail-bg);
    color: var(--text-muted);
    font-size: var(--fs-label);
    font-weight: 600;
    letter-spacing: 0.08em;
    text-transform: uppercase;
    white-space: nowrap;
  }

  .sec .n {
    letter-spacing: 0;
    font-weight: 400;
  }

  .sec .line {
    flex: 1;
    min-width: 8px;
    height: 1px;
    background: var(--border);
  }

  .sidebar-footer {
    display: flex;
    align-items: center;
    gap: 2px;
    padding: 4px 8px;
    border-top: 1px solid var(--border);
  }

  .sidebar.collapsed .sidebar-footer {
    flex-direction: column;
    justify-content: center;
    padding: 4px 0;
  }

  /* The doctor a host note's Diagnose… opens: over the work, not inside the narrow rail. */
  .doctor-float {
    position: fixed;
    left: 50%;
    top: 12vh;
    transform: translateX(-50%);
    z-index: 9000;
    width: min(600px, calc(100vw - 32px));
    max-height: 76vh;
    overflow-y: auto;
    box-shadow: 0 8px 28px rgb(0 0 0 / 0.3);
    border-radius: 6px;
  }

  .doctor-float :global(.doctor-panel) {
    margin: 0;
  }

  .sidebar-btn {
    display: grid;
    place-items: center;
    background: transparent;
    border: none;
    color: var(--text-muted);
    cursor: pointer;
    border-radius: 4px;
    transition: color 0.1s, background-color 0.1s;
  }

  .sidebar-btn:hover {
    color: var(--text-primary);
    background-color: var(--surface-hover);
  }

  .sidebar-btn:focus-visible,
  .sidebar-retry:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  /* The one filled control in the rail: making something new is the header's verb. */
  .new-btn {
    flex: none;
    width: 28px;
    height: 28px;
    border-radius: 6px;
    background-color: var(--accent);
    color: var(--on-accent);
  }

  .new-btn:hover {
    color: var(--on-accent);
    background-color: var(--accent-hover, color-mix(in srgb, var(--accent) 85%, white));
  }

  .collapse-btn {
    width: 26px;
    height: 26px;
  }

  .sidebar-empty {
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 6px;
    margin: 4px 6px;
    padding: 12px 8px;
    color: var(--text-muted);
    font-size: var(--fs-meta);
    text-align: center;
  }

  .sidebar-empty.failed .empty-title {
    color: var(--tx-error);
    font-weight: 600;
  }

  .empty-detail {
    color: var(--text-subtle);
    overflow-wrap: anywhere;
  }

  .empty-loading {
    width: 12px;
    height: 12px;
    border-radius: 50%;
    border: 1.5px solid color-mix(in srgb, var(--st-working) 28%, transparent);
    border-top-color: var(--st-working);
    animation: rail-spin 1.1s linear infinite;
  }

  @keyframes rail-spin {
    to { transform: rotate(360deg); }
  }

  @media (prefers-reduced-motion: reduce) {
    .empty-loading { animation: none; }
    .sidebar { transition: none; }
  }

  :global(:root[data-dormant]) .empty-loading {
    animation: none;
  }

  .sidebar-retry {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    height: 24px;
    padding: 0 10px;
    background: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border-strong);
    border-radius: 4px;
    cursor: pointer;
    font: inherit;
  }

  .sidebar-retry:hover {
    background: var(--surface-hover);
  }

  .rail-toast {
    display: flex;
    align-items: center;
    gap: 6px;
    margin: 4px 8px;
    padding: 6px 6px 6px 10px;
    border-radius: 6px;
    background: var(--surface-overlay);
    border: 1px solid var(--border-strong);
    box-shadow: 0 2px 8px rgb(0 0 0 / 0.18);
    font-size: var(--fs-meta);
    line-height: 1.35;
  }

  .rail-toast-text {
    flex: 1;
    min-width: 0;
    overflow-wrap: anywhere;
  }

  .rail-toast-btn {
    flex: none;
    height: 22px;
    padding: 0 8px;
    border: 1px solid var(--border-strong);
    border-radius: 4px;
    background: transparent;
    color: var(--accent);
    font: inherit;
    font-weight: 600;
    cursor: pointer;
  }

  .rail-toast-btn:hover {
    background: var(--surface-hover);
  }

  .rail-toast-x {
    flex: none;
    display: grid;
    place-items: center;
    width: 20px;
    height: 20px;
    border: none;
    border-radius: 4px;
    background: transparent;
    color: var(--text-muted);
    cursor: pointer;
  }

  .rail-toast-x:hover {
    color: var(--text-primary);
    background: var(--surface-hover);
  }

  .rail-toast-btn:focus-visible,
  .rail-toast-x:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  .sr-only {
    position: absolute;
    width: 1px;
    height: 1px;
    margin: -1px;
    padding: 0;
    overflow: hidden;
    clip: rect(0 0 0 0);
    white-space: nowrap;
    border: 0;
  }

  .resize-handle {
    position: absolute;
    top: 0;
    right: 0;
    width: 4px;
    height: 100%;
    cursor: col-resize;
    background: transparent;
    transition: background-color 0.1s;
    z-index: 1;
  }

  .resize-handle:hover,
  .resizing .resize-handle {
    background-color: var(--accent);
  }
</style>
