/**
 * What the Inbox lists under "Needs you", from the ONE list of what waits for the user (`needs-you-list.ts`): a row for each wait,
 * longest waiting first, so the badge, the rows, Ctrl+Alt+J, the bar and the planning pages say the same number and go the same way.
 *
 * `seen` is what the window sees by itself (`buildInbox`). The list is made from that and from the daemons' own lists, so nothing
 * here may go back into it. A wait the window has a row for keeps that row, wherever `buildInbox` had put it; one that only a
 * daemon knows gets a plain row. What the window had under Needs you and the list does not count goes:
 *   - a notice that wants something done and asks nothing: to To review. An agent can do it; the user may read it;
 *   - a terminal another window holds whose own card asks: to To review, where it can still be taken over. The card is what waits;
 *   - a prompt or question its daemon does not list, or a terminal whose own card asks: off. It is over, or it is that card's.
 *
 * Without a list (nobody keeps one) everything is as the window sees it.
 */
import { asksUser, errandWaits } from '$lib/stores/post-model';
import type { AccountAsk } from './account-ask';
import { hostLabelOf } from './host-name';
import { eligibleOf, type InboxAct, type InboxEntry, type InboxLists } from './inbox-items';
import { waitKey, type NeedsYouList, type Wait } from './needs-you-list';
import { attentionAct, attentionKind, GUESSED, lastKnown } from './plan-overview';
import type { PlanAttentionItem } from './project-plan';
import { isHeldElsewhere, type QuestionItem } from './questions';

export interface InboxNeeds {
  lists: InboxLists;
  /** The rows that count, in the order Ctrl+Alt+J takes. */
  counted: InboxEntry[];
  /** How many need the user: `counted`, and those a host counts without listing them. */
  total: number;
}

/** The daemon's terminal a row is about. */
function terminalOf(e: InboxEntry): string | null {
  if (e.item.kind === 'outcome' || e.item.kind === 'unplaced') return e.item.daemonProcessId;
  if (e.item.kind === 'return') return e.item.daemonProcessId ?? null;
  if (e.item.kind !== 'thread') return null;
  const n = e.item.node;
  if (n.kind === 'task') return n.workerActivityId ?? null;
  return n.kind === 'process' || n.kind === 'terminal' ? n.activityId : null;
}

/** The terminal itself waits, not a card, notice or plan of it. */
const waitingTerminal = (i: PlanAttentionItem): string | null =>
  (i.noticeId === null && i.surfaceId === null && i.itemId === null ? i.owner?.processId ?? null : null);

const uncapitalized = (s: string) => s.charAt(0).toLowerCase() + s.slice(1);

/** A wait that only its daemon lists. `known`: the row the window has for its terminal, which says better what and where it is. */
function listedRow(key: string, wait: PlanAttentionItem, known?: InboxEntry): InboxEntry {
  const act: InboxAct | null = known?.open ?? (attentionAct(wait).act === null ? null : { act: 'open-listed', wait });
  return {
    key,
    item: { kind: 'listed', key, wait },
    section: 'needs',
    // What it asks; a known row's title is the terminal's name, and its question stands below.
    title: known?.title ?? wait.title,
    orb: 'needs',
    phrases: [
      known ? wait.title : uncapitalized(attentionKind(wait)),
      ...(wait.old ? [lastKnown(wait.hostLabel)] : []),
      ...(wait.guess ? [GUESSED] : [])
    ],
    where: known?.where ?? [...(wait.project ? [wait.project] : []), ...(wait.hostKey !== 'local' ? [hostLabelOf(wait.hostKey, wait.hostLabel)] : [])],
    ...(known?.card ? { card: known.card, whereTitle: known.whereTitle } : {}),
    since: wait.since || undefined,
    act,
    open: act
  };
}

/** A post the window's own list leaves out (one that asks for no attention, though it asks). */
function postRow(q: QuestionItem & { kind: 'post' }): InboxEntry {
  const { post } = q;
  const key = `project-notice:${post.id}`;
  const act: InboxAct = { act: 'open-notices', windowKey: post.windowKey, noticeId: post.id, asks: asksUser(post) };
  return {
    key,
    item: { kind: 'project-notice', key, noticeId: post.id, windowKey: post.windowKey, action: true },
    section: 'needs', title: q.title, orb: 'needs', phrases: ['needs you', ...(q.asker ? [q.asker] : [])], where: q.where ? [q.where] : [],
    since: q.since, act, open: act, ...(errandWaits(post) ? {} : { clear: { act: 'read-notice', windowKey: post.windowKey, noticeId: post.id } as InboxAct })
  };
}

/** A row the window had elsewhere, or had here: under Needs you, as waiting since when its daemon says. */
function asNeeds(row: InboxEntry, since: number): InboxEntry {
  const it = row.item;
  if (it.kind !== 'project-notice' || row.section === 'needs') return { ...row, section: 'needs', orb: 'needs', since };
  return { ...row, section: 'needs', orb: 'needs', since, item: { ...it, action: true }, phrases: ['needs you', ...row.phrases.slice(1)] };
}

/** A notice that wants something done and asks the user nothing. */
const forAnAgent = (row: InboxEntry): InboxEntry => ({ ...row, section: 'review', orb: 'unv', phrases: ['something to do', ...row.phrases.slice(1)] });

/** A terminal another window holds, whose wait has a row of its own: what can be done about the terminal stays. */
const heldBeside = (row: InboxEntry): InboxEntry => ({ ...row, section: 'review', orb: 'unv' });

/** Every row can be put away. Where neither a daemon nor the window has a way of its own, it is hidden here and stays open. */
const clearable = (row: InboxEntry, wait: Wait): InboxEntry =>
  (row.clear || row.dismiss ? row : { ...row, clear: { act: 'clear-local', askKey: waitKey(wait) } });

