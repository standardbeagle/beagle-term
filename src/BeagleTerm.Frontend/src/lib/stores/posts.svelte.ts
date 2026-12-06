/**
 * Everything posted to the user (spec §6.5), mirrored per host: each project's notices — status updates,
 * direct answers, "your action needed" — and every question an agent asked (a notice with a question, a
 * reply box, a surface its emitter waits on: `surface_ask`, a form, an interview round), open or closed.
 * A notice and a question are ONE record, a post (`post.*`, the daemon's `posts.db`); this store holds each
 * host's set, merges hosts by the window's project key, and sends the user's acts back: read, dismiss,
 * press an action, answer. The notice column, the rail's queue, the Inbox and the review archive are views
 * over it (`all` is the queue, `closed` the record of what was asked and how it ended).
 *
 * On every `sm:connected` it asks `post:list`, which also subscribes this window to `post:changed` /
 * `post:removed` for that host. A host whose daemon predates posts answers `unsupported`, and the store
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
import { tryRequest } from './rpc';
import { sessionManagerStore } from './session-manager.svelte';
import { desktopStore } from './desktop.svelte';
import { attentionStore } from './attention.svelte';
import { windowKeyOf } from '$lib/utils/rail-projects';
import { editRounds } from './edit-rounds.svelte';
import { parseRound, parseRoundDiff, type PostRound, type RoundDiff } from '$lib/utils/post-round';

export type NoticeKind = 'update' | 'answer' | 'action';
export type NoticeSeverity = 'info' | 'warning' | 'error';

export interface NoticeAction {
  id: string;
  label: string;
  /** `event`, `open-panel:<id>`, `open-file:<path>[:<line>]` or `command:<line>`. */
  effect: string;
}

export interface PostOption {
  id: string;
  label: string;
  detail: string | null;
}

/** A post's question: options to choose from (one, or several when `multiple`), and/or free text. */
export interface PostQuestion {
  options: PostOption[];
  /** The poster's recommendation: option ids. */
  recommended: string[];
  multiple: boolean;
  freeText: boolean;
}

/** How the user answered: the action (or `answer`), the chosen options, the text, the values sent. */
export interface PostAnswer {
  actionId: string | null;
  choices: string[];
  text: string | null;
  values: Record<string, unknown> | null;
  /** `event` (queued for the poster, as `surface_ask` reads it) or `mailbox` (a reply in its mailbox). */
  via: 'event' | 'mailbox';
  at: string;
  label: string | null;
}

/** The surface a post was opened for (it asked by being waited on): what it showed, and its actions. */
export interface PostSurface {
  id: string;
  kind: string;
  placement: string;
  /** Absent in a list for a closed post (`post:get` fetches it). */
  data: Record<string, unknown> | null;
  hasPage: boolean;
  actions: Array<{ id: string; label: string; style: string | null; effect: { type: string; target: string | null; command: string | null } }>;
}

/** `open` until it is answered, dismissed by the user, or withdrawn by its poster. */
export type PostState = 'open' | 'answered' | 'dismissed' | 'withdrawn';

export interface Post {
  id: string;
  /** The daemon's project key; `projectKey` qualified by host is `windowKey`. */
  projectKey: string;
  windowKey: string;
  projectName: string;
  hostKey: string;
  kind: NoticeKind;
  severity: NoticeSeverity;
  category: string | null;
  key: string | null;
  title: string | null;
  /** The poster's one-line TL;DR, shown in narrow places (the rail) instead of the body. */
  summary: string | null;
  body: string | null;
  hasHtml: boolean;
  /** Where the host wrote the HTML page, for the viewer. */
  htmlPath: string | null;
  actions: NoticeAction[];
  from: { processId: string | null; name: string | null; agent: string | null };
  createdAt: string;
  updatedAt: string;
  readAt: string | null;
  pressed: { actionId: string; at: string } | null;
  /**
   * What it asked for no longer applies, and why — the daemon's verdict (`InboxRule`): `pressed` (an action
   * was pressed), `answered` (the user typed into, or answered, its terminal after it was posted),
   * `poster-gone` (its terminal ended and its buttons went only to it). A resolved notice is also read.
   */
  resolved: { reason: string; at: string } | null;
  /** The session manager it was heard through: the host's daemon is addressed by it. */
  sessionManagerId: string;
  state: PostState;
  /** Set once it left the queue (dismissed, withdrawn); a post that asked is kept, closed, as the record. */
  dismissedAt: string | null;
  /** The poster's thread its answers are queued under (a surface's id, or `notice:<id>`). */
  thread: string | null;
  question: PostQuestion | null;
  answer: PostAnswer | null;
  surface: PostSurface | null;
  /** It asks in plain words, with no question: the user may reply, and the reply goes to the poster's mailbox. */
  replyable: boolean;
  /** The daemon will take an answer to it now (open, unanswered, its poster may still hear). */
  answerable: boolean;
  cwd: string | null;
  /** The repository its terminal was in when it asked (a surface's question), as the daemon resolved it. */
  repo: Record<string, unknown> | null;
  /** A Program Question / Edit round (the open protocols): its questions or file, claimed app, expiry, state. */
  round: PostRound | null;
}

