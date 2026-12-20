/**
 * History store — command history navigation and history:list subscription.
 *
 * This is a sub-store of the desktop facade. It receives shared state accessors
 * via the context object and must not own any $state signals directly.
 */
import { on } from '$lib/stores/messages';
import { computeHistoryNavigation } from '$lib/utils/history';
import type { HistoryListPayload } from '$lib/types';
import type { DesktopContext } from './desktop-shared';

export function createHistoryStore(ctx: DesktopContext) {

  function navigateHistory(direction: 'up' | 'down') {
    const foregroundProcessId = ctx.getForegroundProcessId();
    if (!foregroundProcessId) return;
    const state = ctx.getProcessState(foregroundProcessId);
    if (!state || state.history.length === 0) return;

    const { newIndex, newInput } = computeHistoryNavigation(direction, state.historyIndex, state.history);
    ctx.updateProcessState(foregroundProcessId, (s) => {
      s.historyIndex = newIndex;
      s.inputBuffer = newInput;
    });
  }

  /** Plain recall starts again from the newest entry (the shell's blank line past it). */
  function resetHistoryNavigation() {
    const foregroundProcessId = ctx.getForegroundProcessId();
    if (!foregroundProcessId) return;
    ctx.updateProcessState(foregroundProcessId, (s) => {
      s.historyIndex = s.history.length;
    });
  }

  /** Subscribe to history:list messages. Returns unsub functions. */
  function subscribeHistoryEvents(): (() => void)[] {
    const unsubs: (() => void)[] = [];

    unsubs.push(
      on<HistoryListPayload>('history:list', (payload) => {
        const match = ctx.findProcessBySessionId(payload.sessionId);
        if (!match) return;

        ctx.updateProcessState(match.processId, (state) => {
          state.history = payload.history;
          state.historyIndex = payload.history.length;
        });
      })
    );

    return unsubs;
  }

  return {
    navigateHistory,
    resetHistoryNavigation,
    subscribeHistoryEvents
  };
}
