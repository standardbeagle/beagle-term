/**
 * What waits for the user, as ONE list for every place that shows or counts it: the planning pages, the bar at the bottom, and
 * the Inbox with its badge and Ctrl+Alt+J (`inbox-needs.ts`).
 *
 * Each daemon decides for its own host (`project.attention`, asked as `plan:attention`). The window adds to that only
 *   - what no daemon can know: its own dialogs, a question inside a chat panel, a terminal another window holds;
 *   - what a daemon was not asked about yet: a question that came up after that ask went out, until the next one is answered;
 *   - what it holds of a host that has no such list (an older daemon, or none read yet).
 * And it leaves out what it saw end after that ask went out, so an answered question is gone at once. "After" goes by the
 * number of asks sent (`Seen`), not by a time: a host's clock is not the window's.
 *
 * Pure: the store (`questions.svelte.ts`) hands it what it holds.
 */
import { asksForPlan, needsUser, type Post } from '$lib/stores/post-model';
import type { Attention, PlanHost } from '$lib/types/project-plan';
import type { ProjectPrompt } from '$lib/types/project-summary';
import { accountAsk, accountKey, type AccountAsk, type AccountTerminal } from './account-ask';
import { hostLabelOf } from './host-name';
import { attentionFrom, from, type PlanAttentionItem, type PlanOverview, type PlanProject } from './project-plan';
import { isHeldElsewhere as isHeldEntry, type QuestionItem } from './questions';

/** A host's answer, with the number of the ask it came to. */
export type AskedAttention = Attention & { ask: number };

/**
 * When the window saw what can ask come up and go, each as the number of asks that were out by then: an answer to a later ask
 * knows of it.
 */
export interface Seen {
  since: ReadonlyMap<string, number>;
  ended: ReadonlyMap<string, number>;
}
export const NOTHING_SEEN: Seen = { since: new Map(), ended: new Map() };
const MAX_ENDED = 500;

export function look(before: Seen, ids: Iterable<string>, asks: number): Seen {
  const since = new Map<string, number>();
  for (const id of ids) since.set(id, before.since.get(id) ?? asks);
  const ended = new Map([...before.ended].filter(([id]) => !since.has(id)));
  for (const id of before.since.keys()) if (!since.has(id)) ended.set(id, asks);
  return { since, ended: new Map([...ended].slice(-MAX_ENDED)) };
}

const noticeAt = (hostKey: string, id: string) => `notice ${hostKey} ${id}`;
const surfaceAt = (owner: string, id: string) => `surface ${owner} ${id}`;
const promptAt = (processId: string) => `prompt ${processId}`;
const turnAt = (processId: string) => `turn ${processId}`;

/**
 * Everything the window sees that a daemon may list, by what it is there. `prompts`: every terminal that waits, those too that
 * `held` leaves out because their host is away or a card of theirs is shown instead. Left out is not over.
 */
export function idsOf(src: {
  prompts: readonly string[];
  posts: readonly Post[]; surfaces: readonly { id: string; ownerProcessId: string }[]; held: readonly QuestionItem[]; turns: readonly { daemonProcessId: string }[];
}): string[] {
  return [
    ...src.posts.filter((p) => p.dismissedAt === null).map((p) => noticeAt(p.hostKey, p.id)),
    ...src.surfaces.map((s) => surfaceAt(s.ownerProcessId, s.id)),
    ...new Set(src.prompts.map(promptAt)),
    ...src.turns.map((t) => turnAt(t.daemonProcessId)),
    ...src.held.map((q) => q.key)
  ];
}

/**
 * The hosts' answers to this list's own asks. A host that has given none yet, while others have, is as the pages read it (`read`),
 * with what the window saw since: nothing it waits for is left out until it answers.
 */
export function ownOrRead(own: readonly PlanHost<AskedAttention>[], read: readonly PlanHost<Attention>[]): PlanHost<AskedAttention>[] {
  const asRead = read.map((h) => ({ ...h, result: h.result && { ...h.result, ask: 0 } }));
  if (own.length === 0) return asRead;
  return own.map((h) => (h.result !== null || h.unsupported ? h : { ...h, result: asRead.find((r) => r.hostKey === h.hostKey)?.result ?? null }));
}

