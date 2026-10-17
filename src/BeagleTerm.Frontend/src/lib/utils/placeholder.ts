/**
 * Derive the placeholder text for the command input based on session state.
 *
 * `pendingCount` is the commands submitted but not yet started — a block on screen with no
 * `sm:exec:started` behind it. They count as running: until they did, the input read "Enter
 * command..." for that whole window, which on a cold session is seconds — a command the user had
 * just sent looked like nothing at all, and the E2E `runCommand` helper, which waits on this text,
 * returned before the command ran (`/edit` then read a file `Set-Content` had not yet written).
 */
export function getPlaceholder(
  isSessionReady: boolean,
  connectionStatus: string | null,
  runningCount: number,
  pendingCount = 0,
): string {
  if (!isSessionReady) return connectionStatus ?? 'Connecting...';
  const activeCount = runningCount + pendingCount;
  if (activeCount > 1) return `Running ${activeCount} commands... (type to queue more)`;
  if (activeCount === 1) return 'Running... (type to queue, Ctrl+C to cancel)';
  return 'Enter command...';
}
