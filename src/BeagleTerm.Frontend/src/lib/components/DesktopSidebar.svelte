<script lang="ts">
  import { collapseHome, isCaseInsensitivePlatform } from '$lib/utils/path-display';
  import { onMount } from 'svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { environmentStore } from '$lib/stores/environment.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { uriHost } from '$lib/utils/source';
  import { restoreStatus } from '$lib/stores/restore-status.svelte';
  import { sessionStore } from '$lib/stores/session.svelte';
  import { attentionStore } from '$lib/stores/attention.svelte';
  import { send } from '$lib/stores/messages';
  import { loadUiPrefs } from '$lib/stores/ui-prefs';
  import DesktopRow, { type DesktopRowHost } from './rail/DesktopRow.svelte';
  import LensTabs, { type RailLens } from './rail/LensTabs.svelte';
  import RailIcon from './rail/rail-icons.svelte';
  import NotOpenSection from './rail/NotOpenSection.svelte';
  import ContextMenu from './ContextMenu.svelte';
  import ConnectionPicker from './ConnectionPicker.svelte';
  import ConnectionEditor from './ConnectionEditor.svelte';
  import type { ContextMenuItem } from './ContextMenu.svelte';
  import type { Desktop } from '$lib/types/desktop';
  import { buildDesktopMenu, remoteSessionManagerIdsOf } from '$lib/utils/desktop-menu';
  import { desktopConnectionIndicator } from '$lib/utils/desktop-aggregate';
  import {
    RAIL_COLLAPSED_WIDTH as COLLAPSED_WIDTH,
    RAIL_DEFAULT_WIDTH as DEFAULT_WIDTH,
    RAIL_MAX_WIDTH as MAX_WIDTH,
    RAIL_MIN_WIDTH as MIN_WIDTH,
    RAIL_PREF_COLLAPSED as PREF_KEY_COLLAPSED,
    RAIL_PREF_WIDTH as PREF_KEY_WIDTH,
    clampStoredRailWidth
  } from '$lib/utils/rail-width';

  /**
   * The rail's lenses (spec v11 §2.2). Phase 1b ships Sessions alone; Inbox and Projects join this
   * list in their own phases, and the header measures whatever is here.
   */
  const LENSES: RailLens[] = [
    { id: 'sessions', label: 'Sessions', icon: 'sessions', tip: 'Sessions — your desktops and what runs on them' }
  ];

  interface Props {
    onAttachSession?: () => void;
  }

  let { onAttachSession }: Props = $props();

  let collapsed = $state(false);
  let sidebarWidth = $state(DEFAULT_WIDTH);
  let resizing = $state(false);
  let stopDrag: (() => void) | null = null;
  let prefsLoaded = $state(false);

  let contextMenu = $state<{ x: number; y: number; items: ContextMenuItem[] } | null>(null);
  let renamingDesktopId = $state<string | null>(null);
  let pickerOpen = $state(false);
  let editorOpen = $state(false);
  let newBtnEl: HTMLButtonElement | undefined = $state();
  let lens = $state('sessions');

  let dragFromIndex = $state<number | null>(null);
  let dropTargetIndex = $state<number | null>(null);
  let dropPosition = $state<'above' | 'below' | null>(null);

  function handleCardDragStart(e: DragEvent, index: number) {
    dragFromIndex = index;
    if (e.dataTransfer) {
      e.dataTransfer.effectAllowed = 'move';
      e.dataTransfer.setData('text/plain', String(index));
    }
  }

  function handleCardDragOver(e: DragEvent, index: number) {
    if (dragFromIndex === null) return;
    e.preventDefault();
    if (e.dataTransfer) e.dataTransfer.dropEffect = 'move';

    const target = e.currentTarget as HTMLElement;
    const rect = target.getBoundingClientRect();
    const midY = rect.top + rect.height / 2;
    const pos = e.clientY < midY ? 'above' : 'below';

    dropTargetIndex = index;
    dropPosition = pos;
  }

  function handleCardDragLeave() {
    dropTargetIndex = null;
    dropPosition = null;
  }

  function handleCardDrop(e: DragEvent, index: number) {
    e.preventDefault();
    if (dragFromIndex === null) return;

    const target = e.currentTarget as HTMLElement;
    const rect = target.getBoundingClientRect();
    const midY = rect.top + rect.height / 2;
    let toIndex = e.clientY < midY ? index : index + 1;

    if (dragFromIndex < toIndex) toIndex--;
    if (toIndex < 0) toIndex = 0;
    if (toIndex >= desktopStore.desktops.length) toIndex = desktopStore.desktops.length - 1;

    desktopStore.reorderDesktops(dragFromIndex, toIndex);
    dragFromIndex = null;
    dropTargetIndex = null;
    dropPosition = null;
  }

  function handleCardDragEnd() {
    dragFromIndex = null;
    dropTargetIndex = null;
    dropPosition = null;
  }

  const hasProfiles = $derived(sessionStore.profiles.length > 0);

  function handleNewClick() {
    if (hasProfiles) {
      pickerOpen = !pickerOpen;
    } else {
      desktopStore.createDesktop();
    }
  }

  /** Where a desktop runs: its first remote session manager's host, else the kind (never empty). */
  function getDesktopConnectionInfo(desktop: Desktop): { host?: Omit<DesktopRowHost, 'state'>; color?: string } {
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

  // Any connected session manager — local included, despite the name (today's behaviour). A plain
  // boolean: it was a derived FUNCTION, which works only for as long as every reader remembers
  // to call it.
  const hasConnectedRemotes = $derived(sessionManagerStore.getConnectedSessionManagerIds().length > 0);

  function handleDesktopContextMenu(e: MouseEvent, desktopId: string) {
    e.preventDefault();

    const desktop = desktopStore.desktops.find(d => d.id === desktopId);
    if (!desktop) return;

    const items = buildDesktopMenu(
      {
        desktops: desktopStore.desktops.map((d) => ({ id: d.id, name: d.name, processCount: d.processes.length })),
        desktopId,
        hasConnectedRemotes,
        remoteSessionManagerIds: remoteSessionManagerIdsOf(desktop.processes, sessionManagerStore.isRemoteProcess),
        worstState: sessionManagerStore.getWorstStateForProcesses(desktop.processes)
      },
      {
        confirm: (message) => confirm(message),
        rename: (id) => { renamingDesktopId = id; },
        create: (name) => { desktopStore.createDesktop(name); },
        close: (id) => desktopStore.closeDesktop(id),
        reorder: (from, to) => desktopStore.reorderDesktops(from, to),
        attachSession: (id) => {
          desktopStore.setActiveDesktop(id);
          onAttachSession?.();
        },
        disconnect: (id) => sessionManagerStore.disconnect(id)
      }
    );
    if (!items) return;

    contextMenu = { x: e.clientX, y: e.clientY, items };
  }

  onMount(() => {
    // Only flip `prefsLoaded` once ALL keys have answered — otherwise the persist $effect fires
    // after the first reply and poisons the server with defaults for keys whose replies have not
    // arrived. A key that fails or goes silent leaves it false (nothing is persisted this
    // session) rather than overwriting a stored value nobody read; the requests are correlated
    // and bounded, so that is now an outcome instead of a wait that never ends.
    const lifetime = new AbortController();
    void loadUiPrefs([PREF_KEY_WIDTH, PREF_KEY_COLLAPSED], (key, value) => {
      if (value == null) return;
      if (key === PREF_KEY_WIDTH) {
        // A stored width is the user's choice and is kept, clamped to today's range (§7.7): the
        // 264 default is for a fresh install, not a reason to override a width someone dragged.
        const w = clampStoredRailWidth(value);
        if (w !== null) sidebarWidth = w;
      } else if (key === PREF_KEY_COLLAPSED) {
        collapsed = value === 'true';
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
    send('ui:pref:set', { key: PREF_KEY_COLLAPSED, value: String(collapsed) });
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
        collapsed = true;
        finish();
        return;
      }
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
    sidebarWidth = DEFAULT_WIDTH;
  }

  export function toggleCollapse() {
    collapsed = !collapsed;
  }
</script>

<!--
  <nav> rather than <div>: the rail is the app's primary navigation, and without a landmark its
  contents sit outside any region (axe-core "region"). Named "Workspace": it holds the lens
  switcher as well as the desktops, and "Desktops" is the name of the list inside it (§5.3).
-->
<nav
  class="sidebar"
  class:collapsed={collapsed}
  class:resizing={resizing}
  aria-label="Workspace"
  style:width="{collapsed ? COLLAPSED_WIDTH : sidebarWidth}px"
>
  <div class="sidebar-content">
    <div class="sidebar-header">
      {#if !collapsed}
        <LensTabs lenses={LENSES} selected={lens} onSelect={(id) => { lens = id; }} />
      {/if}
      <button
        type="button"
        class="sidebar-btn new-btn tab-new"
        bind:this={newBtnEl}
        onclick={handleNewClick}
        aria-label={hasProfiles ? 'New desktop or connection' : 'New desktop'}
        title={hasProfiles ? 'New desktop or connection' : 'New desktop (Ctrl+T)'}
      ><RailIcon name="plus" size={14} /></button>
    </div>
    <div
      class="sidebar-panel"
      role="tabpanel"
      id="rail-panel-sessions"
      aria-labelledby={collapsed ? undefined : 'rail-tab-sessions'}
      aria-label={collapsed ? 'Sessions' : undefined}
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
      <!--
        role="tablist" is required: each DesktopRow is a role="tab", and a tab without a tablist
        parent is an axe-core critical (aria-required-parent) — assistive tech cannot announce
        "tab 2 of 4" without the owning list. Tree roles arrive with child rows (§5.3).
        It holds tabs and nothing else (aria-required-children): the empty state and the not-open
        list sit beside it in the panel, which is what scrolls. With no rows yet it is aria-busy.
      -->
      <div
        class="sidebar-cards tab-bar"
        role="tablist"
        aria-label="Desktops"
        aria-orientation="vertical"
        aria-busy={desktopStore.desktops.length === 0}
      >
        {#each desktopStore.desktops as desktop, idx (desktop.id)}
          {@const worstState = sessionManagerStore.getWorstStateForProcesses(desktop.processes)}
          {@const hasRemote = sessionManagerStore.hasRemoteProcesses(desktop.processes)}
          {@const isActive = desktop.id === desktopStore.activeDesktopId}
          {@const executing = desktopStore.isDesktopExecuting(desktop.id)}
          {@const desktopHasError = desktopStore.hasDesktopError(desktop.id)}
          {@const unreadCount = desktopStore.getDesktopUnreadCount(desktop.id)}
          {@const urgency = attentionStore.urgencyFor(desktop.id)}
          {@const connInfo = getDesktopConnectionInfo(desktop)}
          {@const connection = desktopConnectionIndicator(hasRemote, worstState)}
          {@const fgProc = isActive ? desktop.processes.find(p => p.id === desktop.foregroundProcessId) : null}
          {@const fgSm = fgProc?.sessionManagerId ? sessionManagerStore.getSessionManager(fgProc.sessionManagerId) : null}
          {@const fgEnv = fgProc?.sessionId ? environmentStore.getInfo(fgProc.sessionId) : null}
          <DesktopRow
            {desktop}
            {isActive}
            {collapsed}
            {executing}
            hasError={desktopHasError}
            needsInput={urgency === 'needs-input'}
            hasNews={urgency === 'news'}
            {unreadCount}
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
            onActivate={() => { desktopStore.setActiveDesktop(desktop.id); attentionStore.clearDesktop(desktop.id); }}
            onClose={() => desktopStore.closeDesktop(desktop.id)}
            onRename={(newName) => desktopStore.renameDesktop(desktop.id, newName)}
            onRenameHandled={() => { renamingDesktopId = null; }}
            onContextMenu={(e) => handleDesktopContextMenu(e, desktop.id)}
            dragging={dragFromIndex === idx}
            dropPosition={dropTargetIndex === idx ? dropPosition : null}
            onDragStart={(e) => handleCardDragStart(e, idx)}
            onDragOver={(e) => handleCardDragOver(e, idx)}
            onDragLeave={handleCardDragLeave}
            onDrop={(e) => handleCardDrop(e, idx)}
            onDragEnd={handleCardDragEnd}
          />
        {/each}
      </div>

      <NotOpenSection {collapsed} />
    </div>
    <div class="sidebar-footer">
      <button
        type="button"
        class="sidebar-btn collapse-btn"
        onclick={toggleCollapse}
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
    onClose={() => { contextMenu = null; }}
  />
{/if}

{#if pickerOpen && newBtnEl}
  <ConnectionPicker
    anchorRect={newBtnEl.getBoundingClientRect()}
    {collapsed}
    onClose={() => { pickerOpen = false; }}
    onManageConnections={() => { editorOpen = true; }}
  />
{/if}

{#if editorOpen}
  <ConnectionEditor onClose={() => { editorOpen = false; }} />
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
  }

  .sidebar.collapsed .sidebar-header {
    justify-content: center;
    padding: 8px 0 6px;
  }

  .sidebar-panel {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    overflow-x: hidden;
    padding-bottom: 6px;
  }

  .sidebar-footer {
    display: flex;
    align-items: center;
    gap: 2px;
    padding: 4px 8px;
    border-top: 1px solid var(--border);
  }

  .sidebar.collapsed .sidebar-footer {
    justify-content: center;
    padding: 4px 0;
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
