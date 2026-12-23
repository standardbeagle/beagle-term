import { askText } from './ask-text';

/**
 * What an attention signal SAYS — one wording for every producer.
 *
 * Three things raise attention: the agent chats (`/claude`, `/acp`), terminals running an
 * agent CLI (`claude` typed at the command bar, a tile, a docked card), and blocked backend
 * notifications. Each used to word its own: a chat said "Ready", a terminal said "claude finished",
 * and every OS notification was titled "… needs input" even when it reported a finished turn. The
 * same agent read differently depending on how it was started.
 *
 * Pure on purpose: the attention store builds titles from it, producers build bodies from it.
 */

export type AttentionKind =
  /** Blocked on the user: a permission prompt, a question, a process waiting on stdin. */
  | 'needs-input'
  /** A turn of work ended; the ball is in the user's court. */
  | 'finished'
  /** A program's own notification (OSC 9 / 777). */
  | 'notice';

/**
 * The body. `who` names the thing (a chat's title, a tile's name, a block's command); `about` says
 * what it is working on (a terminal's title — Claude Code sets it to the session's topic), because
 * "claude finished" from one of five claudes says nothing about which one, or what it finished.
 * `detail` is what it said: the question it asks, the last line of its reply, its notification.
 */
export function attentionReason(kind: AttentionKind, who: string, detail?: string | null, about?: string | null): string {
  const said = detail?.trim();
  const topic = about?.trim();
  const name = topic ? `${who} (${topic})` : who;
  // One line: the drawer and the toast collapse newlines, so a second line would run into the first.
  switch (kind) {
    case 'needs-input':
      return said ? `${name}: ${askText(said) ?? said}` : `${name} is waiting for you`;
    case 'finished':
      return said ? `${name} finished: ${said}` : `${name} finished`;
    case 'notice':
      return said ? `${name}: ${said}` : name;
  }
}

/** The headline, naming the desktop the user has to go to. */
export function attentionTitle(kind: AttentionKind, desktopName?: string): string {
  switch (kind) {
    case 'needs-input':
      return desktopName ? `${desktopName} needs input` : 'Something needs your input';
    case 'finished':
      return desktopName ? `Finished on ${desktopName}` : 'Finished';
    case 'notice':
      return desktopName ? `Notification from ${desktopName}` : 'Notification';
  }
}