/** A notice is a post: the name the queue's views have always used. */
export type Notice = Post;

/** Bounds what one window holds from one host (the daemon keeps 2000). */
export const MAX_NOTICES_PER_HOST = 2000;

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
const str = (v: unknown) => (typeof v === 'string' ? v : null);
const objOf = (v: unknown): Record<string, unknown> | null =>
  v && typeof v === 'object' && !Array.isArray(v) ? (v as Record<string, unknown>) : null;
const strings = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : []);
const STATES = new Set<PostState>(['open', 'answered', 'dismissed', 'withdrawn']);

function parseQuestion(v: unknown): PostQuestion | null {
  const q = objOf(v);
  if (!q) return null;
  const options = Array.isArray(q.options)
    ? (q.options as unknown[]).flatMap((o): PostOption[] => {
        const x = objOf(o);
        return x && typeof x.id === 'string' && typeof x.label === 'string' ? [{ id: x.id, label: x.label, detail: str(x.detail) }] : [];
      })
    : [];
  return { options, recommended: strings(q.recommended), multiple: q.multiple === true, freeText: q.freeText === true };
}

function parseAnswer(v: unknown): PostAnswer | null {
  const a = objOf(v);
  if (!a) return null;
  return {
    actionId: str(a.actionId),
    choices: strings(a.choices),
    text: str(a.text),
    values: objOf(a.values),
    via: a.via === 'mailbox' ? 'mailbox' : 'event',
    at: str(a.at) ?? '',
    label: str(a.label)
  };
}

function parseSurface(v: unknown): PostSurface | null {
  const s = objOf(v);
  if (!s || typeof s.id !== 'string') return null;
  return {
    id: s.id,
    kind: str(s.kind) ?? 'markdown',
    placement: str(s.placement) ?? 'panel',
    data: objOf(s.data),
    hasPage: s.hasPage === true,
    actions: Array.isArray(s.actions)
      ? (s.actions as unknown[]).flatMap((a) => {
          const x = objOf(a);
          if (!x || typeof x.id !== 'string' || typeof x.label !== 'string') return [];
          const e = objOf(x.effect);
          return [{ id: x.id, label: x.label, style: str(x.style), effect: { type: str(e?.type) ?? 'event', target: str(e?.target), command: str(e?.command) } }];
        })
      : []
  };
}

