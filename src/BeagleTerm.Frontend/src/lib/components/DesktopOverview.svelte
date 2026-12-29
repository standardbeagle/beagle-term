<script lang="ts">
  import ConsoleIcon from './ConsoleIcon.svelte';
  import type { Desktop } from '$lib/types/desktop';
  import type { ActivateRef } from '$lib/utils/rail-nodes';
  import { GOTO_ORB, GOTO_STATE_LABEL, desktopEntries, gotoWhere, type GotoEntry } from '$lib/utils/goto-entries';
  import { gotoLookups } from '$lib/utils/goto-lookups';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';

  interface Props {
    desktops: Desktop[];
    activeDesktopId: string | null;
    onSelectDesktop: (desktopId: string) => void;
    /** Opens a row: a shell, a terminal, or an agent running in one. */
    onOpen: (activate: ActivateRef) => void;
    onNewDesktop: () => void;
    onCloseDesktop: (desktopId: string) => void;
    onKillProcess: (desktopId: string, processId: string) => void;
    onClose: () => void;
  }

  let {
    desktops,
    activeDesktopId,
    onSelectDesktop,
    onOpen,
    onNewDesktop,
    onCloseDesktop,
    onKillProcess,
    onClose,
  }: Props = $props();

  let selectedDesktopIndex = $state(0);
  let selectedRowIndex = $state(-1);
  let cardRef: HTMLDivElement;

  $effect(() => { cardRef?.focus(); });
  // The arrow keys may choose a card outside the part of the list on screen: Enter and Delete act on it, so it is shown.
  $effect(() => {
    void selectedDesktopIndex;
    const chosen = selectedRowIndex >= 0 ? '.card-process.selected' : '.desktop-card.selected';
    cardRef?.querySelector(chosen)?.scrollIntoView?.({ block: 'nearest' });
  });

  // Every terminal and agent of a desktop, as Go to lists them; a list of its processes named only the shells.
  const lookups = gotoLookups();
  const rowsOf = $derived(new Map(desktops.map((d) => [d.id, desktopEntries(d, activeDesktopId, lookups)])));
  const rows = (desktop: Desktop): GotoEntry[] => rowsOf.get(desktop.id) ?? [];

  function handleKeydown(event: KeyboardEvent) {
    event.stopPropagation();
    const allCards = desktops.length + 1;

    switch (event.key) {
      case 'ArrowLeft':
        event.preventDefault();
        selectedDesktopIndex = (selectedDesktopIndex - 1 + allCards) % allCards;
        selectedRowIndex = -1;
        break;
      case 'ArrowRight':
        event.preventDefault();
        selectedDesktopIndex = (selectedDesktopIndex + 1) % allCards;
        selectedRowIndex = -1;
        break;
      case 'ArrowUp':
        event.preventDefault();
        if (selectedDesktopIndex < desktops.length) {
          const count = rows(desktops[selectedDesktopIndex]).length;
          if (count > 0) {
            selectedRowIndex = Math.max(-1, selectedRowIndex - 1);
          }
        }
        break;
      case 'ArrowDown':
        event.preventDefault();
        if (selectedDesktopIndex < desktops.length) {
          const count = rows(desktops[selectedDesktopIndex]).length;
          if (count > 0) {
            selectedRowIndex = Math.min(count - 1, selectedRowIndex + 1);
          }
        }
        break;
      case 'Enter':
        event.preventDefault();
        if (selectedDesktopIndex === desktops.length) {
          onNewDesktop();
          onClose();
        } else {
          const desktop = desktops[selectedDesktopIndex];
          const row = rows(desktop)[selectedRowIndex];
          if (row) {
            onOpen(row.activate);
          } else {
            onSelectDesktop(desktop.id);
          }
          onClose();
        }
        break;
      case 'Delete':
        event.preventDefault();
        if (selectedDesktopIndex < desktops.length) {
          const desktop = desktops[selectedDesktopIndex];
          // Only a row that is a process of the desktop: an agent inside a shell is not ended from here.
          const processId = rows(desktop)[selectedRowIndex]?.processId;
          if (processId) onKillProcess(desktop.id, processId);
        }
        break;
      case 'Escape':
        event.preventDefault();
        onClose();
        break;
    }

    if (event.ctrlKey && event.key === 't') {
      event.preventDefault();
      onNewDesktop();
    }

    if (event.ctrlKey && event.key === 'w') {
      event.preventDefault();
      if (selectedDesktopIndex < desktops.length) {
        onCloseDesktop(desktops[selectedDesktopIndex].id);
      }
    }
  }
