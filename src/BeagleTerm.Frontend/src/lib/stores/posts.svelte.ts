/**
 * Everything posted to the user (spec §6.5), mirrored per host: each project's notices — status updates,
 * direct answers, "your action needed" — and every question an agent asked (a notice with a question, a
 * reply box, a surface its emitter waits on: `surface_ask`, a form, an interview round), open or closed.
 * A notice and a question are ONE record, a post (`post.*`, the daemon's `posts.db`); this store holds each
 * host's set, merges hosts by the window's project key, and sends the user's acts back: read, dismiss,
 * press an action, answer. The notice column, the rail's queue, the Inbox and the review archive are views
 * over it (`all` is the queue, `closed` the record of what was asked and how it ended).
 *
 * For every host this window is connected to (host-links.svelte.ts), a tab there or not, it asks `post:list`,
 * which also subscribes this window to `post:changed` / `post:removed` for that host. A host whose daemon predates posts answers `unsupported`, and the store
 * falls back to `notice:list` (and `notice:changed` / `notice:removed`), where a notice is a post with fewer
 * parts and nothing in it asks a question (its questions are still the live surfaces). Unread posts survive
 * a reload and a daemon restart because the daemon keeps them; nothing here is persisted.
 *
 * An unread `action` notice asks the user to do something, so it raises attention on the desktop
 * that shows the terminal which posted it (like needs-input), and is listed under Inbox › Needs you.
 * Reading or dismissing it puts the light down.
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { onSessionManagerGone } from './session-manager-gone';
import { hostLinks, hostKeyOfRoute } from './host-links.svelte';
import { tryRequest } from './rpc';
import { loadPostPage, type PageProgress, type PageResult } from './pages';
import { askedAs, ownActs } from '$lib/utils/question-hold.svelte';
import { desktopStore } from './desktop.svelte';
import { attentionStore } from './attention.svelte';
import { editRounds } from './edit-rounds.svelte';
import { noticeColumn } from './notice-column.svelte';
import { followGiven, given } from './given.svelte';
import { answerToGive, gotNoReply, hostDidNotAnswer, isUnderway, keepsAnswerTo, mintGivenId, notConfirmed, notSentAway, withGiven } from './given-list.svelte';
import { surfaces, type Surface } from './surfaces.svelte';
import { questionFiles } from './question-files';
import { createDismissAll } from './dismiss-all.svelte';
import { fileQuestionOf, postQuestion, type Given } from '$lib/utils/question-files';
import { hostLabelOf } from '$lib/utils/host-name';
import { parseRoundDiff, type RoundDiff } from '$lib/utils/post-round';

export type {
  NoticeKind, NoticeSeverity, NoticeAction, PostOption, PostQuestion, PostAnswer, PostSurface, PostState, Post, Notice,
  PostAnswerInput
} from './post-model';
export { parsePost, inQueue, asks, isCurrent, needsUser, needsYou, putsQuestion } from './post-model';
import { resetPostDrafts } from './post-drafts';
import { noticeHeadline, parseOver, parsePost, asRead, asSnoozed, errandWaits, snoozedOf, asks, inQueue, isCurrent, objOf, putsQuestion, versionsOf, type Post, type Notice, type PostAnswerInput } from './post-model';

/** Bounds what one window holds from one host (the daemon keeps 2000). */
export const MAX_NOTICES_PER_HOST = 2000;
/** How often one listing is asked for again at most (`relist`). */
const MAX_ASKS = 5;

/**
 * Why a notice left: `withdrawn` (its poster took it down), `dismissed` (the user, here or in another
 * window), `over-cap` (the host's bound evicted it), `removed` (gone from a re-list, cause unknown).
 */
export type NoticeGoneReason = 'withdrawn' | 'dismissed' | 'over-cap' | 'removed';
export interface GoneNotice { notice: Notice; reason: NoticeGoneReason }
/** How many removed notices are remembered, so a view that showed one can say it went and why. */
export const MAX_GONE_NOTICES = 100;

const goneReasonOf = (v: unknown): NoticeGoneReason =>
  v === 'withdrawn' || v === 'dismissed' || v === 'over-cap' ? v : 'removed';

const hostOf = (connectionKey: string | null | undefined) => connectionKey || 'local';
/** The wire's word for a failure the daemon did not understand: a host from before posts. */
const isUnsupported = (e: { message: string; payload?: unknown }): boolean =>
  (objOf(e.payload)?.code ?? objOf(objOf(e.payload)?.payload)?.code) === 'unsupported' || /does not keep notices/.test(e.message);

