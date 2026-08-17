<script lang="ts">
  import { collapseHome, isCaseInsensitivePlatform } from '$lib/utils/path-display';
  import { onMount } from 'svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { environmentStore } from '$lib/stores/environment.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { sessionStore } from '$lib/stores/session.svelte';
  import { send, on } from '$lib/stores/messages';
  import DesktopCard from './DesktopCard.svelte';
  import ContextMenu from './ContextMenu.svelte';
  import ConnectionPicker from './ConnectionPicker.svelte';
  import ConnectionEditor from './ConnectionEditor.svelte';
  import type { ContextMenuItem } from './ContextMenu.svelte';
  import type { Desktop } from '$lib/types/desktop';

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
      const kindLabel = kind.toUpperCase();
      const host = sm?.connectionUri?.replace(/^[a-z]+:\/\//, '') ?? '';
      const badge = host ? `${kindLabel} ${host}` : kindLabel;
      const profile = proc.connectionProfileId
        ? sessionStore.profiles.find((p) => p.id === proc.connectionProfileId)
        : undefined;
      return { badge, color: profile?.color };
    }
    return {};
  }

  const hasConnectedRemotes = $derived(() => {
    return sessionManagerStore.getConnectedSessionManagerIds().length > 0;
  });

  function handleDesktopContextMenu(e: MouseEvent, desktopId: string) {
    e.preventDefault();

    const desktop = desktopStore.desktops.find(d => d.id === desktopId);
    if (!desktop) return;

    const desktops = desktopStore.desktops;
    const idx = desktops.findIndex(d => d.id === desktopId);
    const hasRunningProcesses = desktop.processes.length > 0;
    const hasRemote = sessionManagerStore.hasRemoteProcesses(desktop.processes);
    const items: ContextMenuItem[] = [];

    items.push({
      label: 'Rename',
      action: () => { renamingDesktopId = desktopId; }
    });

    items.push({
      label: 'Duplicate',
      action: () => {
        desktopStore.createDesktop(desktop.name + ' (copy)');
      }
    });

    items.push({
      label: 'Close',
      disabled: desktops.length <= 1,
      action: () => {
        if (hasRunningProcesses && !confirm(`"${desktop.name}" has ${desktop.processes.length} running process(es). Close anyway?`)) {
          return;
        }
        desktopStore.closeDesktop(desktopId);
      }
    });

    items.push({
      label: 'Close All Others',
      disabled: desktops.length <= 1,
      action: () => {
        const others = desktops.filter(d => d.id !== desktopId);
        const othersWithProcesses = others.filter(d => d.processes.length > 0);
        if (othersWithProcesses.length > 0 && !confirm(`${othersWithProcesses.length} other desktop(s) have running processes. Close all others anyway?`)) {
          return;
        }
        for (const other of others) {
          desktopStore.closeDesktop(other.id);
        }
      }
    });

    items.push({
      label: 'Move to Top',
      disabled: idx === 0,
      action: () => { desktopStore.reorderDesktops(idx, 0); }
    });

    items.push({
      label: 'Move to Bottom',
      disabled: idx === desktops.length - 1,
      action: () => { desktopStore.reorderDesktops(idx, desktops.length - 1); }
    });

    if (hasConnectedRemotes()) {
      items.push({
        label: 'Attach Session',
        action: () => {
          desktopStore.setActiveDesktop(desktopId);
          onAttachSession?.();
        }
      });
    }

    if (hasRemote) {
      const remoteSmIds = new Set<string>();
      for (const proc of desktop.processes) {
        if (proc.sessionManagerId && sessionManagerStore.isRemoteProcess(proc)) {
          remoteSmIds.add(proc.sessionManagerId);
        }
      }

      if (remoteSmIds.size > 0) {
        const worstState = sessionManagerStore.getWorstStateForProcesses(desktop.processes);
        const alreadyDisconnected = worstState === 'disconnected' || worstState === 'failed';

        items.push({
          label: 'Detach',
          disabled: alreadyDisconnected,
          action: () => {
            for (const id of remoteSmIds) {
              sessionManagerStore.disconnect(id);
            }
          }
        });
      }
    }

    contextMenu = { x: e.clientX, y: e.clientY, items };
  }

  onMount(() => {
    let destroyed = false;
    // Track which pref keys have replied. Only flip `prefsLoaded` once ALL
    // expected keys have been seen — otherwise the persist $effect will fire
    // after the first reply and poison the server with default values for
    // keys whose replies haven't arrived yet.
    const expectedKeys = new Set<string>([PREF_KEY_WIDTH, PREF_KEY_COLLAPSED]);
    const receivedKeys = new Set<string>();

    const unsub = on<{ key: string; value: string | null }>('ui:pref:value', (p) => {
      if (destroyed) return;
      if (p.key === PREF_KEY_WIDTH && p.value != null) {
        const w = parseInt(p.value, 10);
        if (Number.isFinite(w) && w >= MIN_WIDTH && w <= MAX_WIDTH) sidebarWidth = w;
      } else if (p.key === PREF_KEY_COLLAPSED && p.value != null) {
        collapsed = p.value === 'true';
      }
      if (expectedKeys.has(p.key)) {
        receivedKeys.add(p.key);
        if (receivedKeys.size >= expectedKeys.size) {
          prefsLoaded = true;
        }
      }
    });

    send('ui:pref:get', { key: PREF_KEY_WIDTH });
    send('ui:pref:get', { key: PREF_KEY_COLLAPSED });

    return () => {
      destroyed = true;
      unsub();
    };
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
        resizing = false;
        window.removeEventListener('mousemove', onMouseMove);
        window.removeEventListener('mouseup', onMouseUp);
        return;
      }
      sidebarWidth = Math.min(MAX_WIDTH, rawWidth);
    }

    function onMouseUp() {
      resizing = false;
      window.removeEventListener('mousemove', onMouseMove);
      window.removeEventListener('mouseup', onMouseUp);
    }

    window.addEventListener('mousemove', onMouseMove);
    window.addEventListener('mouseup', onMouseUp);
  }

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
      {#each desktopStore.desktops as desktop, idx (desktop.id)}
        {@const worstState = sessionManagerStore.getWorstStateForProcesses(desktop.processes)}
        {@const hasRemote = sessionManagerStore.hasRemoteProcesses(desktop.processes)}
        {@const isActive = desktop.id === desktopStore.activeDesktopId}
        {@const executing = desktopStore.isDesktopExecuting(desktop.id)}
        {@const desktopHasError = desktopStore.hasDesktopError(desktop.id)}
        {@const sourceKind = desktopStore.getDesktopSourceKind(desktop.id)}
        {@const unreadCount = desktopStore.getDesktopUnreadCount(desktop.id)}
        {@const connInfo = getDesktopConnectionInfo(desktop)}
        {@const fgProc = isActive ? desktop.processes.find(p => p.id === desktop.foregroundProcessId) : null}
        {@const fgSm = fgProc?.sessionManagerId ? sessionManagerStore.getSessionManager(fgProc.sessionManagerId) : null}
        {@const fgEnv = fgProc?.sessionId ? environmentStore.getInfo(fgProc.sessionId) : null}
        {@const fgSmIsLocal = !fgSm || fgSm.connectionKind === 'local'}
        <DesktopCard
          {desktop}
          {isActive}
          {collapsed}
          {executing}
          hasError={desktopHasError}
          {unreadCount}
          {sourceKind}
          canClose={desktopStore.desktops.length > 1}
          connectionIndicator={hasRemote ? (worstState ?? 'connected') : undefined}
          connectionBadge={hasRemote ? connInfo.badge : undefined}
          profileColor={connInfo.color}
          gitBranch={isActive ? fgEnv?.gitBranch : undefined}
          cwd={isActive
            ? collapseHome(
                fgSmIsLocal ? fgEnv?.cwd : (fgSm?.cwd ?? fgEnv?.cwd),
                fgSm?.env?.home ?? fgEnv?.home,
                isCaseInsensitivePlatform(fgSm?.env?.platform ?? fgEnv?.platform),
              ) || undefined
            : undefined}
          renameRequested={renamingDesktopId === desktop.id}
          onActivate={() => desktopStore.setActiveDesktop(desktop.id)}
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
