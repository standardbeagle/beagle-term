/** Signature help for the command under the caret, and the hints for what it still needs. */
import { flushSync, untrack } from 'svelte';
import { assistOn, assistParameterHints } from '$lib/stores/assist-preferences.svelte';
import { commandForm } from '$lib/stores/command-form.svelte';
import { fetchCommandHelp } from '$lib/stores/command-help';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { settingsStore } from '$lib/stores/settings.svelte';
import type { CommandHelpAtCursor } from '$lib/types/command-help';
import { dismissalAfterEdit, helpShows, sameHelp } from '$lib/utils/command-help';
import { resolveDropdownPlacement, HELP_PLACEMENT_LIMITS } from '$lib/utils/dropdown-placement';
import { parameterHints, withParameter } from '../assist/assist-model';
import type { PromptTarget } from './prompt-target.svelte';
import type { Entry } from './entry.svelte';
import type { Completions } from './completions.svelte';
import { placementBounds, trackPlacement } from './bar-layout.svelte';

/** How long typing rests before a host is asked about the line. */
export const HELP_DEBOUNCE_MS = 250;

export function createCommandHelp(prompt: PromptTarget, entry: Entry, list: Completions) {
  // Signature help for the command under the caret (CommandHelpPopup). Asked for a beat after
  // typing or moving the caret stops, superseded like completions — an abandoned ask is aborted
  // all the way to the daemon, so it never holds the runspace ahead of the next command.
  let commandHelp = $state<CommandHelpAtCursor | null>(null);
  let helpTimer: ReturnType<typeof setTimeout> | null = null;
  let inFlightHelp: AbortController | null = null;
  // Escape hides the popup for THAT command until the line names another one (or F1 asks again):
  // hiding it only until the next keystroke would make Escape mean nothing.
  let helpDismissedFor = $state<string | null>(null);

  function clearCommandHelp() {
    if (helpTimer) { clearTimeout(helpTimer); helpTimer = null; }
    inFlightHelp?.abort();
    inFlightHelp = null;
    commandHelp = null;
  }

  function scheduleCommandHelp() {
    if (helpTimer) clearTimeout(helpTimer);
    helpTimer = setTimeout(() => {
      helpTimer = null;
      void requestCommandHelp();
    }, HELP_DEBOUNCE_MS);
  }

  async function requestCommandHelp(force = false) {
    const input = desktopStore.inputBuffer;
    const cursor = entry.inputElement?.selectionStart ?? input.length;
    // Slash commands are the app's, not PowerShell's: the dropdown already describes them.
    if (!input.trim() || input.trimStart().startsWith('/') || !desktopStore.isSessionReady) {
      if (commandHelp) commandHelp = null;
      return;
    }

    inFlightHelp?.abort();
    if (prompt.isCli && !prompt.promptSmId) {
      if (commandHelp) commandHelp = null;
      return;
    }
    const typedAt = prompt.oneShotLength;
    const request = new AbortController();
    inFlightHelp = request;
    const help = await fetchCommandHelp(
      prompt.promptSmId, input.slice(typedAt), Math.max(0, cursor - typedAt), request.signal);
    if (request.signal.aborted) return;
    inFlightHelp = null;

    const name = help?.command?.name ?? null;
    if (force) helpDismissedFor = null;
    else if (helpDismissedFor && name !== helpDismissedFor) helpDismissedFor = null;
    const next = help && name !== helpDismissedFor ? help : null;
    // A reply callback, outside any Svelte event: paint now (flush-sync rule).
    if (!sameHelp(commandHelp, next)) flushSync(() => { commandHelp = next; });
  }

  // Inline parameter hints: what the command being typed still needs, from the help the popup already asked for.
  // They sit at the input's right edge, so they share the screen with the help popup above it, but not with an
  // open completion list (the thing a Tab is about to act on).
  const hints = $derived(
    assistOn(assistParameterHints) && entry.inputFocused && desktopStore.inputBuffer.trim() && !(list.showDropdown && list.completions.length > 0)
      ? parameterHints(commandHelp, desktopStore.inputBuffer)
      : []
  );

  function addParameter(name: string) {
    desktopStore.setInput(withParameter(desktopStore.inputBuffer, name));
    entry.inputElement?.focus();
  }

  /** Opens the line's command as a form (Ctrl+Shift+F, or the help popup's Form button). */
  function openForm() {
    const line = desktopStore.inputBuffer;
    if (!line.trim()) return;
    commandForm.open({ line, sessionManagerId: prompt.promptSmId });
  }

  function dismissCommandHelp() {
    helpDismissedFor = commandHelp?.command?.name ?? null;
    clearCommandHelp();
  }

  // Shown while typing in the bar, out of the completion list's way (they share the space above
  // the input, and the list is the thing a Tab is about to act on).
  // While the name is typed it says which command this is; once the command is entered it describes the
  // parameter being typed, and gets out of the way of any lookup of the value (`cd wo` wants directories).
  const helpVisible = $derived(
    entry.inputFocused && helpShows(commandHelp, {
      listOpen: (list.showDropdown && list.completions.length > 1) || list.ghostCompletions.length > 1,
      answered: list.completionsAnswered,
      offered: [...list.completions, ...list.ghostCompletions].map((c) => c.resultType),
    }),
  );

  // A submitted or cleared line has no command under the caret.
  $effect(() => {
    const line = desktopStore.inputBuffer;
    if (!line.trim() && commandHelp) clearCommandHelp();
    helpDismissedFor = dismissalAfterEdit(untrack(() => helpDismissedFor), line);
  });

  // The popup measures for itself, like the list: the bar can sit at the top of the window
  // (Settings → Command input position) or anywhere a split put it, so above is a preference,
  // not a constant. Its limits differ from the list's (HELP_PLACEMENT_LIMITS).
  let helpPlacement = $state<'above' | 'below'>('above');
  let helpMaxHeight = $state(HELP_PLACEMENT_LIMITS.maxHeight);

  function updateHelpPlacement() {
    if (!entry.rootElement) return;
    const resolved = resolveDropdownPlacement(placementBounds(entry.rootElement), HELP_PLACEMENT_LIMITS);
    helpPlacement = resolved.placement;
    helpMaxHeight = resolved.maxHeight;
  }

  $effect(() => {
    // Moving the bar (top/bottom) re-runs this: a reorder is not a resize, so no observer sees it.
    void settingsStore.inputPosition;
    if (!helpVisible || !entry.rootElement) return;
    return trackPlacement(entry, updateHelpPlacement);
  });

  /** F1: now, also after an Escape. */
  function askNow() {
    if (helpTimer) { clearTimeout(helpTimer); helpTimer = null; }
    void requestCommandHelp(true);
  }

  function dispose() {
    if (helpTimer) clearTimeout(helpTimer);
    inFlightHelp?.abort();
  }

  return {
    get commandHelp() { return commandHelp; },
    get hints() { return hints; },
    get helpVisible() { return helpVisible; },
    get helpPlacement() { return helpPlacement; },
    get helpMaxHeight() { return helpMaxHeight; },
    clearCommandHelp, scheduleCommandHelp, dismissCommandHelp, addParameter, openForm, askNow, dispose
  };
}

export type CommandHelpState = ReturnType<typeof createCommandHelp>;
