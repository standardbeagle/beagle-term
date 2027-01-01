/**
 * The questions waiting on the user, from every source, in one list: the highest-priority class of
 * everything the window tells the user. A question outranks any status or notice, stays until it is
 * answered (never auto-dismissed, never only in a list), and the window says how many there are
 * across every terminal and host (`QuestionsPill`, `NoticeColumn`).
 *
 * Pure: the store (`questions.svelte.ts`) hands it what the posts, surfaces and Inbox stores hold.
 * This is what the WINDOW sees asking; which of it counts is its daemon's list (`needs-you-list.ts`).
 * Nothing here decides whether something asks — the daemon did (`answerable`, a surface's pending
 * review, a terminal's needs-input), the prompt stores hold what the backend is asking. This only
 * collects them, drops the second copy of one question, and orders them oldest first (the one that
 * has waited longest is the one to answer first).
 *
 * Sources, one row each:
 *   - post: a post that asks the user (`asksUser`) — an option question, an interview round, a form, a
 *     message that asks in plain words (a surface its emitter waits on is a post too);
 *   - surface: a surface waiting on an answer from a host that predates posts (on a host that keeps
 *     posts the same surface is a post, and that row wins);
 *   - request: a credential or replace-the-server question the backend is asking (it has its dialog);
 *   - thread: an agent or terminal blocked on the user — a permission prompt, an AskUserQuestion, a
 *     prompt read at a terminal's cursor. Answered where it is; the row goes there.
 */
import type { Post } from '$lib/stores/post-model';
import type { Surface } from '$lib/stores/surfaces.svelte';
import type { InboxEntry } from './inbox-items';
import { ANSWER_TO, askText } from './ask-text';
import type { PlanAttentionItem } from './project-plan';
import type { RailNode } from './rail-nodes';
import { withLocalTimes } from './time-link';

interface QuestionBase {
  key: string;
  since: number;
  title: string;
  asker: string | null;
  where: string | null;
  /** The project it belongs to (a post's window key), when known: the next question prefers the same one. */
  group: string | null;
}

export type QuestionItem =
  | (QuestionBase & { kind: 'post'; post: Post })
  | (QuestionBase & { kind: 'surface'; surface: Surface })
  | (QuestionBase & { kind: 'request' | 'thread'; entry: InboxEntry })
  /** One its daemon lists and the window holds nothing of: a question in a plan, an outage (needs-you-list.ts). */
  | (QuestionBase & { kind: 'listed'; item: PlanAttentionItem });

export interface QuestionSources {
  /** Posts that ask the user, those too that were put away. */
  posts: readonly Post[];
  /** Surfaces waiting on an answer (`reviews.pending`), with when they asked. */
  surfaces: readonly { surface: Surface; since: string }[];
  /** The Inbox's Needs you entries: its requests and blocked threads are questions. */
  needs: readonly InboxEntry[];
  /** Why a terminal waits, in its daemon's words. */
  whyWaits?: (activityId: string) => string | undefined;
  now: number;
}

function sinceOf(text: string | null | undefined, fallback: number): number {
  const t = text ? Date.parse(text) : NaN;
  return Number.isFinite(t) ? t : fallback;
}

function postTitle(p: Post): string {
  return p.title?.trim()
    || (p.body && withLocalTimes(p.body))?.replace(/\s+/g, ' ').trim().slice(0, 80)
    || 'Question';
}

/** Whether an Inbox Needs-you entry is something asking the user, rather than a host outage or a notice. */
export function isQuestionEntry(e: InboxEntry): boolean {
  if (e.item.kind === 'request' || e.item.kind === 'unplaced') return true;
  // A terminal another window holds, on no desktop open here: as one that is on a desktop.
  if (e.item.kind === 'return') return e.item.reason === 'held-elsewhere';
  return e.item.kind === 'thread' && e.orb === 'needs';
}

function askersOf(e: InboxEntry): string[] {
  if (e.item.kind === 'unplaced') return [e.item.daemonProcessId];
  if (e.item.kind === 'return') return e.item.daemonProcessId ? [e.item.daemonProcessId] : [];
  if (e.item.kind !== 'thread') return [];
  const node: RailNode = e.item.node;
  if (node.kind === 'task') return node.workerActivityId ? [node.workerActivityId] : [];
  // A chat is its card’s only while it waits on that alone: a permission it asks for is a question of its own.
  if (node.kind === 'agent') return node.cardAskerId ? [node.cardAskerId] : [];
  return ['activityId' in node ? node.activityId : null, 'ownerProcessId' in node ? node.ownerProcessId : null].filter((id): id is string => !!id);
}

/** Another window holds its terminal: the row offers to take it over. */
export function isHeldElsewhere(e: InboxEntry): boolean {
  if (e.item.kind === 'return') return e.item.reason === 'held-elsewhere';
  return e.item.kind === 'thread' && (e.item.node.interruption === 'held-elsewhere' || e.item.node.facts?.interruption === 'held-elsewhere');
}

/** It waits for something its own card does not say: a prompt on its screen. Not known: it is the card's. */
function waitsForMore(evidence: string | undefined): boolean {
  return askText(evidence) !== null && !evidence!.startsWith(ANSWER_TO) && !/^a question( \u00b7|$)/.test(evidence!);
}

export function questionsFrom(src: QuestionSources): QuestionItem[] {
  const out: QuestionItem[] = [];

  // Surface ids are minted by the daemon (unique per host, and in practice globally): a surface that
  // is also a post is the post's row.
  const postSurfaces = new Set<string>();
  // The terminals whose question is a post: their needs-input row is the same question, asked once.
  const askers = new Set<string>();
  /** Those of them whose post still stands. */
  const asking = new Set<string>();
  for (const p of src.posts) {
    if (p.surface) postSurfaces.add(p.surface.id);
    if (p.from.processId) askers.add(p.from.processId);
    // Put away with its X: off every list, and its terminal's waiting does not take its place.
    if (p.cleared) continue;
    if (p.from.processId) asking.add(p.from.processId);
    out.push({
      kind: 'post',
      key: `post:${p.hostKey}:${p.id}`,
      since: sinceOf(p.updatedAt, src.now),
      title: postTitle(p),
      asker: p.from.name ?? p.from.agent ?? null,
      where: p.projectName || null,
      group: p.windowKey || null,
      post: p
    });
  }

  for (const r of src.surfaces) {
    const s = r.surface;
    if (postSurfaces.has(s.id)) continue;
    askers.add(s.ownerProcessId);
    asking.add(s.ownerProcessId);
    out.push({
      kind: 'surface',
      key: `surface:${s.ownerProcessId}:${s.id}`,
      since: sinceOf(r.since, src.now),
      title: s.title ?? 'Question',
      asker: s.emitter?.name ?? null,
      where: null,
      group: null,
      surface: s
    });
  }

  for (const e of src.needs) {
    if (!isQuestionEntry(e)) continue;
    // That another window holds a terminal is no part of the question that was put away there.
    const absorbing = isHeldElsewhere(e) ? asking : askers;
    const asker = askersOf(e).find((id) => absorbing.has(id));
    if (asker !== undefined && !waitsForMore(src.whyWaits?.(asker))) continue;
    out.push({
      kind: e.item.kind === 'request' ? 'request' : 'thread',
      key: e.key,
      since: e.since ?? src.now,
      title: e.title,
      asker: null,
      where: e.where.join(' · ') || null,
      group: null,
      entry: e
    });
  }

  return out.sort((a, b) => a.since - b.since || (a.key < b.key ? -1 : a.key > b.key ? 1 : 0));
}