/** A wire record made safe to hold, or null. */
export function parsePost(raw: unknown, hostKey: string, sessionManagerId: string): Post | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.id !== 'string' || typeof r.projectKey !== 'string') return null;
  const from = (r.from && typeof r.from === 'object' ? r.from : {}) as Record<string, unknown>;
  const pressed = r.pressed && typeof r.pressed === 'object' ? (r.pressed as Record<string, unknown>) : null;
  const resolved = r.resolved && typeof r.resolved === 'object' ? (r.resolved as Record<string, unknown>) : null;
  return {
    id: r.id,
    projectKey: r.projectKey,
    windowKey: windowKeyOf(r.projectKey, hostKey),
    projectName: str(r.projectName) ?? r.projectKey,
    hostKey,
    kind: r.kind === 'answer' || r.kind === 'action' ? r.kind : 'update',
    severity: r.severity === 'warning' || r.severity === 'error' ? r.severity : 'info',
    category: str(r.category),
    key: str(r.key),
    title: str(r.title),
    summary: str(r.summary),
    body: str(r.body),
    hasHtml: r.hasHtml === true,
    htmlPath: str(r.htmlPath),
    actions: Array.isArray(r.actions)
      ? (r.actions as unknown[]).flatMap((a): NoticeAction[] => {
          if (!a || typeof a !== 'object') return [];
          const x = a as Record<string, unknown>;
          return typeof x.id === 'string' && typeof x.label === 'string'
            ? [{ id: x.id, label: x.label, effect: typeof x.effect === 'string' ? x.effect : 'event' }]
            : [];
        })
      : [],
    from: { processId: str(from.processId), name: str(from.name), agent: str(from.agent) },
    createdAt: str(r.createdAt) ?? '',
    updatedAt: str(r.updatedAt) ?? str(r.createdAt) ?? '',
    readAt: str(r.readAt),
    pressed: pressed && typeof pressed.actionId === 'string' ? { actionId: pressed.actionId, at: str(pressed.at) ?? '' } : null,
    resolved: resolved && typeof resolved.reason === 'string' ? { reason: resolved.reason, at: str(resolved.at) ?? '' } : null,
    sessionManagerId,
    // A notice from a daemon before posts carries none of these: an open post that asks nothing.
    state: STATES.has(r.state as PostState) ? (r.state as PostState) : 'open',
    dismissedAt: str(r.dismissedAt),
    thread: str(r.thread),
    question: parseQuestion(r.question),
    answer: parseAnswer(r.answer),
    surface: parseSurface(r.surface),
    replyable: r.replyable === true,
    answerable: r.answerable === true,
    cwd: str(r.cwd),
    repo: objOf(r.repo),
    round: parseRound(r.round)
  };
}

/** A post the user answers: by choosing, writing, or pressing one of its surface's actions. */
export interface PostAnswerInput {
  choices?: string[];
  text?: string;
  actionId?: string;
  values?: Record<string, unknown>;
  /** A Program Question round's answers: `{questionId: {choices, text}}`. */
  answers?: Record<string, { choices: string[]; text: string | null }>;
  /** An edit round's (or offer's) outcome, reported when the editor closes. */
  edit?: { outcome: 'saved' | 'cancelled' | 'conflict' | 'opened' };
}

/** Whether a post is in the queue (not dismissed or withdrawn): what the queue's views show. */
export const inQueue = (p: Post): boolean => p.dismissedAt === null;

/** Whether a post asks the user something: a question, a reply box, or a surface waiting on an answer. */
export const asks = (p: Post): boolean => p.question !== null || p.surface !== null || p.round !== null || p.replyable;

/** The wire's word for a failure the daemon did not understand: a host from before posts. */
const isUnsupported = (e: { message: string; payload?: unknown }): boolean =>
  (objOf(e.payload)?.code ?? objOf(objOf(e.payload)?.payload)?.code) === 'unsupported' || /does not keep notices/.test(e.message);

/** Newest first. */
const newestFirst = (a: Notice, b: Notice) => b.updatedAt.localeCompare(a.updatedAt) || (a.id < b.id ? -1 : 1);