export interface NeedsYouSources {
  /** What each host answered; empty until one has. */
  hosts: readonly PlanHost<AskedAttention>[];
  /** The daemons that said they stop, by instance: their terminals are gone, and those of the next one on that host are not. */
  stopped: ReadonlySet<string>;
  seen: Seen;
  /** Every post the window holds, closed ones too. */
  posts: readonly Post[];
  /** What the window itself sees asking (`questionsFrom`). */
  held: readonly QuestionItem[];
  /** The host a daemon's terminal runs on; null when the window does not know it. */
  hostOf: (processId: string) => string | null;
  /** The question the window itself asks on this terminal's behalf (a secret's consent), by its id: no daemon knows. */
  holds: (processId: string) => string | null;
  /** The account question a terminal stands at (`account-ask.ts`); undefined where it stands at none. */
  accountPrompt?: (processId: string) => ProjectPrompt | undefined;
  /** Whether the user put this wait away in this window, by its `waitKey`. */
  isHidden?: (key: string) => boolean;
}

/** One wait, as a planning page lists it and as the questions queue shows it. */
export interface Wait {
  item: PlanAttentionItem;
  question: QuestionItem;
  /** The account question, with every terminal that stands at it: this wait is all of theirs, as waiting since the first. */
  account?: AccountAsk;
}

export interface NeedsYouList {
  waits: Wait[];
  /** All of them: a host lists only its longest waiting. */
  total: number;
  /** What the user put away here and still waits: in no count, and told of so that it can be brought back. */
  hidden: Wait[];
}

/**
 * Names ONE ask for being put away here: another question, or the same one asked anew, has another key and shows. What only the
 * window sees may have no time of its own; its `since` is then the clock, which would show it again at once.
 */
export function waitKey({ item: i, question: q, account }: Wait): string {
  // Of these terminals: one that comes to the question later was not put away.
  if (account) return `wait:${JSON.stringify(account.terminals.map((t) => [t.hostKey, t.processId, t.prompt.id]))}`;
  const timeless = (q.kind === 'thread' || q.kind === 'request') && i.heldKey !== undefined && q.entry.since === undefined;
  return `wait:${JSON.stringify([i.hostKey, i.noticeId, i.surfaceId, i.itemId, i.number, i.owner?.processId ?? null, i.heldKey ?? null, i.title, timeless ? null : i.since])}`;
}

/** The daemon's terminal an inbox entry is about; null for what is no terminal of a daemon. */
function terminalOf(q: QuestionItem): string | null {
  if (q.kind === 'post') return q.post.from.processId;
  if (q.kind === 'surface') return q.surface.ownerProcessId;
  if (q.kind !== 'thread') return null;
  const it = q.entry.item;
  if (it.kind === 'unplaced') return it.daemonProcessId;
  if (it.kind === 'return') return it.daemonProcessId ?? null;
  if (it.kind !== 'thread') return null;
  const n = it.node;
  return n.kind === 'process' || n.kind === 'terminal' ? n.activityId : n.kind === 'task' ? (n.workerActivityId ?? null) : null;
}

/** No daemon knows of it: a dialog of the window, a chat's question, a terminal another window holds or this one waits on. */
function isOwn(q: QuestionItem, holds: NeedsYouSources['holds']): boolean {
  if (q.kind === 'request') return true;
  if (q.kind !== 'thread') return false;
  const id = terminalOf(q);
  return id === null || holds(id) !== null || isHeldElsewhere(q);
}

function isHeldElsewhere(q: QuestionItem): boolean {
  return q.kind === 'thread' && isHeldEntry(q.entry);
}

/** The entry tells the window's own question (a secret's consent), not the prompt the terminal is at: those are two. */
function asksItself(q: QuestionItem, holds: NeedsYouSources['holds']): boolean {
  const id = terminalOf(q);
  return id !== null && holds(id) !== null && !isHeldElsewhere(q);
}

function hostOfHeld(q: QuestionItem, hostOf: NeedsYouSources['hostOf']): string | null {
  if (q.kind === 'post') return q.post.hostKey;
  const id = terminalOf(q);
  if (id === null) return null;
  const said = q.kind === 'thread' && q.entry.item.kind === 'thread' ? q.entry.item.node.hostKey : null;
  return said ?? hostOf(id);
}

