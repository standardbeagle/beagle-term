/**
 * What is in front of the desktop: a PowerShell process (`session`, ready or still connecting),
 * a terminal tile (`terminal`, which takes no typed commands), an agent chat (`chat`, which has
 * its own input), a browser panel or a file viewer panel (`page`: no prompt of its own), or nothing at all (`none`).
 */
export type FrontKind = 'session' | 'terminal' | 'chat' | 'page' | 'none';

export function frontKindOf(front: { type: string } | null | undefined): FrontKind {
  if (!front) return 'none';
  if (front.type === 'pty') return 'terminal';
  if (front.type === 'agent') return 'chat';
  if (front.type === 'browser' || front.type === 'viewer' || front.type === 'panel') return 'page';
  return 'session';
}

/** The page has no link to its backend: nothing typed can run, whatever the session last said. */
export const LINK_DOWN_PLACEHOLDER = 'Reconnecting. Commands will not run yet.';

/** The most of a command the placeholder repeats. */
const MAX_NAMED_COMMAND = 60;

function shortCommand(command: string): string {
  const line = command.replace(/\s+/g, ' ').trim();
  return line.length > MAX_NAMED_COMMAND ? line.slice(0, MAX_NAMED_COMMAND).trimEnd() : line;
}

/** The placeholder without its closing hint, for a bar with room for its first words only. */
export function withoutHint(placeholder: string): string {
  return placeholder.replace(/ \([^()]*\)$/, '');
}

/**
 * Derive the placeholder text for the command input based on session state.
 *
 * `holdingShell`: the command sent to the background or the dock that still holds the shell the next line goes to.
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
  linkDown = false,
  holdingShell: string | null = null,
): string {
  if (linkDown && isSessionReady) return LINK_DOWN_PLACEHOLDER;
  if (!isSessionReady) {
    if (connectionStatus) return connectionStatus;
    if (front === 'terminal') return 'A terminal is in front — pick a session tab to type commands';
    if (front === 'chat') return 'A chat is in front — pick a session tab to type commands';
    if (front === 'page') return 'A page or file viewer is in front — pick a session tab to type commands';
    if (front === 'none') return 'No session in front — pick one from the tabs above';
    return 'Connecting...';
  }
  // Before the active count: what was typed since waits behind this one, and Ctrl+C would not reach it.
  if (holdingShell !== null) return `Still running ${shortCommand(holdingShell)}... (type to queue)`;
  if (activeCount > 1) return `Running ${activeCount} commands... (type to queue more)`;
  if (activeCount === 1) return 'Running... (type to queue, Ctrl+C to cancel)';
  return 'Enter command...';
}

/**
 * A connect's stage message with how long it has been going: "Connecting to build… 4s". A connect is the terminal's
 * own business, not a question for the user, so it says what it is and how long, in a muted line, rather than pulsing
 * like an alert. Under a second says nothing extra.
 */
export function withConnectElapsed(text: string, elapsedMs: number | null): string {
  if (elapsedMs === null || !(elapsedMs >= 1000)) return text;
  const s = Math.floor(elapsedMs / 1000);
  const elapsed = s < 60 ? `${s}s` : `${Math.floor(s / 60)}m ${s % 60}s`;
  return `${text} ${elapsed}`;
}
