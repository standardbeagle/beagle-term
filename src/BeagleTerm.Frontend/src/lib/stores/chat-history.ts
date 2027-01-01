/**
 * The older part of a chat, page by page, from the record its host keeps (`chat.history`). A page is shown by what shows the
 * live chat (`claude-stream.ts`, `acp-stream.ts`), into a session of its own, and then stands in front of what is there.
 */
import { createAiChatSession, type AiChatSession } from './ai-chat.svelte';
import type { PastTotals } from './agent-stats.svelte';
import { tryRequest } from './rpc';

export interface ChatOnHost {
  chat: 'claude' | 'acp';
  /** The chat's id on its host: the process of a `/claude` chat, the session of an `/acp` one. */
  id: string;
  sessionManagerId?: string;
}

interface HistoryPage { found?: boolean; lines?: unknown; before?: unknown; totals?: unknown }

/** A session a page is shown into: all of it is kept, and it is never on screen itself. */
export function createPageSession(): AiChatSession {
  const page = createAiChatSession();
  page.readingOlder = true;
  return page;
}

/** What `before` in a host's answer says; undefined when it says nothing (a host that keeps no pages). */
function cursorIn(answer: unknown): string | null | undefined {
  const before = (answer as { before?: unknown } | null | undefined)?.before;
  return typeof before === 'string' && before ? before : before === null ? null : undefined;
}

/**
 * The host gave this window the newest page of the chat, and says in `answer` where the rest is. What the chat did in the rest
 * is asked for, so that its header counts the whole chat and not the page.
 */
export function pageOpened(session: AiChatSession, host: ChatOnHost, answer: unknown): void {
  const before = cursorIn(answer) ?? null;
  session.olderBefore = before;
  if (before === null) return;
  const chat = session.sessionId;
  const reading = session.stats.reading;
  void tryRequest<{ page?: HistoryPage }>('chat:history', { ...asked(host, before), totals: true }).then((outcome) => {
    if (!outcome.ok || session.sessionId !== chat || session.stats.reading !== reading) return;
    const totals = outcome.value.page?.totals;
    if (totals && typeof totals === 'object') session.stats.recordPast(totals as PastTotals);
  });
}

const asked = (host: ChatOnHost, before?: string) =>
  ({ chatId: host.id, chat: host.chat, ...(before ? { before } : {}), ...(host.sessionManagerId ? { sessionManagerId: host.sessionManagerId } : {}) });

/**
 * Puts the page in front of the first message there. Returns why it could not, for the user; null when it did, or when there
 * was nothing to read any more. The cursor stays after a failure, so that it can be asked again.
 */
export async function addOlderPage(session: AiChatSession, host: ChatOnHost, show: (lines: string[]) => AiChatSession): Promise<string | null> {
  const before = session.olderBefore;
  if (before === null) return null;
  const chat = session.sessionId;
  const outcome = await tryRequest<{ page?: HistoryPage }>('chat:history', asked(host, before));
  // Meanwhile it was read anew, or cut elsewhere: this page does not belong in front of it.
  if (session.olderBefore !== before || session.sessionId !== chat) return null;
  if (!outcome.ok) return outcome.error.message;
  const page = outcome.value.page;
  if (!page?.found || !Array.isArray(page.lines)) return 'The host has no record of what came before.';
  const lines = page.lines.filter((l): l is string => typeof l === 'string');
  session.addOlder(show(lines), cursorIn(page) ?? null);
  return null;
}

/** No more of a record than this is held at once, in characters. */
const MAX_RECORD_CHARS = 100_000_000;

export interface ChatRecordRead {
  /** The oldest page first. */
  pages: string[][];
  /** Why there is more to the record than `pages`, for the user; null when they are all of it. */
  missing: string | null;
}

/** Reads the whole record of a chat, from its newest page to its beginning. What was read before a failure is given. */
export async function readWholeRecord(host: ChatOnHost, signal?: AbortSignal, maxChars = MAX_RECORD_CHARS): Promise<ChatRecordRead> {
  const pages: string[][] = [];
  const ended = (missing: string | null): ChatRecordRead => ({ pages: pages.reverse(), missing });
  let chars = 0;
  for (let before: string | undefined; ;) {
    const outcome = await tryRequest<{ page?: HistoryPage }>('chat:history', asked(host, before), { signal });
    if (!outcome.ok) return ended(outcome.error.message);
    const page = outcome.value.page;
    if (!page?.found || !Array.isArray(page.lines)) return ended('The host has no record of it.');
    const lines = page.lines.filter((l): l is string => typeof l === 'string');
    pages.push(lines);
    chars += lines.reduce((n, l) => n + l.length, 0);
    const next = cursorIn(page) ?? null;
    if (next === null) return ended(null);
    if (next === before || chars > maxChars) return ended('The chat is too long to be read whole.');
    before = next;
  }
}
