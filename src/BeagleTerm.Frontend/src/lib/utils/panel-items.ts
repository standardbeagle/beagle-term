/**
 * What the window's one panel lists (NoticeColumn): every question in the order the round answers them, then what is to be read,
 * newest first. Also which arrivals open the panel by themselves. Pure: the stores hand in what they hold.
 */
import { noticeHeadline, postSection, type Post } from '$lib/stores/post-model';
import { postItemKey } from '$lib/stores/notice-column.svelte';
import { INTERVIEW_APP, readInterview } from '$lib/components/surfaces/interview/interview-model';
import type { Surface } from '$lib/stores/surfaces.svelte';
import type { QuestionItem } from './questions';
import { isChatCaller } from './chat-caller';
import { askedAs } from './question-hold.svelte';

interface Row {
  key: string;
  title: string;
  /** Who and where, then `what`. */
  detail: string;
  /** What it is: "question", "page, 2 questions", "to read". Alone for the row of the item on screen, which says the rest itself. */
  what: string;
  /** It holds a page to read, which takes the height there is. */
  paged: boolean;
  since: number;
}

export type PanelItem =
  | (Row & { kind: 'post'; asks: boolean; post: Post })
  | (Row & { kind: 'surface'; asks: boolean; surface: Surface })
  | (Row & { kind: 'request' | 'thread' | 'listed'; asks: true });

/** The rows drawn; what is past them is in the Inbox. */
export const PANEL_ROWS = 200;

const words = (parts: ReadonlyArray<string | null | undefined>) => parts.filter(Boolean).join(' \u00b7 ');
const questions = (n: number) => (n === 1 ? 'question' : `${n} questions`);

function askingWhat(data: Record<string, unknown> | null | undefined, page: boolean): string {
  const n = data && data.app === INTERVIEW_APP ? readInterview(data).questions.length : 1;
  return page ? `page, ${questions(n)}` : questions(Math.max(1, n));
}

/** Whether a surface shows a page: its own, or the report an interview is about (the interview itself is drawn by the window). */
const pageOf = (s: { kind: string; data: Record<string, unknown> | null } | null | undefined) =>
  s?.kind === 'frame' && (s.data?.app !== INTERVIEW_APP || s.data.report === true);

function postItem(p: Post, asks: boolean): PanelItem {
  const paged = p.hasHtml || !!p.page || pageOf(p.surface);
  const what = p.snoozedUntil ? 'snoozed' : asks && p.answerable ? askingWhat(p.surface?.data, paged) : paged ? 'page' : 'to read';
  return {
    key: postItemKey(p), kind: 'post', asks, title: noticeHeadline(p),
    detail: words([p.from.name ?? p.from.agent, p.projectName, what]), what, paged, since: Date.parse(p.updatedAt), post: p
  };
}

const IN_TERMINAL = 'asked in its terminal';
const IN_CHAT = 'asked in its chat';

/** Where an item that is no card here is dealt with. */
function dealtWith(q: Extract<QuestionItem, { kind: 'request' | 'thread' | 'listed' }>): string | null {
  if (q.kind === 'listed') {
    const { noticeId, surfaceId, owner } = q.item;
    return noticeId === null && surfaceId === null && owner ? (isChatCaller(owner.processId) ? IN_CHAT : IN_TERMINAL) : null;
  }
  if (q.kind === 'request') return 'asked in a dialog';
  const it = q.entry.item;
  if (it.kind === 'thread' && it.node.kind === 'agent') return IN_CHAT;
  return it.kind === 'thread' || it.kind === 'unplaced' || it.kind === 'outcome' ? IN_TERMINAL : null;
}

/**
 * Still there to be read: open, and not read yet. One that was answered or closed is a record, whether or not anybody opened it, and
 * so is one whose answer waits for its computer.
 */
const unread = (p: Post) => p.state === 'open' && !p.cleared && !p.answerWaits;

/** Whether an item still wants something of the user: an answer, or to be read. */
export const wantsUser = (i: PanelItem): boolean => i.asks || (i.kind === 'post' && unread(i.post));

/**
 * `keep`: what the user looked at since the panel opened stays in the list, read or answered, so nothing moves away under them. What
 * they put off goes at once, except while it is the one on screen (`shown`).
 */
export function panelItems(asking: readonly QuestionItem[], posts: readonly Post[], keep: (key: string) => boolean, shown: string | null = null): PanelItem[] {
  const out: PanelItem[] = asking.map((q): PanelItem => {
    if (q.kind === 'post') return postItem(q.post, true);
    const row = { key: q.key, title: q.title, since: q.since };
    if (q.kind === 'surface') {
      const paged = pageOf(q.surface);
      const what = askingWhat(q.surface.data, paged);
      return { ...row, kind: q.kind, asks: true, detail: words([q.asker, what]), what, paged, surface: q.surface };
    }
    const what = dealtWith(q) ?? '';
    return { ...row, kind: q.kind, asks: true, detail: words([q.where, what]), what, paged: false };
  });
  const listed = new Set(out.map((i) => i.key));
  for (const p of posts) {
    const key = postItemKey(p);
    if (!listed.has(key) && ((unread(p) && postSection(p) !== null) || key === shown || (!p.snoozedUntil && keep(key)))) out.push(postItem(p, false));
  }
  return out;
}

/**
 * The questions that arrived since the last look, of hosts this window had already heard: they open the panel. What a host holds when
 * it is first heard was waiting before, and only counts in the status bar. One that comes back by itself after a snooze arrives again;
 * one the user woke has been seen.
 */
export function createArrivals() {
  const seen = new Set<string>();
  const heard = new Set<string>();
  const putOff = new Set<string>();
  return function arrived(posts: readonly Post[], listed: readonly string[]): Post[] {
    const fresh: Post[] = [];
    for (const p of posts) {
      const as = askedAs(p);
      if (p.snoozedUntil) {
        seen.add(as);
        putOff.add(as);
        continue;
      }
      if (putOff.delete(as) && p.readAt === null) seen.delete(as);
      if (seen.has(as)) continue;
      seen.add(as);
      if (heard.has(p.hostKey)) fresh.push(p);
    }
    for (const h of listed) heard.add(h);
    return fresh.sort((a, b) => a.createdAt.localeCompare(b.createdAt));
  };
}