/** Newest first. */
const newestFirst = (a: Notice, b: Notice) => b.updatedAt.localeCompare(a.updatedAt) || (a.id < b.id ? -1 : 1);

interface Stamped { sessionId?: string; sessionManagerId?: string }
/** What the daemon's post feed stamps on every change and on `post.list` (`PostFeed`). */
interface Revisioned { daemonInstanceId?: unknown; rev?: unknown }

/**
 * The refusals that say a post was settled before this answer reached its host — on another window, the phone, or
 * by a double tap. They are the post's state, not an error: the store re-reads the post and the card shows how it
 * ended ("You answered on the web client…"). Two are re-read and also said: `superseded`, which the user must act
 * on (the question changed), and `poster-gone`, because nobody got the answer the user just gave.
 */
export const SETTLED_ELSEWHERE = new Set(['answered', 'dismissed', 'withdrawn', 'expired']);
const REREAD_AND_SAID = new Set(['superseded', 'poster-gone']);
const refusalCode = (e: { payload?: unknown }): string | null => {
  const code = objOf(e.payload)?.code ?? objOf(objOf(e.payload)?.payload)?.code;
  return typeof code === 'string' ? code : null;
};

/** The most ids a host takes in one request (`ProjectMessageHandler.MaxNoticeIds`). */
const MAX_IDS = 500;