/** The window has seen the end of what this entry asks, or its daemon has stopped. What it never held says nothing. */
function isOver(i: PlanAttentionItem, post: Post | undefined, seen: Seen, ask: number, stopped: boolean): boolean {
  const gone = (id: string) => (seen.ended.get(id) ?? -1) >= ask;
  if (!post) {
    if (i.noticeId !== null) return gone(noticeAt(i.hostKey, i.noticeId));
    if (i.owner === null || i.itemId !== null) return false;
    // A notice outlives the daemon it was given to, a terminal does not.
    if (stopped) return true;
    if (i.surfaceId !== null) return gone(surfaceAt(i.owner.processId, i.surfaceId));
    return gone((i.kind === 'question' ? turnAt : promptAt)(i.owner.processId));
  }
  if (post.dismissedAt !== null || post.state !== 'open' || post.cleared) return true;
  return (i.kind === 'question' || i.kind === 'decision') && (post.resolved !== null || post.pressed !== null || post.answerWaits === true);
}

/** As a planning page lists what only the window sees. */
function asItem(q: QuestionItem, hostKey: string): PlanAttentionItem {
  const post = q.kind === 'post' ? q.post : null;
  const owner = terminalOf(q);
  return {
    kind: q.kind === 'thread' ? 'waiting' : q.kind === 'request' ? 'decision' : 'question',
    title: q.title, since: q.since, key: post?.projectKey ?? null, project: post?.projectName || null, projectKey: post?.windowKey ?? null,
    guess: false, noticeId: post?.id ?? null, surfaceId: q.kind === 'surface' ? q.surface.id : null, itemId: post && asksForPlan(post) ? post.itemId! : null, number: null, url: null, readAt: null,
    owner: owner === null ? null : { processId: owner, name: q.asker ?? q.where ?? 'a terminal', agent: null },
    hostKey, hostLabel: hostLabelOf(hostKey, null), heldKey: q.key
  };
}

/** As the queue shows an entry of a daemon that the window holds nothing of. */
function asQuestion(i: PlanAttentionItem, post: Post | undefined): QuestionItem {
  const base = { since: i.since, title: i.title, asker: i.owner?.name ?? null, where: i.project, group: i.projectKey };
  return post
    ? { ...base, kind: 'post', key: `post:${post.hostKey}:${post.id}`, post }
    : { ...base, kind: 'listed', key: `listed:${i.hostKey}:${i.noticeId ?? i.surfaceId ?? i.itemId ?? i.owner?.processId ?? i.since}`, item: i };
}

/** One wait for all terminals that stand at the same account question, in the place of the one that has waited longest. `waits` is in order. */
function withAccountAsks(waits: readonly Wait[], src: NeedsYouSources): Wait[] {
  if (!src.accountPrompt) return [...waits];
  const groups = new Map<string, { at: Wait; terminals: AccountTerminal[] }>();
  const out: Wait[] = [];
  for (const w of waits) {
    const { item: i, question: q } = w;
    const id = i.noticeId === null && i.surfaceId === null && i.itemId === null && !asksItself(q, src.holds) ? i.owner?.processId ?? null : null;
    const prompt = id === null ? undefined : src.accountPrompt(id);
    if (!prompt) {
      out.push(w);
      continue;
    }
    const terminal = { processId: id!, hostKey: i.hostKey, name: i.owner!.name, prompt };
    const group = groups.get(accountKey(prompt));
    if (group) group.terminals.push(terminal);
    else {
      const at = { item: { ...i, title: prompt.question }, question: { ...q, title: prompt.question } };
      groups.set(accountKey(prompt), { at, terminals: [terminal] });
      out.push(at);
    }
  }
  for (const { at, terminals } of groups.values()) at.account = accountAsk(terminals);
  return out;
}

