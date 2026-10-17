/**
 * Derive the placeholder text for the command input based on session state.
 */
export function getPlaceholder(
  isSessionReady: boolean,
  connectionStatus: string | null,
  activeCount: number,
): string {
  if (!isSessionReady) return connectionStatus ?? 'Connecting...';
  if (activeCount > 1) return `Running ${activeCount} commands... (type to queue more)`;
  if (activeCount === 1) return 'Running... (type to queue, Ctrl+C to cancel)';
  return 'Enter command...';
}