interface Stamped { sessionId?: string; sessionManagerId?: string }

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
    const model = sessionManagerStore.getSessionManager(sm);
    return model ? { host: hostOf(model.connectionKey), sm } : undefined;
  }

  function put(n: Notice) {
    const prior = byHost[n.hostKey] ?? {};
    if (!(n.id in prior) && Object.keys(prior).length >= MAX_NOTICES_PER_HOST) return;
    byHost = { ...byHost, [n.hostKey]: { ...prior, [n.id]: n } };
  }

  function drop(host: string, ids: readonly string[], reason: NoticeGoneReason) {
    const prior = byHost[host];
    if (!prior || !ids.some((id) => id in prior)) return;
    rememberGone(ids.flatMap((id) => (prior[id] ? [prior[id]] : [])), reason);
    const next = { ...prior };
    for (const id of ids) delete next[id];
    byHost = { ...byHost, [host]: next };
  }

  /** Hosts whose daemon keeps posts (`post:list` answered): their `notice:*` broadcasts are not for this window. */
  const postHosts = new Set<string>();
  /** How each session manager's host was listed, once it has been: resolved by `refresh`. */
  const listing = new Map<string, Promise<'posts' | 'notices' | 'none'>>();

  function changed(p: Stamped & { notice?: unknown; post?: unknown }) {
    const s = stampOf(p);
    if (!s) return;
    const n = parsePost(p.post ?? p.notice, s.host, s.sm);
    if (!n) return;
    put(n);
    unforget(n.hostKey, [n.id]);
    syncAttention();
    flushSync();
  }

  // notice:* reaches this window only from a host it listed with notice:list (a daemon before posts): the
  // backend relays a host's notice.* only to a window that subscribed to it, and this one subscribes with
  // post:list wherever posts are kept. Both pairs therefore land here, never for the same host.
  function removed(p: Stamped & { ids?: unknown; reason?: unknown }) {
    const s = stampOf(p);
    if (!s || !Array.isArray(p.ids)) return;
    drop(s.host, p.ids.filter((x): x is string => typeof x === 'string'), goneReasonOf(p.reason));
    syncAttention();
    flushSync();
  }

  async function refresh(sessionManagerId: string, connectionKey?: string | null): Promise<void> {
    const host = hostOf(connectionKey ?? sessionManagerStore.getSessionManager(sessionManagerId)?.connectionKey);
    hostOfManager.set(sessionManagerId, host);
    let done: (how: 'posts' | 'notices' | 'none') => void = () => {};
    listing.set(sessionManagerId, new Promise((resolve) => (done = resolve)));
    let outcome = await tryRequest<{ posts?: unknown[]; notices?: unknown[] }>('post:list', { sessionManagerId });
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
      return;
    }
    const next: Record<string, Notice> = {};
    for (const raw of outcome.value.posts ?? outcome.value.notices ?? []) {
      const n = parsePost(raw, host, sessionManagerId);
      if (n && Object.keys(next).length < MAX_NOTICES_PER_HOST) next[n.id] = n;
    }
    // What left while this window was not listening: gone, for a reason nobody told us.
    rememberGone(Object.values(byHost[host] ?? {}).filter((n) => !(n.id in next)), 'removed');
    unforget(host, Object.keys(next));
    byHost = { ...byHost, [host]: next };
    if (!listedHosts[host]) listedHosts = { ...listedHosts, [host]: true };
    syncAttention();
    flushSync();
    done(how);
  }

  /** Groups notices by the session manager to address each host's daemon through. */
  function byManager(list: readonly Notice[]): Map<string, Notice[]> {
    const out = new Map<string, Notice[]>();
    for (const n of list) {
      const live = sessionManagerStore.getSessionManager(n.sessionManagerId)
        ? n.sessionManagerId
        : sessionManagerStore.managersOn(n.hostKey)[0]?.id ?? n.sessionManagerId;
      out.set(live, [...(out.get(live) ?? []), n]);
    }
    return out;
  }

  const everyPost = (): Post[] => Object.values(byHost).flatMap((h) => Object.values(h)).sort(newestFirst);
  /** The queue: what is posted and not dismissed or withdrawn. */
  const allNotices = (): Notice[] => everyPost().filter(inQueue);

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
      return allNotices().filter((p) => p.answerable);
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
    /** A project's notices (by the window's project key), newest first. */
    forProject(windowKey: string): Notice[] {
      return allNotices().filter((n) => n.windowKey === windowKey);
    },
    /** One notice by its host and id (ids are per host). */
    find(hostKey: string, id: string): Notice | undefined {
      return byHost[hostKey]?.[id];
    },
    /** Whether the host's list has been heard, so a notice absent from it is gone rather than loading. */
    listed(hostKey: string): boolean {
      return listedHosts[hostKey] === true;
    },
    /** The last copy of a notice that left, and why; undefined while it is live or never seen. */
    gone(hostKey: string, id: string): GoneNotice | undefined {
      return goneNotices[goneKey(hostKey, id)];
    },
    unreadCount(windowKey: string): number {
      let count = 0;
      for (const h of Object.values(byHost)) for (const n of Object.values(h)) if (n.windowKey === windowKey && !n.readAt) count++;
      return count;
    },
    /** Marks notices read. Resolves to the first refusal text, or null. */
    async markRead(list: readonly Notice[]): Promise<string | null> {
      const todo = list.filter((n) => !n.readAt);
      if (todo.length === 0) return null;
      // Read at once here; the host's notice.changed confirms it.
      const now = new Date().toISOString();
      for (const n of todo) put({ ...n, readAt: now });
      syncAttention();
      let refused: string | null = null;
      for (const [sessionManagerId, group] of byManager(todo)) {
        const outcome = await tryRequest(postHosts.has(group[0].hostKey) ? 'post:read' : 'notice:read', { sessionManagerId, ids: group.map((n) => n.id) });
        if (!outcome.ok) refused ??= outcome.error.message;
      }
      return refused;
    },
    /** Dismisses notices: gone from the host. */
    async dismiss(list: readonly Notice[]): Promise<string | null> {
      let refused: string | null = null;
      for (const [sessionManagerId, group] of byManager(list)) {
        const outcome = await tryRequest(postHosts.has(group[0].hostKey) ? 'post:dismiss' : 'notice:dismiss', { sessionManagerId, ids: group.map((n) => n.id) });
        if (!outcome.ok) {
          refused ??= outcome.error.message;
          continue;
        }
        // What only informed is gone; what asked is closed and kept as the record (the host's post:changed confirms it).
        const now = new Date().toISOString();
        for (const n of group.filter(asks)) put({ ...n, dismissedAt: now, state: n.state === 'open' ? 'dismissed' : n.state });
        drop(group[0].hostKey, group.filter((n) => !asks(n)).map((n) => n.id), 'dismissed');
      }
      syncAttention();
      flushSync();
      return refused;
    },
    /** The user pressed one of a notice's actions: recorded on the host and reported to the poster. */
    async press(n: Notice, actionId: string): Promise<string | null> {
      const [sessionManagerId] = [...byManager([n]).keys()];
      const outcome = await tryRequest(postHosts.has(n.hostKey) ? 'post:action' : 'notice:action', { sessionManagerId, id: n.id, actionId });
      return outcome.ok ? null : outcome.error.message;
    },
    /**
     * The user answers a post in place: options chosen and/or text written (a question, a reply box), or one of its
     * surface's actions with the values sent. The daemon delivers it to the poster (the event `surface_ask` reads,
     * or its mailbox) and records it; the host's post:changed brings the answered post. Resolves to a refusal, or null.
     */
    async answer(n: Post, input: PostAnswerInput): Promise<string | null> {
      const [sessionManagerId] = [...byManager([n]).keys()];
      const outcome = await tryRequest<{ post?: unknown; notice?: unknown }>(postHosts.has(n.hostKey) ? 'post:answer' : 'notice:answer', {
        sessionManagerId, id: n.id,
        ...(input.choices?.length ? { choices: input.choices } : {}),
        ...(input.text?.trim() ? { text: input.text.trim() } : {}),
        ...(input.actionId ? { actionId: input.actionId } : {}),
        ...(input.values ? { values: input.values } : {}),
        ...(input.answers ? { answers: input.answers } : {}),
        ...(input.edit ? { edit: input.edit } : {})
      });
      if (!outcome.ok) return outcome.error.message;
      const answered = parsePost(outcome.value.post ?? outcome.value.notice, n.hostKey, n.sessionManagerId);
      if (answered) {
        put(answered);
        syncAttention();
        flushSync();
      }
      return null;
    },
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
    /** The full notice, with its HTML page. */
    async get(n: Notice): Promise<{ html: string | null } | null> {
      const [sessionManagerId] = [...byManager([n]).keys()];
      const outcome = await tryRequest<{ notice?: { html?: unknown } }>(postHosts.has(n.hostKey) ? 'post:get' : 'notice:get', { sessionManagerId, id: n.id });
      return outcome.ok ? { html: str(outcome.value.notice?.html) } : null;
    },
    /** The whole post — a closed one's surface data included — or null. */
    async full(n: Post): Promise<Post | null> {
      const [sessionManagerId] = [...byManager([n]).keys()];
      const outcome = await tryRequest<{ post?: unknown; notice?: unknown }>(postHosts.has(n.hostKey) ? 'post:get' : 'notice:get', { sessionManagerId, id: n.id });
      return outcome.ok ? parsePost(outcome.value.post ?? outcome.value.notice, n.hostKey, n.sessionManagerId) : null;
    },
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
        on<{ sessionManagerId?: string; connectionKey?: string | null }>('sm:connected', (p) => {
          if (p.sessionManagerId) void refresh(p.sessionManagerId, p.connectionKey);
        }),
        onSessionManagerGone((id) => hostOfManager.delete(id))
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
      for (const [id, desktopId] of lit) attentionStore.clear(desktopId, `notice:${id}`);
      lit.clear();
      panel = null;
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
  const sessionManagerId = sessionManagerStore.managersOn(link.hostKey)[0]?.id;
  if (!sessionManagerId) return 'Its host is not connected.';
  const outcome = await tryRequest('post:answer', { sessionManagerId, id: link.postId, ...(input.edit ? { edit: input.edit } : {}) });
  return outcome.ok ? null : outcome.error.message;
});

/** The store's name in the queue's views (one store: the notices are its posts). */
export const notices = posts;
