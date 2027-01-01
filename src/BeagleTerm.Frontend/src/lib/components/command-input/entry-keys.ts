/** What each key does in the entry. The order is the rule: the first layer that wants a key has it. */
import { desktopStore } from '$lib/stores/desktop.svelte';
import { keybindingsStore } from '$lib/stores/keybindings.svelte';
import type { TabArrival } from '$lib/utils/tab-arrival';
import type { PromptTarget } from './prompt-target.svelte';
import type { Entry } from './entry.svelte';
import type { LastCommand } from './last-command.svelte';
import type { Recall } from './recall.svelte';
import type { Submit } from './submit.svelte';
import type { Completions } from './completions.svelte';
import type { CommandHelpState } from './help.svelte';

export interface EntryKeysDeps {
  tab: TabArrival;
  /** Tab with nothing typed: true when the keyboard went somewhere. */
  onEmptyTab(): boolean | undefined;
}

export function createEntryKeys(prompt: PromptTarget, entry: Entry, last: LastCommand, recall: Recall, submit: Submit, list: Completions, help: CommandHelpState, deps: EntryKeysDeps) {
  return function handleKeyDown(event: KeyboardEvent) {
    // The reverse search (Ctrl+R) takes every key while it is open; Ctrl+R opens it.
    if (recall.searchView || (event.key.toLowerCase() === 'r' && event.ctrlKey && !event.altKey && !event.shiftKey && !event.metaKey)) {
      if (recall.searchView) list.clearCompletions();
      if (recall.historyKeys.handleKey(event) === 'handled') {
        event.preventDefault();
        return;
      }
    }

    // The bar is asking "Last cd failed. Start … anyway?": Enter starts (the default — the question must not block),
    // Escape cancels. A line typed meanwhile is the user moving on (a corrected `cd`): Enter cancels the launch and
    // runs what they typed.
    if (last.launchConfirm && !event.isComposing) {
      if (event.key === 'Escape') {
        event.preventDefault();
        last.cancelLaunch();
        return;
      }
      if (event.key === 'Enter' && !event.shiftKey) {
        const typed = (entry.inputElement?.value ?? desktopStore.inputBuffer).trim();
        if (!typed) {
          event.preventDefault();
          last.startLaunch();
          return;
        }
        desktopStore.cancelLaunch(last.launchConfirm.executionId);
      }
    }
    // Tab completion handling
    if (event.key === 'Tab') {
      // Nothing to complete: to the start page, else on to the next control, as for someone who came here with Tab.
      if (list.completions.length === 0 && !desktopStore.inputBuffer.trim()) {
        if (!event.shiftKey && !deps.tab.arrived && deps.onEmptyTab()) event.preventDefault();
        return;
      }
      event.preventDefault(); // Any other Tab is the bar's own

      // Cancel any pending debounce so we don't race two completion requests
      // against the backend session lock (non-blocking Wait(0) rejects the
      // second request, returning a null result that clears the UI).
      list.cancelDebounce();

      if (list.completions.length > 0) {
        if (prompt.completeAsBash) list.bashTab();
        // Apply selected completion (works for single or multiple)
        else list.applyCompletion();
      } else {
        list.requestCompletions(true);
      }
      return;
    }

    // Ctrl+Space as alternative completion trigger (common in IDEs)
    if (event.key === ' ' && event.ctrlKey) {
      event.preventDefault();
      list.cancelDebounce();
      if (list.completions.length > 0) {
        list.showDropdown = true;
      } else if (desktopStore.inputBuffer.trim()) {
        list.requestCompletions();
      }
      return;
    }

    // Right arrow at end of input accepts phantom completion
    if (event.key === 'ArrowRight' && list.phantomText) {
      const cursorPos = entry.inputElement?.selectionStart ?? 0;
      const inputLen = desktopStore.inputBuffer.length;
      if (cursorPos === inputLen) {
        event.preventDefault();
        list.applyCompletion();
        return;
      }
    }

    // Escape to close dropdown and clear completions
    if (event.key === 'Escape') {
      // An open list is its own layer: Escape closes it and nothing else. A bare ghost is not
      // a layer, so the same Escape that clears it also hides the help popup.
      const listOpen = list.showDropdown && list.completions.length > 1;
      if (list.completions.length > 0 || list.showDropdown) {
        event.preventDefault();
        list.clearCompletions();
        if (listOpen) return;
      }
      if (help.commandHelp) {
        event.preventDefault();
        help.dismissCommandHelp();
        return;
      }
      // An input method that is composing keeps Escape: it cancels its own text.
      if (event.defaultPrevented || event.isComposing) return;
      // Nothing open to close: Esc clears the typed line (kept as the line in progress for ↑).
      if (recall.historyKeys.handleKey(event) === 'handled') {
        event.preventDefault();
        return;
      }
      // Last of all, on an empty line: the error of the last command. So Escape peels one layer per press: reverse
      // search, the launch question, the completion list, the help popup, the typed line, then this message.
      if (keybindingsStore.matchCommandAction(event) === 'command:clear-error' && last.clearFailure()) {
        event.preventDefault();
        return;
      }
    }

    // Ctrl+Shift+F: the command on the line as a form, prefilled with what is typed.
    if (event.key.toLowerCase() === 'f' && event.ctrlKey && event.shiftKey && !event.altKey) {
      event.preventDefault();
      help.openForm();
      return;
    }

    // F1 asks for the popup again — after an Escape, or before the debounce would.
    if (prompt.isCli && prompt.cli) {
      if (event.key === 'Tab' && prompt.machineGhost) {
        event.preventDefault();
        desktopStore.setInput(desktopStore.inputBuffer + prompt.machineGhost + ' ');
        return;
      }
    }

    if (prompt.isCli && keybindingsStore.matchCommandAction(event) === 'command:new-pane') {
      event.preventDefault();
      submit.runInNewPane(entry.inputElement?.value ?? desktopStore.inputBuffer);
      return;
    }

    // A completion picked from the list is Enter's to apply, in a shell of its own.
    if (keybindingsStore.matchCommandAction(event) === 'command:alternate' && (prompt.isCli || !(list.showDropdown && list.selectedIndex >= 0))) {
      event.preventDefault();
      void submit.runAlternate(entry.inputElement?.value ?? desktopStore.inputBuffer);
      return;
    }

    if (event.key === 'F1') {
      event.preventDefault();
      help.askNow();
      return;
    }

    // Navigate completions with arrow keys when dropdown is open
    if (list.showDropdown && list.completions.length > 1) {
      if (event.key === 'ArrowDown') {
        event.preventDefault();
        list.selectedIndex = list.selectedIndex < list.completions.length - 1 ? list.selectedIndex + 1 : -1;
        list.updatePhantomText();
        list.scrollSelectedIntoView();
        return;
      }
      if (event.key === 'ArrowUp') {
        event.preventDefault();
        list.selectedIndex = list.selectedIndex < 0 ? list.completions.length - 1 : list.selectedIndex - 1;
        list.updatePhantomText();
        list.scrollSelectedIntoView();
        return;
      }
    }

    switch (event.key) {
      case 'Enter':
        if (!event.shiftKey) {
          event.preventDefault();
          // Read command from DOM element directly — Svelte $derived may lag
          // behind programmatic fills (e.g. Playwright fill()) that update the
          // store in the same event loop tick as the keydown.
          const currentInput = entry.inputElement?.value ?? desktopStore.inputBuffer;
          // Only apply completion if user explicitly selected one (arrow keys / mouse)
          if (list.showDropdown && list.selectedIndex >= 0 && list.completionResult) {
            const completion = list.completions[list.selectedIndex];
            const { replacementIndex, replacementLength } = list.completionResult;
            // Guard: if input changed and offsets are stale, just execute as-is
            if (list.isStaleReplacement(replacementIndex, replacementLength, currentInput)) {
              list.clearCompletions();
              submit.handleExecute(currentInput);
            } else {
              const completedCommand = currentInput.slice(0, replacementIndex) + completion.completionText + currentInput.slice(replacementIndex + replacementLength);
              list.clearCompletions();
              submit.handleExecute(completedCommand);
            }
          } else {
            list.clearCompletions();
            submit.handleExecute(currentInput);
          }
        }
        break;

      case 'ArrowUp':
      case 'ArrowDown':
        // Alt+Up leaves the input for the history blocks (Terminal.svelte), it is not recall.
        if (!list.showDropdown && !event.altKey) {
          // ↑ recalls from the first line of the input only, ↓ from the last. With text typed they search for
          // entries starting with it; with an empty line they are plain recall (command-history-keys.ts).
          const caret = entry.inputElement?.selectionStart ?? 0;
          const line = entry.inputElement?.value ?? desktopStore.inputBuffer;
          const outcome = recall.historyKeys.handleKey(event, {
            caretOnFirstLine: !line.slice(0, caret).includes('\n'),
            caretOnLastLine: !line.slice(caret).includes('\n'),
          });
          if (outcome === 'handled') {
            event.preventDefault();
            list.clearCompletions();
          }
        }
        break;

      case 'ArrowLeft':
      case 'Home':
      case 'End':
        // Clear completions when moving cursor
        if (list.completions.length > 0) {
          list.clearCompletions();
        }
        break;

      case 'c':
        // cancel() says whether there was anything to stop, a command still waiting to start
        // included. Otherwise Ctrl+C copies a selection, or clears a typed line as a shell does.
        if (event.ctrlKey && desktopStore.cancel()) event.preventDefault();
        else if (event.ctrlKey && recall.historyKeys.handleKey(event, {
          hasSelection: (entry.inputElement?.selectionStart ?? 0) !== (entry.inputElement?.selectionEnd ?? 0),
        }) === 'handled') {
          event.preventDefault();
          list.clearCompletions();
        }
        break;
    }
  };
}
