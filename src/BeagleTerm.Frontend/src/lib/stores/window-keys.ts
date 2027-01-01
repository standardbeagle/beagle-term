import { centerFocus } from '$lib/stores/center-focus.svelte';
import { isTerminalEscapeChord, isTerminalFocused, shouldYieldToTerminal } from '$lib/utils/terminal-focus';
import { attentionStore } from '$lib/stores/attention.svelte';
import { leaderStore } from '$lib/stores/leader.svelte';
import { commandInputTakes } from '$lib/utils/command-help-key';
import { planView } from '$lib/stores/plan-view.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { keybindingsStore } from '$lib/stores/keybindings.svelte';
import { routeRailKey } from '$lib/utils/rail-keys';
import type { DesktopOverlayState } from './desktop-overlay.svelte';

interface WindowKeyActs {
  runLeaderAction(id: string): void;
  handleKeybindingAction(action: string): void;
  openHelp(): void;
  /** The terminal of the desktop on screen. */
  terminal(): { goToCommandInput?(): void } | null | undefined;
  activeOverlay(): DesktopOverlayState | undefined;
}

/** The window's own listeners: its keys, and focus that comes to the window or lands on nothing. Returns the end of them. */
export function startWindowKeys(acts: WindowKeyActs): () => void {
  function globalKeyDown(event: KeyboardEvent) {
    // The leader first, before the terminal check: it is the one chord read inside a focused
    // terminal, and the keys after it are the app's. Idle, every other key passes.
    const leader = leaderStore.handle(event);
    // The leader twice: this keydown goes on to the focused program, which receives the chord.
    // Nothing else acts on it.
    if (leader.kind === 'literal') return;
    if (leader.kind !== 'pass') {
      event.preventDefault();
      event.stopPropagation();
      if (leader.kind === 'run') acts.runLeaderAction(leader.id);
      return;
    }
    if (leaderStore.takeMovedNotice(event)) {
      notificationStore.showToast("The app's prefix is now Ctrl+'",
        'Ctrl+B now goes to the program. Settings can restore it.', 'info');
    }
    // A focused terminal owns the keyboard. This listener is in the CAPTURE phase, so without
    // this check it consumed keys before xterm could see them at all — Ctrl+W, Ctrl+B, Ctrl+T,
    // Ctrl+/ and Ctrl+1..9 are bound here and every one of them means something to a terminal.
    // TERMINAL_ESCAPE_CHORD is the deliberate exception so focus is never a keyboard trap.
    if (shouldYieldToTerminal(event)) return;
    // In a typed command line F1 brings back that command's help and Ctrl+Shift+F opens its form (CommandInput),
    // not the keyboard help and the dock.
    if (commandInputTakes(event)) return;
    const terminal = acts.terminal();
    // The eject: from inside a terminal the chord releases the keyboard to this desktop's command
    // input. Only from there does it mean its binding (previous desktop) — so the way out of a
    // terminal never also throws the user onto another desktop.
    if (isTerminalEscapeChord(event) && isTerminalFocused() && terminal) {
      event.preventDefault();
      event.stopPropagation();
      (document.activeElement as HTMLElement | null)?.blur?.();
      terminal.goToCommandInput?.();
      return;
    }

    const action = keybindingsStore.processKeyEvent(event);
    // The rail's keys first while focus is on a rail row (§5.1): Ctrl+W on a child row must
    // never reach "close the active desktop". In the rail's rename field Ctrl+W does nothing and
    // Ctrl+arrows keep moving by word.
    const route = routeRailKey(
      event.target as Element | null,
      event,
      keybindingsStore.matchRailAction(event),
      action
    );
    if (route === 'rail' || route === 'native') return;
    if (route === 'swallow') {
      event.preventDefault();
      return;
    }
    if (action !== null) {
      event.preventDefault();
      event.stopPropagation();
      leaderStore.record(action);
      acts.handleKeybindingAction(action);
    }
  }
  // Window focus drives the attention indicators: an agent that stops for input while the user
  // is in another application has to reach them outside the window, and coming back has to put
  // the signal down again. The active desktop is passed at call time rather than read by the
  // store so the store keeps no view of the desktop list.
  function handleWindowFocus() {
    attentionStore.noteWindowFocus(true, desktopStore.activeDesktopId);
    // Back from another application with focus nowhere: the center takes it.
    centerFocus.noteWindowFocus(desktopStore.activeDesktopId);
  }
  function handleWindowBlur() {
    attentionStore.noteWindowFocus(false, null);
    leaderStore.reset();
  }
  window.addEventListener('focus', handleWindowFocus);
  window.addEventListener('blur', handleWindowBlur);

  window.addEventListener('keydown', globalKeyDown, { capture: true });
  const openHelp = () => acts.openHelp();
  window.addEventListener('beagle:open-help', openHelp);

  function handleFocusIn(event: FocusEvent) {
    const o = acts.activeOverlay();
    const overlayActive =
      o?.editingFilePath != null ||
      o?.viewerFilePath != null ||
      o?.database != null ||
      // A pane showing a chat (main or split): a click on the chat's background must not hand
      // the keyboard to the terminal's input.
      o?.anyChatShown ||
      planView.isOpen;
    if (overlayActive) return;
    const target = event.target as HTMLElement | null;
    if (target === document.body || target === document.documentElement) {
      centerFocus.request(desktopStore.activeDesktopId);
    }
  }
  document.addEventListener('focusin', handleFocusIn);

  return () => {
    window.removeEventListener('keydown', globalKeyDown, { capture: true });
    window.removeEventListener('beagle:open-help', openHelp);
    window.removeEventListener('focus', handleWindowFocus);
    window.removeEventListener('blur', handleWindowBlur);
    document.removeEventListener('focusin', handleFocusIn);
  };
}