/** Exported for tests that need a second window's copy; the app uses `posts`. */
export function createPostsStore() {
  /** host → notice id → notice. */
  let byHost = $state<Record<string, Record<string, Notice>>>({});
  const hostOfManager = new Map<string, string>();
  let unsubs: Array<() => void> = [];
  /** The project whose queue the Projects lens shows, and the notice to bring into view. */
  let panel = $state<{ windowKey: string; noticeId: string | null; seq: number } | null>(null);
  /** Action notices whose attention is up: notice id → desktop. */
  const lit = new Map<string, string>();
  /** Hosts whose notice list has been heard: a notice absent from one is gone, not still loading. */
  let listedHosts = $state<Record<string, true>>({});
  /** `host\u0000id` → the last copy of a removed notice and why it went; oldest first, bounded. */
  let goneNotices = $state<Record<string, GoneNotice>>({});
  const goneKey = (host: string, id: string) => `${host}\u0000${id}`;

  function rememberGone(list: readonly Notice[], reason: NoticeGoneReason) {
    if (list.length === 0) return;
    const next = { ...goneNotices };
    for (const n of list) {
      delete next[goneKey(n.hostKey, n.id)];
      next[goneKey(n.hostKey, n.id)] = { notice: n, reason };
    }
    const keys = Object.keys(next);
    for (const k of keys.slice(0, Math.max(0, keys.length - MAX_GONE_NOTICES))) delete next[k];
    goneNotices = next;
  }

  /** A notice back under its id (a re-post by key, a re-list) is no longer gone. */
  function unforget(host: string, ids: readonly string[]) {
    if (!ids.some((id) => goneKey(host, id) in goneNotices)) return;
    const next = { ...goneNotices };
    for (const id of ids) delete next[goneKey(host, id)];
    goneNotices = next;
  }

  /** An action notice raises attention until it is read or gone (§6.5). */
  function syncAttention() {
    const want = new Map<string, Notice>();
    for (const h of Object.values(byHost))
      for (const n of Object.values(h)) if (n.kind === 'action' && !n.readAt && inQueue(n) && n.state === 'open') want.set(n.id, n);
    for (const [id, desktopId] of lit) {
      if (want.has(id)) continue;
      attentionStore.clear(desktopId, `notice:${id}`);
      lit.delete(id);
    }
    for (const [id, n] of want) {
      if (lit.has(id) || !n.from.processId) continue;
      const where = desktopStore.locateDaemonProcess(n.from.processId);
      if (!where) continue;
      attentionStore.request(where.desktopId, `notice:${id}`, n.title ?? `${n.projectName}: your action is needed`, {
        kind: 'needs-input', desktopName: where.desktopName, origin: { daemonProcessId: n.from.processId }
      });
      lit.set(id, where.desktopId);
    }
  }

  function stampOf(p: Stamped): { host: string; sm: string } | undefined {
    const sm = p.sessionManagerId ?? p.sessionId;
    if (!sm) return undefined;
    const known = hostOfManager.get(sm);
    if (known) return { host: known, sm };
    const host = hostKeyOfRoute(sm);
    return host ? { host, sm } : undefined;
  }

  function put(n: Notice) {
    const prior = byHost[n.hostKey] ?? {};
    if (!(n.id in prior) && Object.keys(prior).length >= MAX_NOTICES_PER_HOST) return;
    byHost = { ...byHost, [n.hostKey]: { ...prior, [n.id]: n } };
    questionFiles.changed(prior[n.id], n);
  }

  function drop(host: string, ids: readonly string[], reason: NoticeGoneReason) {
    const prior = byHost[host];
    if (!prior || !ids.some((id) => id in prior)) return;
    const left = ids.flatMap((id) => (prior[id] ? [prior[id]] : []));
    rememberGone(left, reason);
    for (const n of left) questionFiles.over(postQuestion(n));
    const next = { ...prior };
    for (const id of ids) delete next[id];
    byHost = { ...byHost, [host]: next };
  }

  /**
   * Each host's place in its daemon's post feed: the daemon instance and the last revision applied. A change whose
   * revision skips one means a frame was lost on the way (a full queue, a dropped socket), and the host is listed
   * again; one at or below the listed revision is already in the list.
   */
  const feed = new Map<string, { instance: string; rev: number }>();

  /** Whether to apply a revisioned change from `host`; lists the host again (and skips it) on a gap. */
  function inOrder(host: string, sessionManagerId: string, p: Revisioned): boolean {
    if (typeof p.rev !== 'number' || typeof p.daemonInstanceId !== 'string') return true;   // a daemon before revisions
    const at = feed.get(host);
    if (!at || at.instance !== p.daemonInstanceId || p.rev > at.rev + 1) {
      // A new daemon, or a gap: what this window holds may be missing changes, so it lists again.
      skipped.set(host, { instance: p.daemonInstanceId, rev: p.rev });
      if (!relisting.has(host)) void relist(host, sessionManagerId);
      return false;
    }
    if (p.rev <= at.rev) return false;
    feed.set(host, { instance: at.instance, rev: p.rev });
    return true;
  }
  const relisting = new Set<string>();
  /** The last change skipped because its host was to be listed. */
  const skipped = new Map<string, { instance: string; rev: number }>();

  /** Lists a host until the answer is from after every change that was skipped for it (model `listing-older-than-a-change`). */
  async function relist(host: string, sessionManagerId: string): Promise<void> {
    relisting.add(host);
    try {
      for (let ask = 0; ask < MAX_ASKS; ask++) {
        if (!(await refresh(sessionManagerId))) return;
        const at = feed.get(host);
        const last = skipped.get(host);
        if (!at || !last || (at.instance === last.instance && at.rev >= last.rev)) return;
      }
    } finally {
      relisting.delete(host);
      skipped.delete(host);
    }
  }

  /** Hosts whose daemon keeps posts (`post:list` answered): their `notice:*` broadcasts are not for this window. */
  const postHosts = new Set<string>();
  /** How each session manager's host was listed, once it has been: resolved by `refresh`. */
  const listing = new Map<string, Promise<'posts' | 'notices' | 'none'>>();

  function changed(p: Stamped & Revisioned & { notice?: unknown; post?: unknown }) {
    const s = stampOf(p);
    if (!s || !inOrder(s.host, s.sm, p)) return;
    const n = parseOver(p.post ?? p.notice, s.host, s.sm, (id) => byHost[s.host]?.[id]);
    if (!n) return;
    put(n);
    unforget(n.hostKey, [n.id]);
    syncAttention();
    flushSync();
  }

  // notice:* reaches this window only from a host it listed with notice:list (a daemon before posts): the
  // backend relays a host's notice.* only to a window that subscribed to it, and this one subscribes with
  // post:list wherever posts are kept. Both pairs therefore land here, never for the same host.
  function removed(p: Stamped & Revisioned & { ids?: unknown; reason?: unknown }) {
    const s = stampOf(p);
    if (!s || !Array.isArray(p.ids) || !inOrder(s.host, s.sm, p)) return;
    drop(s.host, p.ids.filter((x): x is string => typeof x === 'string'), goneReasonOf(p.reason));
    syncAttention();
    flushSync();
  }

  /** Resolves to whether the host answered. */
  async function refresh(sessionManagerId: string, connectionKey?: string | null): Promise<boolean> {
    const host = hostOf(connectionKey ?? hostKeyOfRoute(sessionManagerId));
    hostOfManager.set(sessionManagerId, host);
    let done: (how: 'posts' | 'notices' | 'none') => void = () => {};
    listing.set(sessionManagerId, new Promise((resolve) => (done = resolve)));
    let outcome = await tryRequest<{ posts?: unknown[]; notices?: unknown[] } & Revisioned>('post:list', { sessionManagerId });
    let how: 'posts' | 'notices' = 'posts';
    if (!outcome.ok && isUnsupported(outcome.error)) {
      // A daemon from before posts: its notices, and its questions stay the live surfaces they always were.
      postHosts.delete(host);
      how = 'notices';
      outcome = await tryRequest<{ notices?: unknown[] }>('notice:list', { sessionManagerId });
    } else if (outcome.ok) postHosts.add(host);
    // A host whose daemon predates notices simply has none.
    if (!outcome.ok) {
      done('none');
      return false;
    }
    const listedAt = outcome.value as Revisioned;
    const held = feed.get(host);
    if (held && listedAt.daemonInstanceId === held.instance && typeof listedAt.rev === 'number' && listedAt.rev < held.rev) {
      // From before a change this window has applied since it asked: what it holds is newer.
      done(how);
      return true;
    }
    if (typeof listedAt.rev === 'number' && typeof listedAt.daemonInstanceId === 'string')
      feed.set(host, { instance: listedAt.daemonInstanceId, rev: listedAt.rev });
    else feed.delete(host);
    const next: Record<string, Notice> = {};
    for (const raw of outcome.value.posts ?? outcome.value.notices ?? []) {
      const n = parseOver(raw, host, sessionManagerId, (id) => byHost[host]?.[id]);
      if (n && Object.keys(next).length < MAX_NOTICES_PER_HOST) next[n.id] = n;
    }
    // What left while this window was not listening: gone, for a reason nobody told us.
    const before = byHost[host] ?? {};
    const left = Object.values(before).filter((n) => !(n.id in next));
    rememberGone(left, 'removed');
    for (const n of left) questionFiles.over(postQuestion(n));
    for (const n of Object.values(next)) questionFiles.changed(before[n.id], n);
    unforget(host, Object.keys(next));
    byHost = { ...byHost, [host]: next };
    if (!listedHosts[host]) listedHosts = { ...listedHosts, [host]: true };
    syncAttention();
    flushSync();
    done(how);
    return true;
  }

  async function read(todo: readonly Notice[], clear: boolean): Promise<string | null> {
    if (todo.length === 0) return null;
    // Read at once here; the host's notice.changed confirms it.
    const now = new Date().toISOString();
    for (const n of todo) put(asRead(n, now, clear));
    syncAttention();
    let refused: string | null = null;
    for (const [sessionManagerId, group] of byManager(todo)) {
      const outcome = await tryRequest(postHosts.has(group[0].hostKey) ? 'post:read' : 'notice:read', { sessionManagerId, ids: group.map((n) => n.id), ...(clear ? { clear, ...versionsOf(group) } : {}) });
      if (outcome.ok) continue;
      refused ??= outcome.error.message;
      // Refused: what asks is still to be dealt with, so it is listed again.
      for (const n of clear ? group : []) {
        const held = byHost[n.hostKey]?.[n.id];
        if (held && held.updatedAt === n.updatedAt && !n.cleared) put({ ...held, cleared: false });
      }
    }
    return refused;
  }

  async function snooze(todo: readonly Notice[], until: string | null): Promise<string | null> {
    if (todo.length === 0) return null;
    const now = new Date().toISOString();
    const held = (n: Notice) => byHost[n.hostKey]?.[n.id];
    for (const n of todo) put(asSnoozed(n, until, now));
    const shown = new Map(todo.map((n) => [n, held(n)]));
    syncAttention();
    let refused: string | null = null;
    for (const [sessionManagerId, group] of byManager(todo)) {
      const outcome = await tryRequest('post:snooze', { sessionManagerId, ids: group.map((n) => n.id), until });
      if (outcome.ok) continue;
      refused ??= outcome.error.message;
      // Refused: it stands where it did, unless its host has said more meanwhile (a reply can be lost after the change was made).
      for (const n of group) if (held(n) !== undefined && held(n) === shown.get(n)) put(n);
      syncAttention();
    }
    return refused;
  }

  /** Groups notices by the route to address each host's daemon through. */
  function byManager(list: readonly Notice[]): Map<string, Notice[]> {
    const out = new Map<string, Notice[]>();
    for (const n of list) {
      const live = hostLinks.routeTo(n.hostKey) ?? n.sessionManagerId;
      out.set(live, [...(out.get(live) ?? []), n]);
    }
    return out;
  }

  /** The whole post from its host — a closed one's surface data included — or null. */
  async function fetchPost(n: Post): Promise<Post | null> {
    const [sessionManagerId] = [...byManager([n]).keys()];
    const outcome = await tryRequest<{ post?: unknown; notice?: unknown }>(postHosts.has(n.hostKey) ? 'post:get' : 'notice:get', { sessionManagerId, id: n.id });
    return outcome.ok ? parsePost(outcome.value.post ?? outcome.value.notice, n.hostKey, n.sessionManagerId) : null;
  }

  /**
   * An answer, given to its host, or kept on this computer while that host is away. Both under one id, so one that arrived although
   * its reply was lost is not given twice. `settled`: the question ended before it.
   */
  async function give(n: Post, input: PostAnswerInput): Promise<Given> {
    return questionFiles.send(postQuestion(n), (uploads) => giveWith(n, input, uploads));
  }

  /** {@link give}, with the files its caller has looked up. */
  async function giveWith(n: Post, input: PostAnswerInput, uploads: readonly string[]): Promise<Given> {
    ownActs.mark(askedAs(n));
    const done = await deliver(n, input, uploads);
    if (done.refused) ownActs.undo(askedAs(n));
    return done;
  }

  async function deliver(n: Post, input: PostAnswerInput, uploads: readonly string[]): Promise<Given> {
    const waits = given.find('answer', n.hostKey, n.id);
    if (waits && isUnderway(waits)) return { refused: 'You answered this already. Take that answer back to give another' };
    const answerId = mintGivenId();
    const on = fileQuestionOf(n);
    const tried = !hostLinks.isAway(n.hostKey);
    if (tried) {
      const [sessionManagerId] = [...byManager([n]).keys()];
      const outcome = await tryRequest<{ post?: unknown; notice?: unknown }>(postHosts.has(n.hostKey) ? 'post:answer' : 'notice:answer', {
        sessionManagerId, id: n.id,
        ...(input.choices?.length ? { choices: input.choices } : {}),
        ...(input.text?.trim() ? { text: input.text.trim() } : {}),
        ...(input.actionId ? { actionId: input.actionId } : {}),
        ...(input.values ? { values: input.values } : {}),
        ...(input.answers ? { answers: input.answers } : {}),
        ...(input.edit ? { edit: input.edit } : {}),
        ...(uploads.length ? { files: uploads.map((uploadId) => ({ uploadId, ...(on ? { question: on } : {}) })) } : {}),
        // The version the user read: a question re-posted since is refused as `superseded`, never answered blind.
        ...(n.updatedAt && (!n.round || input.answers) ? { seen: n.updatedAt } : {}),
        ...(n.updatedAt && !n.round ? { answerId } : {})
      });
      if (outcome.ok) {
        const answered = parsePost(outcome.value.post ?? outcome.value.notice, n.hostKey, n.sessionManagerId);
        if (answered) {
          put(answered);
          syncAttention();
          flushSync();
        }
        return { refused: null };
      }
      const code = refusalCode(outcome.error);
      if (code && (SETTLED_ELSEWHERE.has(code) || REREAD_AND_SAID.has(code))) {
        // Settled before this answer arrived (first answer wins): show the post as it now stands, not an error.
        const now = await fetchPost(n);
        if (now) {
          put(now);
          syncAttention();
          flushSync();
        }
        if (SETTLED_ELSEWHERE.has(code)) return { refused: null, settled: true };
      }
      // Not its host's word: the host did not answer, or it went meanwhile and another daemon spoke for it.
      if (n.hostKey === 'local' || !(hostDidNotAnswer(outcome.error) || (code === 'not-found' && hostLinks.isAway(n.hostKey))))
        return { refused: gotNoReply(outcome.error) ? notConfirmed(hostLabelOf(n.hostKey)) : outcome.error.message };
    }
    // The files are on that host, and an answer kept here would arrive without them: it stays a draft.
    if (!keepsAnswerTo(n) || uploads.length) return { refused: (tried ? notConfirmed : notSentAway)(hostLabelOf(n.hostKey)) };
    const notKept = await given.give(answerToGive(n, input, answerId, noticeHeadline(n)));
    // Not kept, but tried before: that try may have arrived.
    return { refused: notKept && tried ? notConfirmed(hostLabelOf(n.hostKey)) : notKept };
  }

  /** Dismisses notices: gone from the host. One that waits to be done elsewhere stays. */
  async function dismiss(all: readonly Notice[]): Promise<string | null> {
    const list = all.filter((n) => !errandWaits(n));
    let refused: string | null = null;
    for (const n of list) ownActs.mark(askedAs(n));
    const batches = [...byManager(list)].flatMap(([route, group]) =>
      Array.from({ length: Math.ceil(group.length / MAX_IDS) }, (_, i) => [route, group.slice(i * MAX_IDS, (i + 1) * MAX_IDS)] as const));
    for (const [sessionManagerId, group] of batches) {
      const outcome = await tryRequest(postHosts.has(group[0].hostKey) ? 'post:dismiss' : 'notice:dismiss', { sessionManagerId, ids: group.map((n) => n.id), ...versionsOf(group) });
      if (!outcome.ok) {
        for (const n of group) ownActs.undo(askedAs(n));
        refused ??= outcome.error.message;
        continue;
      }
      // What only informed is gone; what asked is closed and kept as the record (the host's post:changed confirms it).
      const now = new Date().toISOString();
      // A dismissed post is read, as the daemon records it (`ReadAt ?? now`), so no count waits on the echo.
      // Not over one posted again meanwhile: that is a new question, and it waits.
      const same = (n: Notice) => (byHost[n.hostKey]?.[n.id] ?? n).postedAt === n.postedAt;
      for (const n of group.filter((n) => asks(n) && same(n))) put({ ...n, dismissedAt: now, waits: 'none', readAt: n.readAt ?? now, cleared: true, state: n.state === 'open' ? 'dismissed' : n.state });
      drop(group[0].hostKey, group.filter((n) => !asks(n) && same(n)).map((n) => n.id), 'dismissed');
    }
    syncAttention();
    flushSync();
    return refused;
  }

  const everyPost = (): Post[] => Object.values(byHost).flatMap((h) => Object.values(h)).map((p) => withGiven(p, given)).sort(newestFirst);
  const together = createDismissAll({ held: (n) => byHost[n.hostKey]?.[n.id], dismiss });
  /** The queue: what is posted and not dismissed or withdrawn. */
  const allNotices = (): Notice[] => everyPost().filter((n) => inQueue(n) && !together.isAway(n));

  return {
    /** The queue — every post not dismissed or withdrawn — newest first. */
    get all(): Notice[] {
      return allNotices();
    },
    /** What asked and is closed (answered, dismissed, withdrawn, or past answering): the record. Newest first. */
    get closed(): Post[] {
      return everyPost().filter((p) => (p.surface !== null || p.question !== null || p.answer !== null) && (!inQueue(p) || p.state !== 'open' || p.resolved !== null));
    },
    /** Every post asking the user something it can still answer, newest first (the question views). */
    get questions(): Post[] {
      return allNotices().filter(putsQuestion);
    },
    /** Whether a host's daemon keeps posts (its closed questions are here, not in the old review archive). */
    keepsPosts(hostKey: string): boolean {
      return postHosts.has(hostKey);
    },
    /** How a session manager's host was listed, once it has been (`none`: not at all). */
    whenListed(sessionManagerId: string): Promise<'posts' | 'notices' | 'none'> {
      return listing.get(sessionManagerId) ?? Promise.resolve('none');
    },
    get unread(): Notice[] {
      return allNotices().filter((n) => !n.readAt);
    },
    /** What the Inbox lists: what informs until it is read, what asks until it is dealt with (the daemon's `cleared`). */
    get inInbox(): Notice[] {
      return allNotices().filter((n) => !n.cleared && !n.answerWaits);
    },
    /**
     * A project's notices as its lists show them, newest first: `current` (unread, or still needing the user) and
     * `earlier` (read). The one the panel shows stays current until the user closes it or moves on, so it never goes from under them.
     */
    listsFor(windowKey: string): { current: Notice[]; earlier: Notice[] } {
      const current: Notice[] = [];
      const earlier: Notice[] = [];
      for (const n of allNotices()) {
        if (n.windowKey !== windowKey) continue;
        (isCurrent(n) || noticeColumn.isShown(n) ? current : earlier).push(n);
      }
      return { current, earlier };
    },
    /** A project's notices (by the window's project key), read ones included, newest first. */
    forProject(windowKey: string): Notice[] {
      return allNotices().filter((n) => n.windowKey === windowKey);
    },
    /** One notice by its host and id (ids are per host). */
    find(hostKey: string, id: string): Notice | undefined {
      const n = byHost[hostKey]?.[id];
      return n && withGiven(n, given);
    },
    /** Whether the host's list has been heard, so a notice absent from it is gone rather than loading. */
    listed(hostKey: string): boolean {
      return listedHosts[hostKey] === true;
    },
    /** The hosts heard so far. */
    get listedHosts(): string[] {
      return Object.keys(listedHosts);
    },
    /** The last copy of a notice that left, and why; undefined while it is live or never seen. */
    gone(hostKey: string, id: string): GoneNotice | undefined {
      return goneNotices[goneKey(hostKey, id)];
    },
    /**
     * A project's unread notices: its queue's (`forProject`) not yet read. The one count every project view shows —
     * the rail's row, the queue's header, the mini view's and the detail panel's badge (`countsWithSharedRead`).
     */
    unreadCount(windowKey: string): number {
      let count = 0;
      for (const h of Object.values(byHost)) for (const n of Object.values(h)) if (n.windowKey === windowKey && !n.readAt && inQueue(n) && !together.isAway(n)) count++;
      return count;
    },
    /** Marks notices read: they were opened. One that asks something stays listed. Resolves to the first refusal text, or null. */
    markRead(list: readonly Notice[]): Promise<string | null> {
      return read(list.filter((n) => !n.readAt), false);
    },
    /** The user's own "Mark read" or "Clear": off their lists, unanswered. Resolves to the first refusal text, or null. */
    clear(list: readonly Notice[]): Promise<string | null> {
      return read(list.filter((n) => !errandWaits(n) && (!n.cleared || n.snoozedUntil !== null)), true);
    },
    /** Puts notices off until a moment, or brings them back now (null). Resolves to the first refusal text, or null. */
    snooze(list: readonly Notice[], until: number | null): Promise<string | null> {
      return snooze(list.filter((n) => (until === null ? n.snoozedUntil !== null : n.snoozable)), until === null ? null : new Date(until).toISOString());
    },
    /** What the user put off, the one that comes back first on top. */
    get snoozed(): Notice[] {
      return snoozedOf(allNotices());
    },
    /** The user did what only they could, at a place that does not say so itself. */
    async errandDone(n: Notice): Promise<string | null> {
      const [sessionManagerId] = [...byManager([n]).keys()];
      const outcome = await tryRequest<{ ids?: unknown }>('post:dismiss', { sessionManagerId, ids: [n.id], done: true, postedAt: n.postedAt });
      if (!outcome.ok) return outcome.error.message;
      // Not taken: it ended, or its place says how it stands. The host's frame brings which.
      if (!Array.isArray(outcome.value.ids) || !outcome.value.ids.includes(n.id)) return null;
      drop(n.hostKey, [n.id], 'dismissed');
      syncAttention();
      flushSync();
      return null;
    },
    dismiss,
    /** Dismisses what of the list only wants to be read; it can be undone for a moment (`dismiss-all.svelte.ts`). */
    dismissAll: together.dismissAll,
    /** Dismissed with others a moment ago: off the lists, still to be undone or on its way. */
    isAway: together.isAway,
    /** What the last `dismissAll` did, with its Undo while there is one. */
    get dismissedAll() {
      return together.said;
    },
    closeDismissedAll: together.closeSaid,
    /** The user pressed one of a notice's actions: recorded on the host and reported to the poster. */
    async press(n: Notice, actionId: string): Promise<string | null> {
      const [sessionManagerId] = [...byManager([n]).keys()];
      const outcome = await tryRequest(postHosts.has(n.hostKey) ? 'post:action' : 'notice:action', {
        sessionManagerId, id: n.id, actionId,
        // Which version was pressed: one posted again since is refused, not answered unread.
        ...(n.updatedAt ? { seen: n.updatedAt } : {})
      });
      return outcome.ok ? null : outcome.error.message;
    },
    /**
     * The user answers a post in place: options chosen and/or text written (a question, a reply box), or one of its
     * surface's actions with the values sent. The daemon delivers it to the poster (the event `surface_ask` reads,
     * or its mailbox) and records it; the host's post:changed brings the answered post. While its host is away the answer is kept on
     * this computer (`given`) and given when the host is back, if the question still stands. Resolves to a refusal, or null.
     */
    async answer(n: Post, input: PostAnswerInput): Promise<string | null> {
      return (await give(n, input)).refused;
    },
    /** {@link answer}, for a caller that shows the question itself, has its files, and must know that it ended first. */
    giveWith,
    /**
     * Both sides of a Program Edit diff offer, read by its host's daemon now (the user opened it): the other side
     * (`left`: the `against` path, or the file at the revision — `content: null` when the file is not there) and the
     * file (`right`). A refusal is its message.
     */
    async roundDiff(n: Post): Promise<{ ok: true; diff: RoundDiff } | { ok: false; error: string }> {
      const [sessionManagerId] = [...byManager([n]).keys()];
      const outcome = await tryRequest<Record<string, unknown>>('post:roundDiff', { sessionManagerId, id: n.id });
      if (!outcome.ok) return { ok: false, error: outcome.error.message };
      const diff = parseRoundDiff(outcome.value);
      return diff ? { ok: true, diff } : { ok: false, error: 'The diff could not be read.' };
    },
    /** A post's page: a notice's own, or the one its surface showed. */
    async page(n: Notice, onProgress?: PageProgress): Promise<PageResult> {
      const [sessionManagerId] = [...byManager([n]).keys()];
      return loadPostPage(n, sessionManagerId ?? null, postHosts.has(n.hostKey) ? 'post:get' : 'notice:get', tryRequest, onProgress);
    },
    /** The whole post — a closed one's surface data included — or null. */
    full: fetchPost,
    /** The queue the Projects lens shows (null: none). */
    get panel(): { windowKey: string; noticeId: string | null; seq: number } | null {
      return panel;
    },
    /** Shows a project's queue in the Projects lens; the rail switches to it. */
    openPanel(windowKey: string, noticeId: string | null = null) {
      panel = { windowKey, noticeId, seq: (panel?.seq ?? 0) + 1 };
    },
    closePanel() {
      panel = null;
    },
    refresh,
    changed,
    removed,
    start() {
      if (unsubs.length) return;
      unsubs = [
        on<Stamped & { post?: unknown }>('post:changed', changed),
        on<Stamped & { ids?: unknown; reason?: unknown }>('post:removed', removed),
        on<Stamped & { notice?: unknown }>('notice:changed', changed),
        on<Stamped & { ids?: unknown; reason?: unknown }>('notice:removed', removed),
        hostLinks.onLinked((l) => void refresh(l.sessionManagerId, l.connectionKey)),
        onSessionManagerGone((id) => hostOfManager.delete(id)),
        ...followGiven()
      ];
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      byHost = {};
      listedHosts = {};
      goneNotices = {};
      hostOfManager.clear();
      postHosts.clear();
      listing.clear();
      feed.clear();
      relisting.clear();
      skipped.clear();
      for (const [id, desktopId] of lit) attentionStore.clear(desktopId, `notice:${id}`);
      lit.clear();
      panel = null;
      together.reset();
      questionFiles.reset();
      resetPostDrafts();
    }
  };
}