</script>

<div class="overview-backdrop" onclick={onClose} role="presentation">
  <div
    class="overview-panel"
    onclick={(e) => e.stopPropagation()}
    onkeydown={handleKeydown}
    tabindex="-1"
    bind:this={cardRef}
    role="dialog"
  >
    <div class="overview-header">
      <span class="overview-title">Desktop Overview</span>
      <button class="overview-close" onclick={onClose}>Esc</button>
    </div>
    <!-- The arrow keys move between the cards (handleKeydown); Tab does not stop on them. -->
    <div class="overview-grid" data-roving>
      {#each desktops as desktop, i (desktop.id)}
        {@const fgProc = desktop.processes.find(p => p.id === desktop.foregroundProcessId)}
        {@const fgSmCwd = fgProc?.sessionManagerId ? sessionManagerStore.getSessionManager(fgProc.sessionManagerId)?.cwd : undefined}
        <div
          class="desktop-card"
          class:active={desktop.id === activeDesktopId}
          class:selected={i === selectedDesktopIndex}
          onclick={() => { onSelectDesktop(desktop.id); onClose(); }}
          onkeydown={handleKeydown}
          role="button"
          tabindex="-1"
        >
          <div class="card-header">{desktop.name}</div>
          <div class="card-processes">
            {#each rows(desktop) as row, j (row.key)}
              {@const where = gotoWhere(row)}
              <div
                class="card-process"
                class:selected={i === selectedDesktopIndex && j === selectedRowIndex}
                onclick={(e) => { e.stopPropagation(); onOpen(row.activate); onClose(); }}
                onkeydown={handleKeydown}
                role="button"
                tabindex="-1"
              >
                <span class="card-process-fg">{row.isForeground ? '*' : ' '}</span>
                {#if row.console}<span class="card-console" title={GOTO_STATE_LABEL[row.state]}><ConsoleIcon state={GOTO_ORB[row.state]} connecting={row.console.connecting} size="14px" /></span>{:else}<span class="card-process-state {row.state}" title={GOTO_STATE_LABEL[row.state]}></span>{/if}
                <span class="card-process-text">
                  <span class="card-process-name" title={row.name}>{row.name}</span>
                  {#if where}<span class="card-process-source" title={where}>{where}</span>{/if}
                </span>
                {#if row.state === 'needs-input'}<span class="card-process-needs">{GOTO_STATE_LABEL[row.state]}</span>{/if}
              </div>
            {/each}
            {#if rows(desktop).length === 0}
              <div class="card-empty">No processes</div>
            {/if}
          </div>
          {#if fgSmCwd}
            <div class="card-cwd">{fgSmCwd}</div>
          {/if}
        </div>
      {/each}

      <div
        class="desktop-card new-card"
        class:selected={selectedDesktopIndex === desktops.length}
        onclick={() => { onNewDesktop(); onClose(); }}
        onkeydown={handleKeydown}
        role="button"
        tabindex="-1"
      >
        <div class="new-card-content">+</div>
        <div class="new-card-label">New Desktop</div>
      </div>
    </div>
    <div class="overview-footer">
      Left/Right select desktop &middot; Up/Down select terminal &middot;
      Enter activate &middot; Ctrl+T new &middot; Ctrl+W close &middot; Esc dismiss
    </div>
  </div>
</div>

<style>
  .card-console { flex: none; display: grid; margin: 0 -3px; }
  .overview-backdrop {
    position: fixed;
    inset: 0;
    z-index: 100;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  .overview-panel {
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 12px;
    width: 90vw;
    max-width: 1000px;
    max-height: 80vh;
    display: flex;
    flex-direction: column;
    outline: none;
    box-shadow: 0 12px 48px rgba(0, 0, 0, 0.4);
  }

  .overview-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 16px 20px;
    border-bottom: 1px solid var(--border-color);
  }

  .overview-title {
    font-size: calc(16 * var(--px));
    font-weight: 600;
    color: var(--text-primary);
  }

  .overview-close {
    background: none;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    padding: 2px 8px;
    font-size: calc(11 * var(--px));
    color: var(--text-subtle);
    cursor: pointer;
  }

  .overview-grid {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(min(280px, 100%), 1fr));
    /* As high as its card. The cards clip, so an automatic row may shrink to nothing: ten desktops in a half-width
       window were ten empty bars, with the list still not scrolling. */
    grid-auto-rows: max-content;
    min-height: 0;
    overflow-wrap: anywhere;
    gap: 16px;
    padding: 20px;
    overflow-y: auto;
  }

  .desktop-card {
    background-color: var(--bg-secondary);
    border: 2px solid var(--border-color);
    border-radius: 8px;
    padding: 0;
    cursor: pointer;
    transition: border-color 0.15s;
    overflow: hidden;
  }

  .desktop-card:hover {
    border-color: var(--text-subtle);
  }

  .desktop-card.active {
    border-color: var(--accent);
  }

  .desktop-card.selected {
    border-color: var(--text-primary);
    box-shadow: 0 0 0 1px var(--text-primary);
  }

  .card-header {
    padding: 10px 12px;
    font-size: calc(13 * var(--px));
    font-weight: 600;
    color: var(--text-primary);
    border-bottom: 1px solid var(--border-color);
  }

  .card-processes {
    padding: 8px 0;
    min-height: 40px;
  }

  .card-process {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 3px 12px;
    font-size: calc(12 * var(--px));
    color: var(--text-muted);
  }

  .card-process.selected {
    background-color: var(--bg-tertiary);
    color: var(--text-primary);
  }

  .card-process-fg {
    font-family: monospace;
    width: 10px;
    color: var(--text-subtle);
  }

  .card-process-state {
    flex: none;
    width: 8px;
    height: 8px;
    border-radius: 50%;
    background: var(--text-subtle);
  }
  .card-process-state.needs-input { background: var(--intent-warning, #d4a017); }
  .card-process-state.working { background: var(--intent-success, #2e9e5b); }
  .card-process-state.disconnected { background: var(--intent-error, #d14343); }
  .card-process-state.unverified { background: transparent; box-shadow: inset 0 0 0 1px var(--text-muted, #888); }
  .card-process-state.exited { opacity: 0.4; }

  .card-process-text {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
  }

  .card-process-name,
  .card-process-source {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .card-process-source {
    font-size: calc(11 * var(--px, 1px));
    color: var(--text-subtle);
  }

  .card-process-needs {
    flex: none;
    color: var(--tx-warn);
  }

  .card-empty {
    padding: 8px 12px;
    font-size: calc(12 * var(--px));
    color: var(--text-subtle);
    font-style: italic;
  }

  .card-cwd {
    padding: 6px 12px;
    font-size: calc(11 * var(--px));
    color: var(--text-subtle);
    border-top: 1px solid var(--border-color);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .new-card {
    display: flex;
    flex-direction: column;
    align-items: center;
    justify-content: center;
    min-height: 120px;
    border-style: dashed;
  }

  .new-card-content {
    font-size: calc(32 * var(--px));
    color: var(--text-subtle);
  }

  .new-card-label {
    font-size: calc(13 * var(--px));
    color: var(--text-subtle);
    margin-top: 4px;
  }

  .overview-footer {
    padding: 12px 20px;
    font-size: calc(11 * var(--px));
    color: var(--text-subtle);
    border-top: 1px solid var(--border-color);
    text-align: center;
  }
</style>
