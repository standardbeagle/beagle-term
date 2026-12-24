<script lang="ts">
  /**
   * The placement controls a desktop process carries in its own header. One component for every
   * panel that is a desktop process (pane-actions.ts holds the acts), so the buttons never differ
   * from one panel kind to the next.
   *
   * What is used often stays on the header: Split right / Split down (a new terminal in the new
   * half — tmux split-window's path through the desktop's pane layout, as `bctl desktop split`
   * and the fake tmux use), Zoom while it is one of a layout's panes — herdr desktop's pane-header
   * buttons, in its order and with its glyphs (PaneSplitButtons), shown while the header is hovered
   * or focused — and Dock. What is used rarely is under ⋯: Move to another desktop, Show
   * beside what is in front / Show alone, Into the main panel, Modal. The menu is ContextMenu —
   * role="menu", the first item focused on open, arrows / Home / End between items, Escape or Tab
   * closes it and the focus goes back to ⋯.
   *
   * Leaving a modal is part of every other act: Split, Dock and Move each end it first, so the panel
   * is shown where it was asked to go.
   *
   * The grip (⋮⋮) carries the process to the dock by dragging (process-drag.svelte.ts): the Dock
   * button's act by pointer, touch or pen. It starts on the press, being a handle, and is absent for
   * a process already docked.
   *
   * A terminal tile passes `noSplit`: it has no "Show beside what is in front" (its place is the main
   * panel, and `merge` is its way back there), but it does split into a new terminal. A terminal
   * that runs inline in a shell's transcript is not a desktop process of its own, so its acts come in
   * `inline` — Dock and Move, done to the block (inline-pty-dock.ts), and a grip that carries the
   * block (lifted into a tile at the release, `inline.drag`) — and it never splits: splitting
   * belongs to the desktop's panes, not to blocks inside a transcript.
   */
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { cliOf } from '$lib/stores/console.svelte';
  import { desktopShutdowns } from '$lib/stores/desktop-shutdowns.svelte';
  import { paneActions } from '$lib/stores/pane-actions-live';
  import { processDrag } from '$lib/stores/process-drag-live';
  import { portal } from '$lib/actions/portal';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';
  import PaneSplitButtons from './PaneSplitButtons.svelte';
  import { closeActFor } from '$lib/stores/process-close';

  interface Props {
    desktopId: string;
    processId: string;
    /** The panel's modal presentation, when it has one. */
    modal?: { active: boolean; set(on: boolean): void };
    /** No "Show beside what is in front": a terminal's placements are the main panel, the dock and another desktop. */
    noSplit?: boolean;
    /** Puts a terminal tile back into the desktop's main panel; absent when nothing there can hold it. */
    merge?: () => void;
    /**
     * The acts of a terminal that is a block in `processId`'s transcript rather than a process of
     * its own: Dock and Move act on the block, never on the shell that holds it.
     */
    inline?: {
      dock(): void;
      move(toDesktopId: string): void;
      /**
       * Its grip: the block is carried under a stand-in id and becomes a tile at the release
       * (`lift`, inline-pty-dock liftTerminal), which the drop then places — a pane, the dock or
       * another desktop.
       */
      drag?: { id: string; label: string; lift(): string | null };
    };
    /**
     * The tile header's own acts (Stop, Fullscreen, Earlier output, Location…, Copy path), first in this ⋯ menu:
     * one ⋯ per header (core-state UI, Decision 2).
     */
    extraItems?: ContextMenuItem[];
    /** In a tile header: the grip, splits and Dock recede to the hover row; ⋯ is always drawn. */
    recede?: boolean;
  }

  let { desktopId, processId, modal, noSplit = false, merge, inline, extraItems = [], recede = false }: Props = $props();

  // The desktop's CLI (docs/features/cli.md, Decision 7) is never docked, moved or dragged, and closing it is closing
  // the desktop: its ⋯ offers Close desktop and Shut down desktop…, the existing acts.
  const desktopRow = $derived(desktopStore.desktops.find((d) => d.id === desktopId));
  const isCli = $derived(!inline && cliOf(desktopRow)?.id === processId);

  const own = $derived(paneActions.state(desktopId, processId));
  // A block is never split or docked itself; it shares only where the shell could move to.
  const pane = $derived(inline ? { split: false, docked: false, zoomed: false, targets: own.targets } : own);
  // A docked process is drawn from its card, not in a pane: there is no half to split.
  const canSplitNew = $derived(!inline && !pane.docked);

  let moreButton: HTMLButtonElement | undefined = $state();
  let menu = $state<{ x: number; y: number } | null>(null);

  function leaveModal() {
    if (modal?.active) modal.set(false);
  }

  function dock() {
    leaveModal();
    if (inline) inline.dock();
    else paneActions.toggleDock(desktopId, processId);
  }

  function moveTo(target: string) {
    leaveModal();
    if (inline) inline.move(target);
    else paneActions.moveTo(processId, target);
  }

  const items = $derived.by((): ContextMenuItem[] => {
    const out: ContextMenuItem[] = [...extraItems];
    // Also here, not only on the header: a narrow tile has no room for its buttons (TileHeader).
    if (recede && canSplitNew) {
      const split = (side: 'right' | 'down') => { leaveModal(); paneActions.splitNew(desktopId, processId, side); };
      out.push({ label: 'Split right', title: 'A new terminal beside this one', testId: 'pane-menu-split-right', action: () => split('right') });
      out.push({ label: 'Split down', title: 'A new terminal below this one', testId: 'pane-menu-split-down', action: () => split('down') });
      if (pane.split) {
        out.push({
          label: pane.zoomed ? 'Show all panes' : 'Zoom', title: pane.zoomed ? 'Back to every pane' : 'This pane alone, the others kept',
          testId: 'pane-menu-zoom', action: () => paneActions.toggleZoom(desktopId, processId)
        });
      }
    }
    if (isCli) {
      out.push({
        label: 'Close desktop', title: 'Close the desktop: it keeps running and stays listed in the sidebar',
        testId: 'cli-close-desktop', action: () => { leaveModal(); desktopStore.closeDesktop(desktopId); }
      });
      out.push({
        label: 'Shut down desktop…', title: 'End the desktop and everything it runs (asks first)',
        testId: 'cli-shutdown-desktop',
        action: () => { leaveModal(); void desktopShutdowns.one({ id: desktopId, name: desktopRow?.name ?? 'this desktop' }); }
      });
      return out;
    }
    if (recede) {
      out.push({ label: pane.docked ? 'Restore from the dock' : 'Dock', testId: 'pane-menu-dock', action: dock });
    }
    out.push(...pane.targets.map((d) => ({
      label: `Move to ${d.name}`,
      title: `Move to the desktop "${d.name}", still running`,
      testId: 'pane-move-to',
      action: () => moveTo(d.id)
    })));
    if (!noSplit && !inline) {
      out.push({
        label: pane.split ? 'Show alone' : 'Show beside what is in front',
        title: pane.split ? 'Unsplit: show it on its own' : 'Split beside what is in front',
        testId: 'pane-split',
        action: () => { leaveModal(); paneActions.toggleSplit(desktopId, processId); }
      });
    }
    if (merge) {
      out.push({
        label: 'Into the main panel',
        title: "Back into the main panel, as a block in the shell's transcript",
        testId: 'pane-merge',
        action: () => { leaveModal(); merge(); }
      });
    }
    if (modal) {
      out.push({
        label: modal.active ? 'Back to where it was' : 'Show as a modal',
        title: modal.active ? 'Leave the modal' : 'Show as a modal over the desktop',
        testId: 'pane-modal',
        action: () => modal.set(!modal.active)
      });
    }
    // Close, last: the rail's Close, same name and same act (process-close.ts). A block inside a
    // shell's transcript is not a process of its own; its Stop is on its header.
    const close = inline ? null : closeActFor(desktopId, processId);
    if (close) {
      out.push({
        label: close.label,
        title: close.title,
        testId: 'pane-menu-close',
        action: () => { leaveModal(); closeActFor(desktopId, processId)?.run(); }
      });
    }
    return out;
  });

  function openMenu() {
    if (!moreButton) return;
    const r = moreButton.getBoundingClientRect();
    menu = { x: r.left, y: r.bottom + 2 };
  }

  function closeMenu() {
    // Back to ⋯ before the menu goes, so the focus never falls to the page in between.
    moreButton?.focus({ preventScroll: true });
    menu = null;
  }
