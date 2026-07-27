import type { HistoryEntry } from '$lib/types';

export interface HistoryNavResult {
  newIndex: number;
  newInput: string;
}

/**
 * Pure function: compute the next history index and input buffer value
 * when the user presses ArrowUp or ArrowDown in the command input.
 *
 * `historyIndex` starts at `history.length` (the "blank" position beyond
 * the last entry). ArrowUp decrements toward 0; ArrowDown increments back
 * toward `history.length` and resets to the original `inputBuffer` value
 * only when it was never edited (caller responsibility).
 */
export function computeHistoryNavigation(
  direction: 'up' | 'down',
  currentIndex: number,
  history: HistoryEntry[],
): HistoryNavResult {
  if (direction === 'up') {
    if (currentIndex > 0) {
      const newIndex = currentIndex - 1;
      return { newIndex, newInput: history[newIndex]?.command ?? '' };
    }
    return { newIndex: currentIndex, newInput: history[currentIndex]?.command ?? '' };
  } else {
    if (currentIndex < history.length - 1) {
      const newIndex = currentIndex + 1;
      return { newIndex, newInput: history[newIndex]?.command ?? '' };
    }
    return { newIndex: history.length, newInput: '' };
  }
}
