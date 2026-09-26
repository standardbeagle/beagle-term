export type ChatEscapeAction = 'abort' | 'background' | 'close';

/**
 * What Escape does in an agent chat. Abort wins while a turn is running and the
 * provider has an interrupt; a running turn with NO interrupt (Claude's turn rides
 * a pipe with none) must background, never close — closing kills the pipes process
 * and forgets its transcript, so one "get me out" keystroke would destroy running
 * work. Closing on Escape is the idle case only.
 */
export function resolveChatEscapeAction(
  isProcessing: boolean,
  canAbort: boolean,
  canBackground: boolean
): ChatEscapeAction {
  if (isProcessing && canAbort) return 'abort';
  if (isProcessing && canBackground) return 'background';
  return 'close';
}
