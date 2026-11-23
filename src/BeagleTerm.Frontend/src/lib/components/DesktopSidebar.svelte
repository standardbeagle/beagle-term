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
  import DesktopCard from './DesktopCard.svelte';
  import NotOpenSection from './rail/NotOpenSection.svelte';
  import ContextMenu from './ContextMenu.svelte';
  import ConnectionPicker from './ConnectionPicker.svelte';
  import ConnectionEditor from './ConnectionEditor.svelte';
  import type { ContextMenuItem } from './ContextMenu.svelte';
  import type { Desktop } from '$lib/types/desktop';
  import { buildDesktopMenu, remoteSessionManagerIdsOf } from '$lib/utils/desktop-menu';
  import { desktopConnectionIndicator } from '$lib/utils/desktop-aggregate';

  const PREF_KEY_WIDTH = 'sidebar.width';
  const PREF_KEY_COLLAPSED = 'sidebar.collapsed';
  const DEFAULT_WIDTH = 200;
  const MIN_WIDTH = 180;
  const MAX_WIDTH = 350;
  const COLLAPSED_WIDTH = 40;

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

  function getDesktopConnectionInfo(desktop: Desktop): { badge?: string; color?: string } {
    for (const proc of desktop.processes) {
      const sm = proc.sessionManagerId ? sessionManagerStore.getSessionManager(proc.sessionManagerId) : undefined;
      const kind = sm?.connectionKind ?? 'local';
      if (kind === 'local') continue;
      const host = sm?.connectionUri ? uriHost(sm.connectionUri) : '';
      const badge = host ? `${kind} ${host}` : kind;
      const profile = proc.connectionProfileId
        ? sessionStore.profiles.find((p) => p.id === proc.connectionProfileId)
        : undefined;
      return { badge, color: profile?.color };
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
        const w = parseInt(value, 10);
        if (Number.isFinite(w) && w >= MIN_WIDTH && w <= MAX_WIDTH) sidebarWidth = w;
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
  <nav> rather than <div>: the desktop switcher is the app's primary navigation,
  and without a landmark its contents sit outside any region (axe-core "region").
-->
<nav
  class="sidebar"
  class:collapsed={collapsed}
  class:resizing={resizing}
  aria-label="Desktops"
  style:width="{collapsed ? COLLAPSED_WIDTH : sidebarWidth}px"
>
  <div class="sidebar-content">
    <div class="sidebar-header">
      <button
        type="button"
        class="sidebar-btn new-btn tab-new"
        bind:this={newBtnEl}
        onclick={handleNewClick}
        title={hasProfiles ? 'New desktop or connection' : 'New desktop (Ctrl+T)'}
      >{collapsed ? '+' : '+ New'}</button>
    </div>
    <!--
      role="tablist" is required: each DesktopCard is a role="tab", and a tab
      without a tablist parent is an axe-core critical (aria-required-parent) —
      assistive tech cannot announce "tab 2 of 4" without the owning list.
    -->
    <div class="sidebar-cards tab-bar" role="tablist" aria-label="Desktops" aria-orientation="vertical">
      <!--
        An empty list is ambiguous by itself: it looks identical whether the backend genuinely has
        no desktops (it never does — LayoutService guarantees one) or the layout request was lost.
        Saying which, with the same Retry the main area offers, is the difference between "loading"
        and a window the user assumes is broken.
      -->
      {#if desktopStore.desktops.length === 0}
        <div class="sidebar-empty" data-testid="sidebar-desktops-empty">
          {#if restoreStatus.isBootstrapFailed}
            <span>Could not load your desktops.</span>
            <button type="button" class="sidebar-retry" onclick={() => restoreStatus.retry()}>
              Retry
            </button>
          {:else}
            <span>Loading desktops…</span>
          {/if}
        </div>
      {/if}
      {#each desktopStore.desktops as desktop, idx (desktop.id)}
        {@const worstState = sessionManagerStore.getWorstStateForProcesses(desktop.processes)}
        {@const hasRemote = sessionManagerStore.hasRemoteProcesses(desktop.processes)}
        {@const isActive = desktop.id === desktopStore.activeDesktopId}
        {@const executing = desktopStore.isDesktopExecuting(desktop.id)}
        {@const desktopHasError = desktopStore.hasDesktopError(desktop.id)}
        {@const sourceKind = desktopStore.getDesktopSourceKind(desktop.id)}
        {@const unreadCount = desktopStore.getDesktopUnreadCount(desktop.id)}
        {@const urgency = attentionStore.urgencyFor(desktop.id)}
        {@const connInfo = getDesktopConnectionInfo(desktop)}
        {@const fgProc = isActive ? desktop.processes.find(p => p.id === desktop.foregroundProcessId) : null}
        {@const fgSm = fgProc?.sessionManagerId ? sessionManagerStore.getSessionManager(fgProc.sessionManagerId) : null}
        {@const fgEnv = fgProc?.sessionId ? environmentStore.getInfo(fgProc.sessionId) : null}
        <DesktopCard
          {desktop}
          {isActive}
          {collapsed}
          {executing}
          hasError={desktopHasError}
          needsInput={urgency === 'needs-input'}
          hasNews={urgency === 'news'}
          {unreadCount}
          {sourceKind}
          canClose={desktopStore.desktops.length > 1}
          connectionIndicator={desktopConnectionIndicator(hasRemote, worstState)}
          connectionBadge={hasRemote ? connInfo.badge : undefined}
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

      <NotOpenSection {collapsed} />
    </div>
    <div class="sidebar-footer">

      <button
        type="button"
        class="sidebar-btn collapse-btn"
        onclick={toggleCollapse}
        title={collapsed ? 'Expand sidebar' : 'Collapse sidebar'}
      >{collapsed ? '\u25B6' : '\u25C0'}</button>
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
  .sidebar-empty {
    display: flex;
    flex-direction: column;
    gap: var(--spacing-xs);
    padding: var(--spacing-sm);
    color: var(--text-secondary);
    font-size: 0.85em;
    text-align: center;
  }

  .sidebar-retry {
    background: var(--bg-secondary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 2px 8px;
    cursor: pointer;
    font: inherit;
  }

  .sidebar {
    display: flex;
    flex-shrink: 0;
    background-color: var(--bg-secondary);
    border-right: 1px solid var(--border-color);
    position: relative;
    overflow: hidden;
    transition: width 0.15s ease;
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
    justify-content: flex-end;
    align-items: center;
    padding: var(--spacing-xs);
    border-bottom: 1px solid var(--border-color);
  }

  .sidebar.collapsed .sidebar-header {
    justify-content: center;
  }

  .sidebar-cards {
    flex: 1;
    overflow-y: auto;
    overflow-x: hidden;
  }

  .sidebar-footer {
    display: flex;
    align-items: center;
    gap: 2px;
    padding: var(--spacing-xs);
    border-top: 1px solid var(--border-color);
  }

  .sidebar.collapsed .sidebar-footer {
    flex-direction: column;
  }

  .sidebar-btn {
    flex: 1;
    padding: 4px var(--spacing-xs);
    background: transparent;
    border: none;
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.8);
    cursor: pointer;
    border-radius: var(--border-radius);
    transition: color 0.1s, background-color 0.1s;
    white-space: nowrap;
  }

  .sidebar-btn:hover {
    color: var(--fg-primary);
    background-color: var(--bg-hover, var(--bg-tertiary));
  }

  .new-btn {
    flex: 0 0 auto;
    padding: 5px 12px;
    background-color: var(--accent-blue);
    color: var(--bg-primary);
    font-weight: 600;
    border-radius: var(--border-radius);
  }

  .new-btn:hover {
    color: var(--bg-primary);
    background-color: color-mix(in srgb, var(--accent-blue) 85%, white);
  }

  .sidebar.collapsed .new-btn {
    padding: 5px 9px;
  }

  .collapse-btn {
    flex: 0;
    padding: 4px 6px;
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

  .resize-handle:hover {
    background-color: var(--accent-blue);
  }

  .resizing .resize-handle {
    background-color: var(--accent-blue);
  }
</style>
