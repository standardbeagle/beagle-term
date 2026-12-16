/**
 * Messages waiting unread in a terminal's mailbox (peer messages, BeagleTerm's alerts), as every client reads them.
 *
 * The terminal's daemon owns "read" and publishes the count (`mail.unread` on `process:activity` and the listing); the
 * bodies are asked for when the user looks (`process:messages`), which cannot take one from the agent. Pure, so the
 * window's store and the phone's read one wire shape in one place.
 */
export interface WaitingMessage {
  messageId: string;
  /** Who sent it, in words: the sender's name, else its pane or address. */
  from: string;
  /** BeagleTerm itself sent it (an over-use alert, a shutdown notice), not another agent. */
  alert: boolean;
  text: string;
  /** Epoch ms, null when not said. */
  sentAt: number | null;
}

const str = (v: unknown): string => (typeof v === 'string' ? v.trim() : '');

/** The daemon's unread count from an activity frame's `mail`; null when it says nothing (an older daemon). */
export function unreadOf(mail: unknown): number | null {
  const n = mail && typeof mail === 'object' ? (mail as { unread?: unknown }).unread : undefined;
  return typeof n === 'number' && Number.isFinite(n) && n >= 0 ? Math.floor(n) : null;
}

function senderOf(raw: unknown): { from: string; alert: boolean } {
  const f = raw && typeof raw === 'object' ? (raw as Record<string, unknown>) : {};
  const address = str(f.address);
  const alert = address === 'beagleterm' && !str(f.processId);
  const name = str(f.name) || str(f.label) || str(f.paneId)
    || (address.startsWith('client:') ? 'a command outside any terminal' : address) || 'unknown sender';
  const host = str(f.host);
  return { from: host ? `${name} on ${host}` : name, alert };
}

/** The messages of a `process:messages` reply, oldest first; anything malformed is left out. */
export function readMessages(raw: unknown): WaitingMessage[] {
  if (!Array.isArray(raw)) return [];
  return raw.flatMap((m): WaitingMessage[] => {
    if (!m || typeof m !== 'object') return [];
    const r = m as Record<string, unknown>;
    if (typeof r.messageId !== 'string' || typeof r.text !== 'string') return [];
    const at = typeof r.sentAt === 'string' ? Date.parse(r.sentAt) : NaN;
    return [{ messageId: r.messageId, ...senderOf(r.from), text: r.text, sentAt: Number.isFinite(at) ? at : null }];
  });
}

/** "3 unread messages": the mark's words everywhere. */
export function unreadWords(n: number): string {
  return `${n} unread ${n === 1 ? 'message' : 'messages'}`;
}

/** What an open list shows: what waits now, and what it already showed that the agent has read since. */
export interface ShownMessage extends WaitingMessage {
  readSince: boolean;
}

/**
 * A message never vanishes under the reader: one that was on screen and is no longer waiting stays, marked read by the
 * agent, until the list is closed.
 */
export function mergeShown(shown: readonly ShownMessage[], waiting: readonly WaitingMessage[]): ShownMessage[] {
  const now = new Set(waiting.map((m) => m.messageId));
  const had = new Set(shown.map((m) => m.messageId));
  return [
    ...shown.map((m) => ({ ...m, readSince: !now.has(m.messageId) })),
    ...waiting.filter((m) => !had.has(m.messageId)).map((m) => ({ ...m, readSince: false }))
  ];
}
