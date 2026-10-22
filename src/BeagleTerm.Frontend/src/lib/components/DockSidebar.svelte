<script lang="ts">
  /**
   * The right rail: docked processes, as cards.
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
  import type { Desktop } from '$lib/types/desktop';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import {
    dockStore,
    DOCK_COLLAPSED_WIDTH,
    DOCK_MIN_WIDTH
  } from '$lib/stores/dock.svelte';
  import DockCard from './DockCard.svelte';
  import TaskPanel from './TaskPanel.svelte';
  import { taskStore } from '$lib/stores/tasks.svelte';

  interface Props {
    desktop: Desktop;
    onForeground: (processId: string) => void;
  }

  let { desktop, onForeground }: Props = $props();

  let resizing = $state(false);
  let stopDrag: (() => void) | null = null;

  const hasTasks = $derived(taskStore.tasksFor(desktop.id).length > 0);
  const dockedIds = $derived(dockStore.dockedFor(desktop.id));

  /**
   * Resolve ids to live processes, dropping any that no longer exist. Rendering is driven by
   * the DESKTOP's process list rather than by the stored ids alone, so a stale id can never
   * render an empty card — the store is reconciled separately, and this stays correct even
   * before that runs.
   */
  const dockedProcesses = $derived(
    dockedIds
      .map((id) => desktop.processes.find((p) => p.id === id))
      .filter((p): p is NonNullable<typeof p> => p !== undefined)
  );

  // Drop ids for processes the desktop no longer has. Done as an effect rather than during
  // render so the store is never written to while deriving what to draw.
  $effect(() => {
    const live = desktop.processes.map((p) => p.id);
    dockStore.reconcile(desktop.id, live);
  });

  function handleResizeStart(e: MouseEvent) {
    e.preventDefault();

    // The rail grows LEFTWARD, so a drag toward smaller x makes it wider — the sign is
    // inverted relative to the left sidebar's handle.
    const startX = e.clientX;
    const startWidth = dockStore.width;
    resizing = true;

    function onMove(ev: MouseEvent) {
      const raw = startWidth - (ev.clientX - startX);
      if (raw < DOCK_MIN_WIDTH - 30) {
        // Dragged well past the minimum: treat it as a request to collapse, the same
        // gesture the left sidebar uses.
        dockStore.setCollapsed(true);
        finish();
        return;
      }
      dockStore.setWidth(raw);
    }

    function finish() {
      window.removeEventListener('mousemove', onMove);
      window.removeEventListener('mouseup', finish);
      stopDrag = null;
      resizing = false;
    }

    stopDrag = finish;
    window.addEventListener('mousemove', onMove);
    window.addEventListener('mouseup', finish);
  }

  // A drag still in flight when this unmounts would strand two window listeners.
  $effect(() => () => stopDrag?.());
</script>

{#if dockedProcesses.length > 0 || hasTasks}
  <aside
    class="dock-sidebar"
    class:collapsed={dockStore.collapsed}
    class:resizing
    aria-label="Docked processes"
    style:width="{dockStore.collapsed ? DOCK_COLLAPSED_WIDTH : dockStore.width}px"
  >
    {#if !dockStore.collapsed}
      <!-- svelte-ignore a11y_no_static_element_interactions -->
      <div
        class="dock-resize-handle"
        onmousedown={handleResizeStart}
        ondblclick={() => dockStore.resetWidth()}
        title="Drag to resize · double-click to reset"
      ></div>
    {/if}

    <div class="dock-header">
      {#if !dockStore.collapsed}
        <span class="dock-title">Docked</span>
        <span class="dock-count">{dockedProcesses.length}</span>
      {/if}
      <button
        type="button"
        class="dock-collapse"
        title={dockStore.collapsed ? 'Expand dock' : 'Collapse dock'}
        aria-label={dockStore.collapsed ? 'Expand dock' : 'Collapse dock'}
        onclick={() => dockStore.toggleCollapsed()}
      >{dockStore.collapsed ? '«' : '»'}</button>
    </div>

    <div class="dock-cards">
      {#if !dockStore.collapsed}<TaskPanel desktopId={desktop.id} />{/if}
      {#each dockedProcesses as proc (proc.id)}
        <DockCard
          process={proc}
          isForeground={desktop.foregroundProcessId === proc.id}
          executing={desktopStore.isProcessExecuting(proc.id)}
          hasError={desktopStore.hasProcessError(proc.id)}
          collapsed={dockStore.collapsed}
          desktopId={desktop.id}
          desktopName={desktop.name}
          onActivate={() => onForeground(proc.id)}
          onRestore={() => {
            // Undock AND focus: restoring a process you then have to go find would be a
            // half-finished action.
            dockStore.undock(desktop.id, proc.id);
            onForeground(proc.id);
          }}
        />
      {/each}
    </div>
  </aside>
{/if}

<style>
  .dock-sidebar {
    position: relative;
    flex-shrink: 0;
    display: flex;
    flex-direction: column;
    background-color: var(--bg-secondary);
    border-left: 1px solid var(--border-color);
    overflow: hidden;
    transition: width 0.15s ease;
  }

  /* Suppress the width transition while dragging, or the rail lags the cursor. */
  .dock-sidebar.resizing {
    transition: none;
  }

  .dock-resize-handle {
    position: absolute;
    left: 0;
    top: 0;
    bottom: 0;
    width: 4px;
    cursor: ew-resize;
    z-index: 5;
  }

  .dock-resize-handle:hover {
    background-color: var(--accent-color, #4a9eff);
    opacity: 0.5;
  }

  .dock-header {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm, 6px);
    padding: 6px 8px;
    border-bottom: 1px solid var(--border-color);
  }

  .dock-title {
    font-size: 11px;
    text-transform: uppercase;
    letter-spacing: 0.04em;
    opacity: 0.7;
    flex: 1;
  }

  .dock-count {
    font-size: 10px;
    opacity: 0.6;
  }

  .dock-collapse {
    background: none;
    border: none;
    color: inherit;
    cursor: pointer;
    opacity: 0.7;
    font-size: 12px;
    padding: 0 2px;
  }

  .dock-collapse:hover {
    opacity: 1;
  }

  .dock-cards {
    display: flex;
    flex-direction: column;
    gap: 4px;
    padding: 6px;
    overflow-y: auto;
  }
</style>
