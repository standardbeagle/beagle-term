<script lang="ts">
  /**
   * The placement controls a desktop process carries in its own header: split, move to another
   * desktop, dock — and, for a panel that can float, modal. One component for every panel that is a
   * desktop process (pane-actions.ts holds the acts), so the buttons never differ from one panel
   * kind to the next. A panel kind that cannot float passes no `modal`, and that button is absent.
   *
   * Leaving a modal is part of every other act: Split, Dock and Move each end it first, so the panel
   * is shown where it was asked to go.
   *
   * The grip (⋮⋮) carries the process to the dock by dragging (process-drag.svelte.ts): the Dock
   * button's act by pointer, touch or pen. It starts on the press, being a handle, and is absent for
   * a process already docked.
   *
   * A terminal block is drawn with these too (Terminal.svelte), without Split: a terminal lives in
   * the desktop's main panel, and a tile goes back into it (`merge`) rather than splitting. A
   * terminal that runs inline in a shell's transcript is not a desktop process of its own, so its
   * acts come in `inline` — the same buttons, done to the block (inline-pty-dock.ts).
   */
  import { paneActions } from '$lib/stores/pane-actions-live';
  import { processDrag } from '$lib/stores/process-drag-live';

  interface Props {
    desktopId: string;
    processId: string;
    /** The panel's modal presentation, when it has one. */
    modal?: { active: boolean; set(on: boolean): void };
    /** No Split button: a terminal's placements are the main panel, the dock and another desktop. */
    noSplit?: boolean;
    /** Puts a terminal tile back into the desktop's main panel; absent when nothing there can hold it. */
    merge?: () => void;
    /**
     * The acts of a terminal that is a block in `processId`'s transcript rather than a process of
     * its own: Dock and Move act on the block, never on the shell that holds it.
     */
    inline?: { dock(): void; move(toDesktopId: string): void };
  }

  let { desktopId, processId, modal, noSplit = false, merge, inline }: Props = $props();

  const own = $derived(paneActions.state(desktopId, processId));
  // A block is never split or docked itself; it shares only where the shell could move to.
  const pane = $derived(inline ? { split: false, docked: false, targets: own.targets } : own);

  function leaveModal() {
    if (modal?.active) modal.set(false);
  }

  function split() {
    leaveModal();
    paneActions.toggleSplit(desktopId, processId);
  }

  function dock() {
    leaveModal();
    if (inline) inline.dock();
    else paneActions.toggleDock(desktopId, processId);
  }

  function move(e: Event) {
    const select = e.currentTarget as HTMLSelectElement;
    const target = select.value;
    select.value = '';
    if (!target) return;
    leaveModal();
    if (inline) inline.move(target);
    else paneActions.moveTo(processId, target);
  }
</script>

<div class="pane-controls" role="group" aria-label="Placement" data-testid="pane-controls">
  {#if !pane.docked && !inline}
    <!-- The keyboard's way to the dock is the Dock button beside it (and Ctrl+Shift+D). -->
    <span
      class="grip"
      data-testid="pane-drag-handle"
      aria-hidden="true"
      title="Drag to the dock"
      onpointerdown={(e) => {
        e.stopPropagation();
        processDrag.press(e, desktopId, processId, {
          el: e.currentTarget as HTMLElement, immediate: true, beforeDock: leaveModal
        });
      }}>⋮⋮</span>
  {/if}
  {#if !noSplit && !inline}
  <button
    type="button"
    data-testid="pane-split"
    aria-pressed={pane.split}
    title={pane.split ? 'Unsplit: show it on its own' : 'Split beside what is in front'}
    aria-label={pane.split ? 'Unsplit' : 'Split'}
    onclick={split}
  >
    <svg viewBox="0 0 16 16" width="13" height="13" aria-hidden="true" focusable="false">
      <rect x="1.5" y="2.5" width="13" height="11" rx="1" fill="none" stroke="currentColor" stroke-width="1.3" />
      <path d="M8 2.5v11" stroke="currentColor" stroke-width="1.3" />
    </svg>
  </button>
  {/if}
  {#if merge}
    <button
      type="button"
      data-testid="pane-merge"
      title="Back into the main panel, as a block in the shell's transcript"
      aria-label="Into the main panel"
      onclick={() => { leaveModal(); merge(); }}
    >
      <svg viewBox="0 0 16 16" width="13" height="13" aria-hidden="true" focusable="false">
        <rect x="1.5" y="2.5" width="13" height="11" rx="1" fill="none" stroke="currentColor" stroke-width="1.3" />
        <rect x="4" y="7" width="8" height="4" fill="currentColor" />
      </svg>
    </button>
  {/if}
  {#if pane.targets.length > 0}
    <select
      class="move"
      data-testid="pane-move"
      title="Move to another desktop"
      aria-label="Move to another desktop"
      onchange={move}
    >
      <option value="">Move…</option>
      {#each pane.targets as d (d.id)}
        <option value={d.id}>{d.name}</option>
      {/each}
    </select>
  {/if}
  <button
    type="button"
    data-testid="pane-dock"
    aria-pressed={pane.docked}
    title={pane.docked ? 'Restore from the dock' : 'Dock to the right rail'}
    aria-label={pane.docked ? 'Restore from dock' : 'Dock'}
    onclick={dock}
  >
    <svg viewBox="0 0 16 16" width="13" height="13" aria-hidden="true" focusable="false">
      <rect x="1.5" y="2.5" width="13" height="11" rx="1" fill="none" stroke="currentColor" stroke-width="1.3" />
      <rect x="10" y="4.5" width="3" height="7" fill="currentColor" />
    </svg>
  </button>
  {#if modal}
    <button
      type="button"
      data-testid="pane-modal"
      aria-pressed={modal.active}
      title={modal.active ? 'Back to where it was' : 'Show as a modal over the desktop'}
      aria-label={modal.active ? 'Leave modal' : 'Modal'}
      onclick={() => modal.set(!modal.active)}
    >
      <svg viewBox="0 0 16 16" width="13" height="13" aria-hidden="true" focusable="false">
        <rect x="1.5" y="2.5" width="13" height="11" rx="1" fill="none" stroke="currentColor" stroke-width="1.3" stroke-dasharray="2 1.5" />
        <rect x="4" y="5" width="8" height="6" rx="0.5" fill="currentColor" />
      </svg>
    </button>
  {/if}
</div>

<style>
  .pane-controls {
    display: flex;
    align-items: center;
    gap: 2px;
    flex-shrink: 0;
  }

  .pane-controls button,
  .pane-controls select {
    background: none;
    border: 1px solid transparent;
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
    font-size: 11px;
    padding: 2px 4px;
    line-height: 1;
  }

  .pane-controls button {
    display: inline-flex;
    align-items: center;
  }

  .pane-controls button:hover,
  .pane-controls select:hover,
  .pane-controls button[aria-pressed='true'] {
    border-color: var(--border-color);
  }

  .grip {
    display: inline-flex;
    align-items: center;
    padding: 2px 3px;
    font-size: 11px;
    line-height: 1;
    color: var(--text-muted, #888);
    cursor: grab;
    touch-action: none;
    -webkit-user-select: none;
    user-select: none;
    border-radius: 3px;
  }

  .grip:hover {
    color: var(--text-primary);
    background-color: var(--bg-hover, rgba(127, 127, 127, 0.15));
  }

  .pane-controls select {
    max-width: 90px;
    background: var(--bg-primary);
  }
</style>
