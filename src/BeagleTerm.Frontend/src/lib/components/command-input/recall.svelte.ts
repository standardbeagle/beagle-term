/** The history keys of the entry, and the reverse search. */
import { tick } from 'svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { searchHistory } from '$lib/stores/history-search';
import { createHistoryKeys, type ReverseSearchView } from '$lib/utils/command-history-keys';
import type { PromptTarget } from './prompt-target.svelte';
import type { Entry } from './entry.svelte';

export function createRecall(prompt: PromptTarget, entry: Entry, run: (line: string) => void) {
  let targetHistoryIndex = $state(-1);

  // Shell-style history keys (command-history-keys.ts): ↑/↓ with text typed, Ctrl+R, Ctrl+C / Esc on a typed line.
  // The entries come from the session's host (sm:history-search): the history `!!` expands against and `history` prints.
  let searchView = $state<ReverseSearchView | null>(null);
  function plainRecall(direction: 'up' | 'down') {
    const list = prompt.targetCommands;
    if (!list) {
      desktopStore.navigateHistory(direction);
      return;
    }
    // ↑/↓ recall the effective target's shell: for another machine, the commands the CLI ran there.
    if (list.length === 0) return;
    let i = targetHistoryIndex < 0 ? list.length : targetHistoryIndex;
    i = direction === 'up' ? Math.max(0, i - 1) : Math.min(list.length, i + 1);
    targetHistoryIndex = i;
    desktopStore.setInput(i >= list.length ? '' : list[i]);
  }
  function setLineAtEnd(line: string) {
    desktopStore.setInput(line);
    void tick().then(() => {
      if (!entry.inputElement || entry.inputElement.value !== line) return;
      entry.inputElement.setSelectionRange(line.length, line.length);
      entry.syncOverlayScroll();
    });
  }
  const historyKeys = createHistoryKeys({
    getLine: () => desktopStore.inputBuffer,
    setLine: setLineAtEnd,
    search: (step, signal) => searchHistory(prompt.promptSmId, step, signal),
    plainUp: () => plainRecall('up'),
    plainDown: () => plainRecall('down'),
    resetPlain: () => { targetHistoryIndex = -1; desktopStore.resetHistoryNavigation(); },
    run,
    onSearchChange: (view) => { searchView = view; },
  });

  return {
    get targetHistoryIndex() { return targetHistoryIndex; },
    set targetHistoryIndex(value: number) { targetHistoryIndex = value; },
    get searchView() { return searchView; },
    historyKeys
  };
}

export type Recall = ReturnType<typeof createRecall>;
