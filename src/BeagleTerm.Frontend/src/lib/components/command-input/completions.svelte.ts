/** The completions of the line: asking for them, the list and the ghost text, and putting one in. */
import { tick, flushSync } from 'svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { tryRequest } from '$lib/stores/rpc';
import type { CompletionResult, CompletionItem, CompletionsResultPayload } from '$lib/types';
import { getSlashCommandCompletions } from '$lib/utils/ai-commands';
import { bashTabAction } from '$lib/utils/bash-tab';
import { computePhantomSuffix } from '$lib/utils/phantom-text';
import type { PromptTarget } from './prompt-target.svelte';
import type { Entry } from './entry.svelte';

export function createCompletions(prompt: PromptTarget, entry: Entry) {
  // Completion state
  let completions = $state<CompletionItem[]>([]);
  let completionResult = $state<CompletionResult | null>(null);
  let selectedIndex = $state(-1);
  let showDropdown = $state(false);
  let phantomText = $state('');
  // The last popup's rows, kept on screen (read-only) while the next reply is in flight. Clearing
  // the popup on every keystroke made it vanish and reappear ~150ms+ later — a flicker on each
  // character. Only the paint is retained: `completions`/`completionResult` are cleared at once so
  // no key can apply a list whose offsets belong to the previous input.
  let ghostCompletions = $state<CompletionItem[]>([]);
  // Whether the engine has answered for the input as it is now. Parameter help waits for it: until then the
  // answer may be a list of directories, which is what the user is looking for.
  let completionsAnswered = $state(false);
  // The completion request currently in flight. Superseded on every keystroke: a request the
  // user has already typed past is not merely stale, it is wrong, so it is aborted rather than
  // left to race the new one.
  let inFlightCompletion: AbortController | null = null;
  let debounceTimer: ReturnType<typeof setTimeout> | null = null;

  /** Applies a completion reply. Split out so the await in `requestCompletions` stays readable. */
  function applyCompletions(result: CompletionsResultPayload['result']): void {
    completionsAnswered = true;
    if (!result || result.completions.length === 0) {
      flushSync(() => clearCompletions());
      return;
    }

    const currentInput = desktopStore.inputBuffer;
    const { replacementIndex, replacementLength } = result;

    // Validate replacement range against current input — the user may have
    // typed more since the request was sent, making the offsets stale.
    if (isStaleReplacement(replacementIndex, replacementLength, currentInput)) {
      flushSync(() => clearCompletions());
      return;
    }

    // flushSync required: this runs from a message-bus callback (outside Svelte's event
    // system), so $state updates won't propagate to the DOM without an explicit flush.
    flushSync(() => {
      ghostCompletions = [];
      completionResult = result;
      completions = result.completions;
      selectedIndex = -1;
      updatePhantomText();
      if (result.completions.length > 1) {
        showDropdown = true;
      }
    });
  }

  function updatePhantomText() {
    if (!completionResult || completions.length === 0) {
      phantomText = '';
      return;
    }

    const input = desktopStore.inputBuffer;
    const cursorPos = entry.inputElement?.selectionStart ?? input.length;
    const displayIndex = selectedIndex >= 0 ? selectedIndex : 0;
    const completion = completions[displayIndex];

    // Only a completion that continues the typed text can be drawn as a ghost; see phantom-text.ts.
    phantomText = computePhantomSuffix(
      input,
      cursorPos,
      completionResult.replacementIndex,
      completionResult.replacementLength,
      completion.completionText,
    );
  }

  function isStaleReplacement(replacementIndex: number, replacementLength: number, input: string): boolean {
    return replacementIndex + replacementLength > input.length;
  }

  function clearCompletions() {
    ghostCompletions = [];
    completions = [];
    completionResult = null;
    selectedIndex = -1;
    showDropdown = false;
    phantomText = '';
    // Abort any in-flight request so a late reply cannot repopulate what we just cleared.
    inFlightCompletion?.abort();
    inFlightCompletion = null;
  }

  async function requestCompletions(fromTab = false) {
    const input = desktopStore.inputBuffer;
    const cursorPos = entry.inputElement?.selectionStart ?? input.length;

    if (!input.trim()) {
      clearCompletions();
      return;
    }

    // Slash command completions are handled locally (no backend round-trip)
    const trimmed = input.trim();
    if (trimmed.startsWith('/') && !trimmed.includes(' ')) {
      const matches = getSlashCommandCompletions(trimmed);
      if (matches.length > 0) {
        flushSync(() => {
          ghostCompletions = [];
          completionResult = {
            replacementIndex: 0,
            replacementLength: trimmed.length,
            completions: matches.map(m => ({
              completionText: m.name + ' ',
              listItemText: m.name,
              resultType: 'command',
              toolTip: m.description,
            })),
          };
          completions = completionResult.completions;
          selectedIndex = -1;
          updatePhantomText();
          if (completions.length > 1) {
            showDropdown = true;
          }
        });
      } else {
        flushSync(() => clearCompletions());
      }
      return;
    }

    // Supersede the previous request. Completions are keystroke-rate, so an outstanding one is
    // answering a question the user has already moved past.
    inFlightCompletion?.abort();
    // A machine that is not connected yet knows nothing to offer, and another one's answer would be wrong.
    if (prompt.isCli && !prompt.promptSmId) {
      flushSync(() => clearCompletions());
      return;
    }
    const typedAt = prompt.oneShotLength;
    const request = new AbortController();
    inFlightCompletion = request;

    const outcome = await tryRequest<CompletionsResultPayload>(
      'sm:completions',
      {
        input: input.slice(typedAt),
        cursorPosition: Math.max(0, cursorPos - typedAt),
        // The shell the line will run in, as the prompt shows it. sm:* calls route through the bridge registry keyed by sessionManagerId.
        // activeSessionId is the process .sessionId (a different id space on remote
        // channels) and would miss the registry → fall back to the local bridge.
        sessionManagerId: prompt.promptSmId,
        // In bash mode the daemon completes a path the bash way (escaped names, ~, a / on directories).
        bashMode: prompt.completeAsBash,
      },
      { resultTypes: ['completions:result'], signal: request.signal }
    );

    if (request.signal.aborted) return;
    inFlightCompletion = null;

    if (!outcome.ok) {
      // A failed completion must not look like "no matches" forever, but it is also not worth
      // interrupting typing over — clear the popup and let the next keystroke retry.
      if (outcome.error.code !== 'aborted') flushSync(() => { clearCompletions(); completionsAnswered = true; });
      return;
    }
    const found = outcome.value.result;
    applyCompletions(found && typedAt ? { ...found, replacementIndex: found.replacementIndex + typedAt } : found);
    // A Tab that had to ask acts on the answer when it lands, as readline's does.
    // The list it opened is this Tab's own, so a first Tab never takes a row from it.
    if (fromTab && prompt.completeAsBash && completions.length > 0) flushSync(() => bashTab(false));
  }

  // Bash mode's Tab (bash-tab.ts): one match goes in, several insert what they share and list.
  function bashTab(listShown = showDropdown) {
    const action = bashTabAction(desktopStore.inputBuffer, completionResult, selectedIndex, listShown);
    switch (action.kind) {
      case 'apply':
        applyCompletion(action.index);
        return;
      case 'insert': {
        desktopStore.setInput(action.line);
        if (completionResult) completionResult = { ...completionResult, replacementLength: action.replacementLength };
        showDropdown = true;
        updatePhantomText();
        tick().then(() => entry.inputElement?.setSelectionRange(action.caret, action.caret));
        return;
      }
      case 'list':
        showDropdown = true;
        return;
    }
  }

  function applyCompletion(index: number = selectedIndex >= 0 ? selectedIndex : 0) {
    if (!completionResult || completions.length === 0) return;

    const completion = completions[index];
    const input = desktopStore.inputBuffer;
    const { replacementIndex, replacementLength } = completionResult;

    // Guard: don't apply if the input has changed and offsets are stale
    if (isStaleReplacement(replacementIndex, replacementLength, input)) {
      clearCompletions();
      return;
    }

    const before = input.slice(0, replacementIndex);
    const after = input.slice(replacementIndex + replacementLength);
    const newInput = before + completion.completionText + after;

    desktopStore.setInput(newInput);
    clearCompletions();

    // Set cursor position after the inserted completion
    tick().then(() => {
      const newCursorPos = before.length + completion.completionText.length;
      entry.inputElement?.setSelectionRange(newCursorPos, newCursorPos);
    });
  }

  function scrollSelectedIntoView() {
    tick().then(() => {
      const dropdown = document.querySelector('.completion-dropdown');
      const selected = dropdown?.querySelector('.completion-item.selected');
      selected?.scrollIntoView({ block: 'nearest' });
    });
  }

  function cancelDebounce() {
    if (debounceTimer) { clearTimeout(debounceTimer); debounceTimer = null; }
  }

  /** Asks a beat after typing stops, for the phantom text. */
  function scheduleCompletions() {
    // Debounce completion requests for phantom text as you type
    if (debounceTimer) clearTimeout(debounceTimer);
    debounceTimer = setTimeout(() => {
      // Use current store value instead of stale closure
      if (desktopStore.inputBuffer.trim()) {
        requestCompletions();
      }
    }, 150);
  }

  /** Settles an in-flight completion rather than leaving it attached to a destroyed input. */
  function dispose() {
    cancelDebounce();
    inFlightCompletion?.abort();
    inFlightCompletion = null;
  }

  return {
    get completions() { return completions; },
    get completionResult() { return completionResult; },
    get phantomText() { return phantomText; },
    get selectedIndex() { return selectedIndex; },
    set selectedIndex(value: number) { selectedIndex = value; },
    get showDropdown() { return showDropdown; },
    set showDropdown(value: boolean) { showDropdown = value; },
    get ghostCompletions() { return ghostCompletions; },
    set ghostCompletions(value: CompletionItem[]) { ghostCompletions = value; },
    get completionsAnswered() { return completionsAnswered; },
    set completionsAnswered(value: boolean) { completionsAnswered = value; },
    clearCompletions, requestCompletions, bashTab, applyCompletion, updatePhantomText, scrollSelectedIntoView, isStaleReplacement,
    cancelDebounce, scheduleCompletions, dispose
  };
}

export type Completions = ReturnType<typeof createCompletions>;
