<script lang="ts">
  import { newDesktop } from '$lib/stores/new-desktop.svelte';
  import { consoleUi } from '$lib/stores/console-ui.svelte';
  import { onMount, tick, untrack, type Snippet } from 'svelte';
  import { notices } from '$lib/stores/posts.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { railStore, railGraph } from '$lib/stores/rail.svelte';
  import { send } from '$lib/stores/messages';
  import { loadUiPrefs } from '$lib/stores/ui-prefs';
  import { RAIL_HOME_TAB, orderTabs } from '$lib/utils/rail-arrange';
  import { createRailTabs } from './rail/rail-tabs.svelte';
  import { createRailSize } from './rail/rail-size.svelte';
  import DesktopsLoading from './rail/DesktopsLoading.svelte';
  import InboxScope from './rail/InboxScope.svelte';
  import RailToast from './rail/RailToast.svelte';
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
  import FleetLens from './fleet/FleetLens.svelte';
  import { inboxStore } from '$lib/stores/inbox.svelte';
  import { performInboxAct, actGoes } from '$lib/utils/inbox-open';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import ConnectionsPopover from './rail/ConnectionsPopover.svelte';
  import ConnectionDoctor from './ConnectionDoctor.svelte';
  import { hostDesktopsStore } from '$lib/stores/host-desktops.svelte';
  import { hostReconnect, hostUriOf, performHostAct } from '$lib/utils/connection-summary';
  import { appHostFacts, buildHostRows, type HostRow } from '$lib/utils/host-rows';
  import ContextMenu from './ContextMenu.svelte';
  import ConnectionPicker from './ConnectionPicker.svelte';
  import ConnectionEditor from './ConnectionEditor.svelte';
  import type { ContextMenuItem } from './ContextMenu.svelte';
  import type { ConnectionProfile } from '$lib/types';
  import { desktopRowMenu } from './rail/desktop-row-menu';
  import { RAIL_COLLAPSED_WIDTH as COLLAPSED_WIDTH } from '$lib/utils/rail-width';

  /** The first-run line (§2.2): shown once, gone for good on the first lens switch. */
  const PREF_KEY_INTRO = 'rail.lensIntroSeen';

  interface Props {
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

  let { onNewProcess, onFocusWork, onLeaveRail, onGoto, menuButton }: Props = $props();
  let tree: DesktopTree | undefined = $state();
  let inboxLens: InboxLens | undefined = $state();
  let projectsLens: ProjectsLens | undefined = $state();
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
      id: 'inbox', label: 'Inbox', icon: 'inbox', count: inbox.count,
      tip: 'Inbox — what needs you, and what ended while you were not looking'
    },
    { id: 'sessions', label: 'Desktops', icon: 'sessions', tip: 'Desktops — what is open, and what runs on each' },
    { id: 'projects', label: 'Projects', icon: 'projects', tip: 'Projects — every project, its backlog and the next days' },
    { id: 'fleet', label: 'Fleet', icon: 'fleet', tip: 'Fleet — shared machines: load per host, what agents hold or wait for' }
  ]);

  /** Aborted when the sidebar goes: its preference requests answer nobody. */
  const lifetime = new AbortController();

  // --- The user's arrangement of them (rail-arrange.ts) ---------------------------------------------
  /** The open tab. */
  let lens = $state('sessions');
  const tabs = createRailTabs({
    get lenses() { return LENSES; },
    get selected() { return lens; },
    select: selectLens,
    signal: lifetime.signal
  });
  let arrangeAt = $state<DOMRect | null>(null);
  let arrangeFrom: HTMLElement | null = null;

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
    const hidden = tabs.arrangement.hidden.includes(id);
    openContextMenu({
      x: e.clientX, y: e.clientY,
      items: [
        { label: 'Move left', disabled: at <= 0, action: () => tabs.step(id, -1, 'bar') },
        { label: 'Move right', disabled: at === tabs.shown.length - 1, action: () => tabs.step(id, 1, 'bar') },
        hidden
          ? { label: 'Keep in the sidebar', action: () => tabs.hide(id, false) }
          : { label: 'Hide', disabled: id === RAIL_HOME_TAB, action: () => tabs.hide(id, true) },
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
      closeOver();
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

  const size = createRailSize(lifetime.signal);
  const { setCollapsed, closeOver } = size;
  const collapsed = $derived(size.collapsed);
  const overlaid = $derived(size.overlaid);
  let navEl: HTMLElement | undefined = $state();
  function closeOverOnOutsidePress(e: PointerEvent) {
    if (!overlaid || !navEl || !(e.target instanceof Node) || navEl.contains(e.target)) return;
    // A menu or popover the rail opened is drawn outside it (ContextMenu, ConnectionsPopover): still the rail's.
    if (contextMenu || connectionsOpen || arrangeAt) return;
    closeOver();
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

  function handleDesktopContextMenu(e: MouseEvent, desktopId: string) {
    e.preventDefault();
    const items = desktopRowMenu(desktopId, { rename: (id) => { renamingDesktopId = id; }, newProcess: onNewProcess });
    if (items) openContextMenu({ x: e.clientX, y: e.clientY, items });
  }

  onMount(() => {
    void loadUiPrefs([PREF_KEY_INTRO], (_key, value) => {
      introLoaded = true;
      // Switched before the answer came: already retired, and now persisted.
      if (introSeen && value !== 'true' && lens !== 'sessions') send('ui:pref:set', { key: PREF_KEY_INTRO, value: 'true' });
      else introSeen = value === 'true';
    }, { signal: lifetime.signal, label: 'sidebar-intro' });
    tabs.load();
    size.load();

    return () => lifetime.abort();
  });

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
    if (lens === 'fleet' && !collapsed) return fleetLens?.focusFirst() ?? false;
    return tree?.focusRail() ?? false;
  }

  /** Focus is on one of the rail's rows, the filter field, or a result. */
  export function hasRailFocus(): boolean {
    return !!(tree?.hasFocus() || inboxLens?.hasFocus() || projectsLens?.hasFocus() || filterField?.hasFocus() || filterList?.hasFocus());
  }
</script>

<svelte:window bind:innerWidth={size.windowWidth} onpointerdown={closeOverOnOutsidePress} />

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
  class:resizing={size.resizing}
  aria-label="Workspace"
  onkeydown={handleRailKeydown}
  style:width="{collapsed ? COLLAPSED_WIDTH : size.width}px"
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
        <DesktopsLoading {collapsed} />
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
            onPlanOpen={closeOver}
            onMenu={(x, y, items) => openContextMenu({ x, y, items })}
          />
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
    {#if !collapsed}<RailToast />{/if}
    <!-- The rail's one live region (§5.3): toasts, notices and the filter's count, at most one
         message per 2s (`rail-announcer`). -->
    <div class="sr-only" role="status" aria-live="polite" data-testid="rail-live">{railStore.announcement}</div>
    <!-- Slot B (§3.3): what the Inbox watches. Not shown at Inbox zero, which says it itself. -->
    {#if lens === 'inbox' && !collapsed && (inbox.lists.needs.length > 0 || inbox.lists.review.length > 0)}
      <InboxScope onDesktops={() => selectLens('sessions')} />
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
      onmousedown={size.handleResizeStart}
      ondblclick={size.handleResizeDblClick}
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
    tabs={orderTabs(LENSES, tabs.arrangement)}
    arrangement={tabs.arrangement}
    anchorRect={arrangeAt}
    onHide={tabs.hide}
    onMove={(id, step) => tabs.step(id, step, 'panel')}
    onReset={tabs.reset}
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

  .sidebar-btn:focus-visible {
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

  @media (prefers-reduced-motion: reduce) {
    .sidebar { transition: none; }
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
