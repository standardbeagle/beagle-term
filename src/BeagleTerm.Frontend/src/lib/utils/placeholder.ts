/**
 * What is in front of the desktop: a PowerShell process (`session`, ready or still connecting),
 * a terminal tile (`terminal`, which takes no typed commands), an agent chat (`chat`, which has
 * its own input), or nothing at all (`none`).
 */
export type FrontKind = 'session' | 'terminal' | 'chat' | 'none';

export function frontKindOf(front: { type: string } | null | undefined): FrontKind {
  if (!front) return 'none';
  return front.type === 'pty' ? 'terminal' : front.type === 'agent' ? 'chat' : 'session';
}

/**
 * Derive the placeholder text for the command input based on session state.
 *
 * "Connecting..." is said only when a PowerShell process is in front and has no session yet.
 * It used to be said for ANY front without a session — a tile, or no process at all — and since
 * no connect was running in either case, nothing ever replaced it: the input sat disabled on
 * "Connecting..." after a tiled program exited.
 */
export function getPlaceholder(
  isSessionReady: boolean,
  connectionStatus: string | null,
  activeCount: number,
  front: FrontKind = 'session',
): string {
  if (!isSessionReady) {
    if (connectionStatus) return connectionStatus;
    if (front === 'terminal') return 'A terminal is in front — pick a session tab to type commands';
    if (front === 'chat') return 'A chat is in front — pick a session tab to type commands';
    if (front === 'none') return 'No session in front — pick one from the tabs above';
    return 'Connecting...';
  }
  if (activeCount > 1) return `Running ${activeCount} commands... (type to queue more)`;
  if (activeCount === 1) return 'Running... (type to queue, Ctrl+C to cancel)';
  return 'Enter command...';
}