export function needsYouFrom(src: NeedsYouSources): NeedsYouList {
  const answered = src.hosts.filter((h): h is PlanHost<AskedAttention> & { result: AskedAttention } => h.result !== null);
  const askOf = new Map(answered.map((h) => [h.hostKey, h.result.ask]));
  const waits: Wait[] = [];
  const used = new Set<string>();
  /** Terminals whose own waiting is listed, by one of the entries the window may have for each. */
  const terminals = new Set<string>();
  let notListed = 0;
  // Of two entries for one terminal the one that offers to take it over stands.
  const held = [...src.held.filter(isHeldElsewhere), ...src.held.filter((q) => !isHeldElsewhere(q))];

  for (const h of answered) {
    notListed += Math.max(0, h.result.needsYouTotal - h.result.needsYou.length);
    const posts = src.posts.filter((p) => p.hostKey === h.hostKey);
    const heldFor = (is: (q: QuestionItem) => boolean) => held.find((q) => !used.has(q.key) && is(q));
    for (const item of attentionFrom(h.result.needsYou, from(h))) {
      const post = posts.find((p) => (item.noticeId !== null ? p.id === item.noticeId
        : item.surfaceId !== null && p.surface?.id === item.surfaceId && (item.owner === null || p.from.processId === item.owner.processId)));
      if (isOver(item, post, src.seen, h.result.ask, src.stopped.has(h.result.daemonInstanceId))) continue;
      const mine = post ? heldFor((q) => q.kind === 'post' && q.post.hostKey === post.hostKey && q.post.id === post.id)
        : item.surfaceId !== null ? heldFor((q) => q.kind === 'surface' && q.surface.id === item.surfaceId && (item.owner === null || q.surface.ownerProcessId === item.owner.processId))
        : item.itemId === null && item.noticeId === null && item.owner !== null ? heldFor((q) => q.kind === 'thread' && terminalOf(q) === item.owner!.processId && !asksItself(q, src.holds))
        : undefined;
      const question = mine ? { ...mine, since: item.since } : asQuestion(item, post);
      if (used.has(question.key)) continue;
      used.add(question.key);
      if (item.owner !== null && item.noticeId === null && item.surfaceId === null && item.itemId === null) terminals.add(item.owner.processId);
      waits.push({ item, question });
    }
  }

  // A question about a host holds every terminal on it: that is one question.
  const asked = new Set<string>();
  for (const q of held) {
    if (used.has(q.key)) continue;
    const waiter = q.kind === 'thread' && !asksItself(q, src.holds) ? terminalOf(q) : null;
    if (waiter !== null && terminals.has(waiter)) continue;
    const id = q.kind === 'thread' && !isHeldElsewhere(q) ? terminalOf(q) : null;
    const hold = id === null ? null : src.holds(id);
    if (hold !== null && asked.has(hold)) continue;
    if (hold !== null) asked.add(hold);
    const host = hostOfHeld(q, src.hostOf);
    const ask = host === null || isOwn(q, src.holds) ? undefined : askOf.get(host);
    // Its host was asked after this came up, and does not count it.
    if (ask !== undefined && ask > (src.seen.since.get(q.key) ?? -1)) continue;
    if (waiter !== null) terminals.add(waiter);
    waits.push({ item: asItem(q, host ?? 'local'), question: q });
  }

  waits.sort((a, b) => a.question.since - b.question.since || (a.question.key < b.question.key ? -1 : a.question.key > b.question.key ? 1 : 0));
  const isHidden = (w: Wait) => src.isHidden?.(waitKey(w)) ?? false;
  const all = withAccountAsks(waits, src);
  const hidden = all.filter(isHidden);
  const shown = hidden.length === 0 ? all : all.filter((w) => !isHidden(w));
  return { waits: shown, total: shown.length + notListed, hidden };
}

/**
 * The page's read with the one list in it, so that its counts are the bar's: the overview was read at another moment, and
 * knows nothing of what only the window sees.
 */
export function withNeedsYou(o: PlanOverview, list: NeedsYouList): PlanOverview {
  const needsYou = list.waits.map((w) => w.item);
  const hidden = list.hidden.map((w) => w.item);
  // As the daemon counts them: a project's own, and those in a terminal that works on one of its pieces.
  const of = (p: PlanProject, items: readonly PlanAttentionItem[]): number => {
    const on = new Set(p.pieces.flatMap((x) => x.terminals.map((t) => t.processId)));
    return items.filter((i) => i.projectKey === p.key || (i.owner !== null && on.has(i.owner.processId))).length;
  };
  // Where a host did not list them all, how many are of which project only its overview knows.
  const cut = list.total > needsYou.length;
  const projects = o.projects.map((p) => {
    const n = of(p, needsYou);
    const count = cut ? Math.max(n, p.counts.needsYou - of(p, hidden)) : n;
    return count === p.counts.needsYou ? p : { ...p, counts: { ...p.counts, needsYou: count } };
  });
  return { ...o, projects, needsYou, needsYouTotal: list.total };
}

/**
 * Changes whenever something that may ask comes up, goes or is dealt with: the daemons' lists are then out of date. A notice that
 * only tells something is not in it, however often it is written again.
 */
export function heldSignature(ids: readonly string[], posts: readonly Post[]): string {
  const told = new Set(posts.filter((p) => !needsUser(p) && !p.answerable).map((p) => noticeAt(p.hostKey, p.id)));
  const waiting = posts.filter(needsUser).map((p) => `${noticeAt(p.hostKey, p.id)} ${p.readAt !== null} ${p.cleared === true} ${p.answerable}`);
  return [...ids.filter((id) => !told.has(id)), ...waiting].sort().join('\n');
}
