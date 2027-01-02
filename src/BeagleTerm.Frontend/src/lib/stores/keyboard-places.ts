import { tick } from 'svelte';
import { centerFocus } from '$lib/stores/center-focus.svelte';
import { dockStore } from '$lib/stores/dock.svelte';
import { entrySelection } from '$lib/utils/dock-nav';
import { planView } from '$lib/stores/plan-view.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { railStore } from '$lib/stores/rail.svelte';

interface PlaceRefs {
  /** The terminal of the desktop on screen. */
  terminal(): { frontTerminal?(): string | null } | null | undefined;
  rail(): { hasRailFocus(): boolean; focusRail(): void } | undefined;
}

/** The ways into the dock and the rail from the keyboard, and back to the work. */
export function createKeyboardPlaces(refs: PlaceRefs) {
  // --- The dock (keybindings.svelte.ts dock:send / dock:focus / `dock`) ---
  /**
   * Ctrl+Shift+D, and the leader's Send to dock: the terminal with the keyboard goes to the dock, else the one
   * in front (dock-chord.ts), and the keyboard goes to whatever is in front now (its input, terminal
   * or chat) — the docked one just left the screen, and focus must not be left on nothing. Nothing to
   * dock is said, never answered by moving something else. On finished output it clears instead.
   */
  function sendFrontToDock() {
    const focused = document.activeElement;
    const block = focused?.closest?.('.execution-block');
    const blockId = block?.getAttribute('data-execution-id') ?? null;
    const focusedTerminal = block?.querySelector('.inline-pty:not(.exited)') ? blockId : null;
    const outcome = desktopStore.sendToDock({
      cardProcessId: focused?.closest?.<HTMLElement>('.dock-card')?.dataset.processId ?? null,
      executionId: focusedTerminal ?? refs.terminal()?.frontTerminal?.() ?? null,
      blockId: focusedTerminal ? null : blockId
    });
    if (outcome.docked || outcome.cleared) centerFocus.request(outcome.desktopId);
    else notificationStore.showToast(outcome.title, outcome.detail, 'info', { groupKey: 'dock:send' });
  }

  /**
   * Ctrl+Shift+F: into the active desktop's dock, on its most recently docked card. Remembers
   * where the keyboard was so Esc goes back there. An empty dock only says so.
   */
  function focusDock() {
    const desktopId = desktopStore.activeDesktopId;
    if (!desktopId) return;
    // Only ids with a card: the dock record is reconciled against the desktop after render.
    const live = desktopStore.activeDesktop?.processes ?? [];
    const ids = dockStore.dockedFor(desktopId).filter((id) => live.some((p) => p.id === id));
    const active = document.activeElement as HTMLElement | null;
    const fromInside = !!active?.closest?.('.dock-sidebar');
    if (!dockStore.requestFocus(desktopId, entrySelection(ids, dockStore.lastDockedFor(desktopId)))) {
      notificationStore.showToast('Nothing docked', 'Ctrl+Shift+D sends the process in front to the dock.', 'info',
        { demand: 'Ambient', groupKey: 'dock:empty' });
      return;
    }
    if (!fromInside) dockStore.rememberReturn(active);
  }

  /** Esc in the dock: back to where the keyboard was, else this desktop's front. */
  function leaveDock() {
    const back = dockStore.takeReturn();
    if (back?.isConnected) back.focus();
    if (!back || document.activeElement !== back) centerFocus.request(desktopStore.activeDesktopId);
  }

  // --- The rail and the work surface (spec v11 §5.1 Rule 3) ---
  /** Back from the rail to where the user came from, else this desktop's command input. */
  function leaveRail() {
    const back = railStore.takeReturn();
    if (back?.isConnected) back.focus();
    if (!back || document.activeElement !== back) centerFocus.request(desktopStore.activeDesktopId);
  }

  /** Ctrl+Shift+B: into the rail, remembering where from; from the rail, back there. */
  function toggleRailFocus() {
    if (refs.rail()?.hasRailFocus()) {
      leaveRail();
      return;
    }
    railStore.rememberReturn(document.activeElement as HTMLElement | null);
    refs.rail()?.focusRail();
  }

  /**
   * Enter on a rail row (or a click on one): the desktop it opened is where the keyboard goes
   * next. A desktop with no command input yet (the connection picker) still takes focus OUT of
   * the rail, so the global keys (Ctrl+Up/Down, Ctrl+W) mean what they did before a click.
   */
  function focusWork(opts: { restore?: boolean; executionId?: string } = {}) {
    railStore.rememberReturn(null);
    planView.close();
    // The center takes it once the opened desktop's front is mounted (a chat moved into its pane,
    // a docked terminal's block re-attached) — whatever kind of process is in front. A desktop
    // row (rather than one of its processes) goes back to where focus last was on it. A terminal
    // named by its block gets it itself, not the newest one beside it.
    centerFocus.request(desktopStore.activeDesktopId, { restore: opts.restore === true, executionId: opts.executionId });
    void tick().then(() => {
      if (refs.rail()?.hasRailFocus()) (document.activeElement as HTMLElement | null)?.blur();
    });
  }

  return { sendFrontToDock, focusDock, leaveDock, leaveRail, toggleRailFocus, focusWork };
}
