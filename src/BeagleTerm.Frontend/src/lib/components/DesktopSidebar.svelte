<script lang="ts">
  import { collapseHome, isCaseInsensitivePlatform } from '$lib/utils/path-display';
  import { onMount, untrack } from 'svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { environmentStore } from '$lib/stores/environment.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { uriHost } from '$lib/utils/source';
  import { hostDesktopsStore, connectedHostUris } from '$lib/stores/host-desktops.svelte';
  import { restoreStatus } from '$lib/stores/restore-status.svelte';
  import { sessionStore } from '$lib/stores/session.svelte';
  import { attentionStore } from '$lib/stores/attention.svelte';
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

  // --- Desktops that other hosts own ----------------------------------------
  // A desktop lives on the daemon it runs on. These are the ones on hosts this window is connected
  // to; attaching opens one here without copying it. A host that cannot be asked stays listed,
  // greyed out — "could not ask" is never rendered as "has none".

  const hostUris = $derived(connectedHostUris(sessionManagerStore.sessionManagers.values()));
  const hostListings = $derived(hostUris.map((h) => hostDesktopsStore.listings[h]).filter(Boolean));

  // Re-list when the SET of connected hosts changes — keyed on a string, so a session-manager
  // change that leaves the set alone does not ask every host again. The refresh itself reads and
  // writes the store's own state, so it runs untracked: tracked, it re-triggers this effect forever.
  const hostKey = $derived(hostUris.join('|'));
  $effect(() => {
    void hostKey;
    untrack(() => void hostDesktopsStore.refreshConnected());
  });

  const openDesktopIds = $derived(new Set(desktopStore.desktops.map((d) => d.id)));

  function hostStatusText(status: string): string {
    if (status === 'unreachable') return 'unreachable';
    if (status === 'unsupported') return 'cannot own desktops yet';
    if (status === 'loading') return 'loading…';
    return '';
  }

  // --- Detached desktops (the reconnect list) ------------------------------

  const detached = $derived(desktopStore.detachedDesktops);
  let detachedExpanded = $state(true);

  /**
   * How long ago a desktop was detached, at the coarsest useful precision. The list is scanned,
   * not read: "2h ago" answers "is this the one I closed earlier" and a timestamp does not.
   */
  function describeAge(iso: string): string {
    const then = Date.parse(iso);
    if (Number.isNaN(then)) return 'unknown';
    const minutes = Math.max(0, Math.round((Date.now() - then) / 60000));
    if (minutes < 1) return 'just now';
    if (minutes < 60) return `${minutes}m ago`;
    const hours = Math.round(minutes / 60);
    if (hours < 24) return `${hours}h ago`;
    return `${Math.round(hours / 24)}d ago`;
  }

  /**
   * Shutting down ends work that is still running and cannot be undone, so it asks first — and
   * says how much is at stake, because "3 processes" is the difference between a stray shell and
   * an afternoon of work.
   *
   * When the stop cannot be verified — an unreachable host, or a record whose owning daemon is
   * gone — the backend keeps the desktop and every retry costs the full connect deadline. Offer
   * the deliberate escape: forget the rows anyway. Force is a second confirmation, never the
   * default, because it can leave work running on a host we can no longer reach.
   */
  async function confirmShutdown(id: string, name: string, processCount: number) {
    const running = processCount === 1 ? '1 process' : `${processCount} processes`;
    const detail = processCount > 0
      ? `\n\nThis ends ${running} still running on it. It cannot be undone.`
      : '\n\nThis cannot be undone.';
    if (!confirm(`Shut down "${name}"?${detail}`)) return;
    if (await desktopStore.shutdownDesktop(id)) return;
    if (confirm(
      `Could not stop everything on "${name}".\n\n`
      + 'Forget it anyway? Its recorded work will be removed. Anything still running on a host '
      + 'that cannot be reached keeps running, untracked. This cannot be undone.'
    )) {
      await desktopStore.shutdownDesktop(id, true);
    }
  }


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
          connectionIndicator={hasRemote ? (worstState ?? 'connected') : undefined}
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

      <!--
        Detached desktops. Closing a tab does not end its work — the sessions go on running in
        the daemon — so they have to be reachable, or that work is stranded where it can be
        neither seen nor stopped. Reattach brings one back with everything it had; shut down is
        the deliberate act that ends it.
      -->
      {#if !collapsed}
        <!--
          A host's own desktops, minus the ones already open here as tabs (attaching those again
          does nothing new). A host that cannot own desktops has nothing to offer and is not shown.
        -->
        {#each hostListings.filter((l) => l.status !== 'unsupported') as listing (listing.host)}
          {@const unopened = listing.desktops.filter((d) => !openDesktopIds.has(d.id))}
          <div class="host-section" data-testid="host-desktops" data-host={listing.host}>
            <div class="host-header" class:host-down={listing.status === 'unreachable' || listing.status === 'unsupported'}>
              <span>{uriHost(listing.host)}</span>
              {#if hostStatusText(listing.status)}
                <span class="host-count" data-testid="host-status">{hostStatusText(listing.status)}</span>
              {/if}
              <button
                type="button"
                class="host-action"
                title={`New desktop on ${uriHost(listing.host)}`}
                aria-label={`New desktop on ${uriHost(listing.host)}`}
                disabled={listing.status !== 'ok'}
                onclick={() => hostDesktopsStore.createOn(listing.host)}
              >＋</button>
            </div>
            <ul class="host-list" class:host-down={listing.status === 'unreachable' || listing.status === 'unsupported'}>
              {#each unopened as d (d.id)}
                <li class="host-item" data-desktop-id={d.id}>
                  <button
                    type="button"
                    class="host-name"
                    title={`Attach ${d.name}`}
                    disabled={listing.status !== 'ok' || listing.attaching !== null}
                    onclick={() => hostDesktopsStore.attach(listing.host, d.id)}
                  >
                    <span class="host-title">{d.name}</span>
                    <span class="host-meta">
                      {listing.attaching === d.id ? 'attaching…' : `${d.processCount} ${d.processCount === 1 ? 'process' : 'processes'}`}{d.detachedAt ? ' · detached' : ''}
                    </span>
                  </button>
                </li>
              {/each}
            </ul>
          </div>
        {/each}
      {/if}

      {#if detached.length > 0 && !collapsed}
        <div class="detached-section">
          <button
            type="button"
            class="detached-header"
            aria-expanded={detachedExpanded}
            onclick={() => (detachedExpanded = !detachedExpanded)}
          >
            <span class="detached-caret">{detachedExpanded ? '▾' : '▸'}</span>
            <span>Detached</span>
            <span class="detached-count">{detached.length}</span>
          </button>

          {#if detachedExpanded}
            <ul class="detached-list">
              {#each detached as d (d.id)}
                <li class="detached-item">
                  <button
                    type="button"
                    class="detached-name"
                    title={d.reattaching ? `Reattaching ${d.name}…` : `Reattach ${d.name}`}
                    disabled={d.reattaching}
                    onclick={() => desktopStore.reattachDesktop(d.id)}
                  >
                    <span class="detached-title">{d.name}</span>
                    <span class="detached-meta">
                      {#if d.reattaching}
                        reattaching…
                      {:else}
                        {d.processCount} {d.processCount === 1 ? 'process' : 'processes'} · {describeAge(d.detachedAt)}
                      {/if}
                    </span>
                  </button>
                  <button
                    type="button"
                    class="detached-action"
                    title={d.reattaching ? `Reattaching ${d.name}…` : `Reattach ${d.name}`}
                    aria-label={`Reattach ${d.name}`}
                    disabled={d.reattaching}
                    onclick={() => desktopStore.reattachDesktop(d.id)}
                  >⟳</button>
                  <button
                    type="button"
                    class="detached-action shutdown"
                    title={`Shut down ${d.name} — ends everything still running on it`}
                    aria-label={`Shut down ${d.name}`}
                    onclick={() => confirmShutdown(d.id, d.name, d.processCount)}
                  >⏻</button>
                </li>
              {/each}
            </ul>
          {/if}
        </div>
      {/if}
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

  /* --- Detached desktops (the reconnect list) ---------------------------- */

  .host-down {
    opacity: 0.5;
  }

  .detached-section {
    margin-top: 10px;
    border-top: 1px solid var(--border-color, #333);
    padding-top: 6px;
  }

  .detached-header {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
    background: none;
    border: none;
    padding: 4px 8px;
    cursor: pointer;
    color: var(--text-muted, #999);
    font-size: 0.72rem;
    text-transform: uppercase;
    letter-spacing: 0.04em;
  }

  .detached-header:hover {
    color: var(--text-primary, #eee);
  }

  .detached-caret {
    font-size: 0.6rem;
  }

  .detached-count {
    margin-left: auto;
    opacity: 0.8;
  }

  .detached-list {
    list-style: none;
    margin: 0;
    padding: 0;
  }

  .detached-item {
    display: flex;
    align-items: center;
    gap: 2px;
    padding: 2px 4px 2px 8px;
    border-radius: 4px;
  }

  .detached-item:hover {
    background: var(--bg-hover, #2a2a2a);
  }

  /* A detached desktop is deliberately quieter than a tab: it is still there, but it is not
     where you are. */
  .detached-name {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 1px;
    flex: 1;
    min-width: 0;
    background: none;
    border: none;
    padding: 3px 2px;
    cursor: pointer;
    text-align: left;
    color: var(--text-secondary, #bbb);
  }

  .detached-title {
    font-size: 0.82rem;
    max-width: 100%;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .detached-meta {
    font-size: 0.68rem;
    color: var(--text-muted, #888);
  }

  .detached-action {
    background: none;
    border: none;
    color: var(--text-muted, #999);
    cursor: pointer;
    padding: 2px 5px;
    border-radius: 4px;
    font-size: 0.8rem;
    line-height: 1;
    flex-shrink: 0;
  }

  .detached-action:hover {
    background: var(--bg-active, #383838);
    color: var(--intent-success, #6cc96c);
  }

  .host-section {
    margin-top: 10px;
    border-top: 1px solid var(--border-color, #333);
    padding-top: 6px;
  }

  .host-header {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
    background: none;
    border: none;
    padding: 4px 8px;
    cursor: pointer;
    color: var(--text-muted, #999);
    font-size: 0.72rem;
    text-transform: uppercase;
    letter-spacing: 0.04em;
  }

  .host-header:hover {
    color: var(--text-primary, #eee);
  }

  .host-count {
    margin-left: auto;
    opacity: 0.8;
  }

  .host-list {
    list-style: none;
    margin: 0;
    padding: 0;
  }

  .host-item {
    display: flex;
    align-items: center;
    gap: 2px;
    padding: 2px 4px 2px 8px;
    border-radius: 4px;
  }

  .host-item:hover {
    background: var(--bg-hover, #2a2a2a);
  }

  /* A detached desktop is deliberately quieter than a tab: it is still there, but it is not
     where you are. */
  .host-name {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 1px;
    flex: 1;
    min-width: 0;
    background: none;
    border: none;
    padding: 3px 2px;
    cursor: pointer;
    text-align: left;
    color: var(--text-secondary, #bbb);
  }

  .host-title {
    font-size: 0.82rem;
    max-width: 100%;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .host-meta {
    font-size: 0.68rem;
    color: var(--text-muted, #888);
  }

  .host-action {
    background: none;
    border: none;
    color: var(--text-muted, #999);
    cursor: pointer;
    padding: 2px 5px;
    border-radius: 4px;
    font-size: 0.8rem;
    line-height: 1;
    flex-shrink: 0;
  }

  .host-action:hover {
    background: var(--bg-active, #383838);
    color: var(--intent-success, #6cc96c);
  }

  .detached-action.shutdown:hover {
    color: var(--intent-error, #e06c6c);
  }
</style>