</script>

<div class="pane-controls" role="group" aria-label="Placement" data-testid="pane-controls">
  {#if !pane.docked && !inline && !isCli}
    <!-- The keyboard's way to the dock is the Dock button beside it (and Ctrl+Shift+D). -->
    <span
      class="grip"
      class:pane-reveal={recede}
      data-testid="pane-drag-handle"
      aria-hidden="true"
      title="Drag to a pane, the dock or another desktop"
      onpointerdown={(e) => {
        e.stopPropagation();
        processDrag.press(e, desktopId, processId, {
          el: e.currentTarget as HTMLElement, immediate: true, beforeDock: leaveModal
        });
      }}>⋮⋮</span>
  {:else if inline?.drag}
    {@const carry = inline.drag}
    <span
      class="grip"
      class:pane-reveal={recede}
      data-testid="pane-drag-handle"
      aria-hidden="true"
      title="Drag to a pane, the dock or another desktop"
      onpointerdown={(e) => {
        e.stopPropagation();
        processDrag.press(e, desktopId, carry.id, {
          el: e.currentTarget as HTMLElement, immediate: true, label: carry.label, resolve: carry.lift
        });
      }}>⋮⋮</span>
  {/if}
  {#if canSplitNew}
    <PaneSplitButtons {desktopId} {processId} beforeSplit={leaveModal}
      zoom={pane.split ? { zoomed: pane.zoomed, toggle: () => paneActions.toggleZoom(desktopId, processId) } : undefined} />
  {/if}
  {#if !isCli}
  <button
    type="button"
    class:pane-reveal={recede}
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
  {/if}
  {#if items.length > 0}
    <button
      type="button"
      class="more"
      class:header-icon={recede}
      data-testid="pane-more"
      bind:this={moreButton}
      aria-haspopup="menu"
      aria-expanded={menu !== null}
      title={recede ? 'More: Stop, Fullscreen, Location, Dock, Move and Close' : 'More: move to another desktop, other placements, and Close'}
      aria-label={recede ? 'More actions' : 'More placement actions'}
      onclick={() => (menu ? closeMenu() : openMenu())}
    >
      <svg viewBox="0 0 16 16" width="13" height="13" aria-hidden="true" focusable="false">
        <circle cx="3.5" cy="8" r="1.3" fill="currentColor" />
        <circle cx="8" cy="8" r="1.3" fill="currentColor" />
        <circle cx="12.5" cy="8" r="1.3" fill="currentColor" />
      </svg>
    </button>
  {/if}
</div>

{#if menu}
  <!-- On the body: a pane's box must not clip the menu or capture its position. -->
  <div use:portal data-testid="pane-menu">
    <ContextMenu {items} x={menu.x} y={menu.y} label="Placement" onClose={closeMenu} />
  </div>
{/if}

<style>
  .pane-controls {
    display: flex;
    align-items: center;
    gap: 2px;
    flex-shrink: 0;
  }

  .pane-controls button {
    display: inline-flex;
    align-items: center;
    background: none;
    border: 1px solid transparent;
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
    font-size: 11px;
    padding: 2px 4px;
    line-height: 1;
  }

  .pane-controls button:hover,
  .pane-controls button:focus-visible,
  .pane-controls button[aria-pressed='true'],
  .pane-controls button[aria-expanded='true'] {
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
</style>
