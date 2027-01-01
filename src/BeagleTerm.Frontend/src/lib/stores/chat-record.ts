/**
 * The chat's record as this window reads it: the host stamps each entry with an id and the time it was, and what the window
 * shows for it keeps both, so a reload, a second window and a restart show the same chat. Outside the record (what this
 * window says itself) an entry gets an id of its own and the time it is shown.
 */

import type { ChatMessage } from './ai-chat.svelte';
import { count } from '$lib/utils/formats.svelte';

/** What an entry of the transcript begins with. */
export interface EntryMark {
  id: string;
  /** When it was. Missing for one recorded before the host kept times. */
  timestamp?: Date;
  /** The record's id for the line this entry begins with: what is in front of it can be asked for by it. */
  record?: string;
}

/** The place in the record that is being shown. */
export interface RecordPoint {
  /** When it was; undefined when nobody kept it. */
  readonly at: Date | undefined;
  /** It is read back from the record of an `/acp` chat: the clocks count from `at`, not from now. */
  readonly past?: boolean;
  /** The mark of the next entry shown from here. */
  mark(): EntryMark;
}

/** What this window says itself, now. */
export const HERE: RecordPoint = {
  get at() { return new Date(); },
  mark: () => ({ id: crypto.randomUUID(), timestamp: new Date() })
};

/** What happened at a time nobody kept, under no id. */
const UNKNOWN: RecordPoint = { at: undefined, mark: () => ({ id: crypto.randomUUID() }) };

function dateOf(at: unknown): Date | undefined {
  if (typeof at !== 'string' && typeof at !== 'number') return undefined;
  const date = new Date(at);
  return Number.isNaN(date.getTime()) ? undefined : date;
}

/** @param record Left out when what is in front of the entry cannot be asked for by its id. */
function pointOf(id: string, at: Date | undefined, record?: string): RecordPoint {
  let shown = 0;
  return {
    at,
    mark: () => {
      const n = shown++;
      return { id: n ? `${id}:${n}` : id, ...(at ? { timestamp: at } : {}), ...(record && n === 0 ? { record } : {}) };
    }
  };
}

/** The point an `/acp` notification names (`entry`). A host that stamps none: now, or an unknown time in a replay. */
export function pointOfNotification(payload: unknown, replaying: boolean): RecordPoint {
  const entry = (payload as { entry?: { id?: unknown; at?: unknown } } | null | undefined)?.entry;
  if (typeof entry?.id === 'string' && entry.id) return { ...pointOf(entry.id, dateOf(entry.at), entry.id), past: replaying };
  return replaying ? UNKNOWN : HERE;
}

const STAMP_LINE = 'beagleterm_stamp';

/** Follows the stamps in `/claude`'s stream: each stands in front of the lines that were read from the CLI together. */
export function createStampReader() {
  let stamp: { id: string; at: Date | undefined } | null = null;
  let lines = 0;

  return {
    /** The point of one line, or null for a stamp, which is nothing to show. */
    read(raw: unknown, replaying: boolean): RecordPoint | null {
      const line = (raw ?? {}) as { type?: unknown; id?: unknown; at?: unknown; uuid?: unknown; timestamp?: unknown; beagleterm_seed?: unknown };
      if (line.type === STAMP_LINE) {
        stamp = typeof line.id === 'string' && line.id ? { id: line.id, at: dateOf(line.at) } : null;
        lines = 0;
        return null;
      }
      // A piece of what is being written is not in the record: the line that says it whole is.
      if (line.type === 'stream_event') return HERE;
      const own = typeof line.uuid === 'string' && line.uuid ? line.uuid : undefined;
      const at = dateOf(line.timestamp);
      // The host's own line (what the user said) has no stamp in front: it says both itself.
      if (own && line.beagleterm_seed === true) return pointOf(own, at, own);
      if (!stamp) return own ? pointOf(own, at ?? (replaying ? undefined : new Date())) : replaying ? pointOf(crypto.randomUUID(), at) : HERE;
      const n = lines++;
      return pointOf(own ?? `${stamp.id}:${n}`, at ?? stamp.at, n === 0 ? stamp.id : undefined);
    },
    /** The stream is over; another one follows. */
    end() { stamp = null; }
  };
}

/** How many entries a cursor names. Its host takes 160 characters, and an id has up to 36. */
const NAMED_ENTRIES = 4;

/**
 * The cursor for what stands in front of `messages`, oldest first. The first few entries are named: one could be an entry the
 * host's disk refused, which is not in the record.
 */
export function cursorBefore(messages: ChatMessage[]): string {
  const named = new Set<string>();
  for (const { record } of messages) {
    if (record) named.add(record);
    if (named.size === NAMED_ENTRIES) break;
  }
  return `e${[...named].join(',')}`;
}

/** What was said is on record now: the message on screen takes the record's id and time. */
export function withPlace(messages: ChatMessage[], text: string, point: RecordPoint): ChatMessage[] {
  const at = messages.findLastIndex((m) => m.role === 'user' && !m.record && m.content === text);
  if (at < 0) return messages;
  const { id: _, ...place } = point.mark();
  return messages.with(at, { ...messages[at], ...place });
}

/** The agent has a message that the host could not write down. */
export const NOT_RECORDED = 'Your message was sent, but its host could not save it. It will be missing here after a restart.';

/** What stands where the host could not write part of an `/acp` chat down (`acp.gap`). */
export function gapNote(gap: { lost?: unknown; prompt?: unknown }): string {
  if (gap.prompt === true) return NOT_RECORDED;
  const lost = typeof gap.lost === 'number' && gap.lost > 0 ? ` (${count(gap.lost)} ${gap.lost === 1 ? 'update' : 'updates'})` : '';
  return `Part of this chat is missing here: its host could not save it${lost}.`;
}