export const posts = createPostsStore();
posts.start();

// An editor answering a Program Edit round answers through here — by the round's post when it is listed, else by its
// id on its host (a reload reopened the editor before the host's list came back).
editRounds.useAnswerer(async (link, input) => {
  const known = posts.find(link.hostKey, link.postId);
  if (known) return posts.answer(known, input);
  const sessionManagerId = hostLinks.routeTo(link.hostKey);
  if (!sessionManagerId) return 'Its host is not connected.';
  const outcome = await tryRequest('post:answer', { sessionManagerId, id: link.postId, ...(input.edit ? { edit: input.edit } : {}) });
  return outcome.ok ? null : outcome.error.message;
});

// A question drawn as a surface (a form, an interview round) is answered as its post, so that its answer is given once and may wait too.
const openPostOf = (s: Surface): Notice | undefined => {
  const host = hostKeyOfRoute(s.sessionManagerId);
  return posts.all.find((p) => p.state === 'open' && p.surface?.id === s.id && p.from.processId === s.ownerProcessId
    && (host ? p.hostKey === host : p.sessionManagerId === s.sessionManagerId));
};
surfaces.useAsked((s) => openPostOf(s) !== undefined);
surfaces.useAnswerer((s, actionId, values, uploads) => {
  const post = openPostOf(s);
  if (!post) return null;
  if (!posts.keepsPosts(post.hostKey) || s.kind === 'frame' || !post.surface?.actions.some((a) => a.id === actionId && a.effect.type === 'event')) {
    return { shownAs: askedAs(post) };
  }
  return posts.giveWith(post, { actionId, ...(values ? { values } : {}) }, uploads);
});

/** The store's name in the queue's views (one store: the notices are its posts). */
export const notices = posts;