/** The card of every terminal that stands at one account question. What can be done about a single terminal is not on it. */
function accountRow(account: AccountAsk, wait: Wait, row: InboxEntry): InboxEntry {
  const key = `account:${account.key}`;
  const names = account.terminals.map((t) => t.name);
  return {
    key, item: { kind: 'listed', key, wait: wait.item }, section: 'needs', orb: 'needs', title: account.prompt.question,
    phrases: names.length === 1 ? ['needs you', names[0]] : ['needs you', `${names.length} sessions`, names.join(', ')],
    where: names.length === 1 ? row.where : [], since: wait.question.since, act: null, open: names.length === 1 ? row.open : null,
    clear: { act: 'clear-local', askKey: waitKey(wait) }, account
  };
}

export function inboxNeeds(seen: InboxLists, list: NeedsYouList | null): InboxNeeds {
  if (!list) {
    const counted = eligibleOf(seen);
    return { lists: seen, counted, total: counted.length };
  }
  const own = new Map([...seen.needs, ...seen.review].map((e) => [e.key, e]));
  const others = [...seen.review, ...seen.working, ...seen.noStatus];
  /** Rows that stand under Needs you now, by their key and by the terminal they are about: never in a second section. */
  const used = new Set<string>();
  const waiting = new Set<string>();
  /** Terminals with any row of their wait here: also one that stands as its card's. */
  const listed = new Set([...list.waits, ...list.hidden].flatMap(({ item, account }) => account?.terminals.map((t) => t.processId) ?? (item.owner ? [item.owner.processId] : [])));
  /** The rows that the window's own questions keep: a terminal's prompt beside its consent is a second one. */
  const taken = new Set(list.waits.flatMap(({ question: q }) => (q.kind === 'request' || q.kind === 'thread' ? [q.entry.key] : [])));

  const rowOf = ({ item, question: q }: Wait): InboxEntry => {
    // By its field: two kinds share one type, and the compiler would not rule that out below by asking for each kind.
    if ('entry' in q) {
      // That another window holds it says nothing of what the terminal does, so the window may have a row for that as well.
      const held = isHeldElsewhere(q.entry) ? terminalOf(q.entry) : null;
      if (held !== null) waiting.add(held);
      return own.get(q.entry.key) ?? q.entry;
    }
    if (q.kind === 'post') {
      const { surface, from, id } = q.post;
      const row = (surface && own.get(`surface:${from.processId}:${surface.id}`)) || own.get(`project-notice:${id}`);
      // Two questions on one card: the second has a row of its own.
      return row && !used.has(row.key) ? asNeeds(row, q.since) : postRow(q);
    }
    if (q.kind === 'surface') {
      const row = own.get(q.key);
      return row ? asNeeds(row, q.since) : listedRow(q.key, item);
    }
    const id = waitingTerminal(q.item);
    if (id === null) return listedRow(q.key, q.item);
    waiting.add(id);
    // It has its row here, which the window had left to the terminal's card.
    const rows = seen.needs.filter((e) => terminalOf(e) === id && !taken.has(e.key) && !used.has(e.key));
    const mine = rows.find(isHeldElsewhere) ?? rows[0];
    if (mine) return asNeeds(mine, q.since);
    const known = others.find((e) => terminalOf(e) === id);
    // An agent's turn that ended on a question: its row says the question already.
    return known?.item.kind === 'outcome' && known.item.outcome === 'asked' ? asNeeds(known, q.since) : listedRow(q.key, q.item, known);
  };
  const needs: InboxEntry[] = [];
  for (const wait of list.waits) {
    const own = rowOf(wait);
    used.add(own.key);
    for (const t of wait.account?.terminals ?? []) waiting.add(t.processId);
    const row = wait.account ? accountRow(wait.account, wait, own) : clearable(own, wait);
    used.add(row.key);
    needs.push(row);
  }

  const heldRows: InboxEntry[] = [];
  for (const e of seen.needs) {
    if (used.has(e.key) || !isHeldElsewhere(e)) continue;
    const id = terminalOf(e);
    if (id !== null && waiting.has(id)) continue;
    if (id !== null) waiting.add(id);
    heldRows.push(heldBeside(e));
  }

  /** An agent's turn that ended on a question the user put away here: its row says only that question. */
  const putAway = new Set(list.hidden.flatMap(({ item }) => waitingTerminal(item) ?? []));
  const isPutAway = (e: InboxEntry) => e.item.kind === 'outcome' && e.item.outcome === 'asked' && putAway.has(e.item.daemonProcessId);
  const elsewhere = (e: InboxEntry) => !isPutAway(e) && !used.has(e.key) && !waiting.has(terminalOf(e) ?? '');
  /** A host's card says how many wait there that have no row of their own. */
  const told = (e: InboxEntry): InboxEntry => {
    const here = e.foldedTerminals?.filter((id) => listed.has(id)).length ?? 0;
    return here === 0 ? e : { ...e, foldedNeeds: e.foldedNeeds! - here || undefined };
  };
  const counted = needs.map(told);
  const left = [...seen.needs.filter((e) => e.item.kind === 'project-notice' && !used.has(e.key)).map(forAnAgent), ...heldRows];
  const review = [...seen.review.filter(elsewhere).map(told), ...left];
  if (left.length > 0) review.sort((a, b) => (b.since ?? 0) - (a.since ?? 0) || (a.key < b.key ? -1 : a.key > b.key ? 1 : 0));

  return {
    lists: { needs: counted, review, working: seen.working.filter(elsewhere).map(told), noStatus: seen.noStatus.filter(elsewhere) },
    counted,
    total: list.total
  };
}
