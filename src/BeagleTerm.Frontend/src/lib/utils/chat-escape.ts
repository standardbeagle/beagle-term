export type ChatEscapeAction = 'abort' | 'background' | 'arm' | 'close';

/**
 * What Escape does in an agent chat. Abort wins while a turn is running and the
 * provider has an interrupt; a running turn with NO interrupt (Claude's turn rides
 * a pipe with none) must background, never close — closing kills the pipes process
 * and forgets its transcript, so one "get me out" keystroke would destroy running
 * work. An idle chat is left only by a second press (`armed`: the first one asked): Escape is pressed
 * to be rid of something, and nothing else says that the chat will go.
 */
export function resolveChatEscapeAction(
  isProcessing: boolean,
  canAbort: boolean,
  canBackground: boolean,
  armed: boolean
): ChatEscapeAction {
  if (isProcessing && canAbort) return 'abort';
  if (isProcessing && canBackground) return 'background';
  return armed ? 'close' : 'arm';
}

export type ChatCtrlCAction = 'copy' | 'abort' | 'clear' | 'arm' | 'exit';

/**
 * What Ctrl+C does in an agent chat, the way an agent CLI answers it. Selected text is copied —
 * Ctrl+C is still copy whenever there is something to copy. Otherwise a running turn is stopped,
 * typed text is cleared, and an idle, empty chat needs a second press (`armed`: the first one
 * asked) to exit — ending the agent is never a single stray keystroke.
 */
export function resolveChatCtrlC(state: {
  hasSelection: boolean;
  isProcessing: boolean;
  hasInput: boolean;
  armed: boolean;
}): ChatCtrlCAction {
  if (state.hasSelection) return 'copy';
  if (state.isProcessing) return 'abort';
  if (state.hasInput) return 'clear';
  return state.armed ? 'exit' : 'arm';
}

/** How long the first Escape or Ctrl+C on an idle chat waits for the second. */
export const SECOND_PRESS_MS = 1500;
