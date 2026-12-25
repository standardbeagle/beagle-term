/**
 * A post as the daemon sends it (`post.*`; spec §6.5), made safe to hold: the types and the parser, with no store.
 * `posts.svelte.ts` is the window's store over these; the mobile client (`src/mobile`) reads the same records
 * without the desktop state that store reaches, so the record's shape has one owner, here.
 */
import { windowKeyOf } from '$lib/utils/rail-projects';
import { parseRound, type PostRound } from '$lib/utils/post-round';
import { withLocalTimes } from '$lib/utils/time-link';
import { parsePageRef, type PageRef } from './pages';

/** The kind of client the user settled a post on, as the daemon recorded it (`ClientKinds`). */
export type ClientKind = 'desktop' | 'web';
export const clientKindOf = (v: unknown): ClientKind | null => (v === 'desktop' || v === 'web' ? v : null);
/** "on the desktop" / "on the web client": where a settled post was settled. */
export const whereSettled = (on: ClientKind | null | undefined): string | null =>
  on === 'desktop' ? 'on the desktop' : on === 'web' ? 'on the web client' : null;

export type NoticeKind = 'update' | 'answer' | 'action';
export type NoticeSeverity = 'info' | 'warning' | 'error';

export interface NoticeAction {
  id: string;
  label: string;
  /** `event`, `open-panel:<id>`, `open-file:<path>[:<line>]`, `open-terminal:<process id>` or `command:<line>`. */
  effect: string;
}

export interface PostOption {
  id: string;
  label: string;
  detail: string | null;
  /** A static HTML mockup drawn inside the option's card (sanitized and framed by OptionPreview), when the poster sent one. */
  preview?: string;
  /** The same, as markdown (code, a sample). */
  previewMarkdown?: string;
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
  /** The terminal that asked ended for good before it heard this answer: the daemon kept it here. */
  neverHeard?: true;
}

/** A terminal a post or a surface says it is about, by its daemon process id and its name when it was posted. */
export interface AboutTerminal { processId: string; name: string }

export function parseAboutTerminal(v: unknown): AboutTerminal | null {
  const t = v && typeof v === 'object' ? (v as Record<string, unknown>) : {};
  return typeof t.processId === 'string' && t.processId ? { processId: t.processId, name: typeof t.name === 'string' && t.name ? t.name : 'the terminal' } : null;
}

/** The surface a post was opened for (it asked by being waited on): what it showed, and its actions. */
export interface PostSurface {
  id: string;
  kind: string;
  placement: string;
  /** Absent in a list for a closed post (`post:get` fetches it). */
  data: Record<string, unknown> | null;
  hasPage: boolean;
  /** Its page, to fetch (`pages.ts`). */
  page: PageRef | null;
  actions: Array<{ id: string; label: string; style: string | null; effect: { type: string; target: string | null; command: string | null } }>;
}

/** `open` until it is answered, dismissed by the user, or withdrawn by its poster. */
export type PostState = 'open' | 'answered' | 'dismissed' | 'withdrawn';

/** What a post asks of the user (daemon `Post.Demand`); null: from its kind. */
export type PostDemand = 'ambient' | 'outcome' | 'decide' | 'blocked';

/** `new`: not seen yet. `seen`: read, and still waiting. `none`: it asks nothing, or no longer does. */
export type PostWait = 'new' | 'seen' | 'none';
const WAITS = new Set<PostWait>(['new', 'seen', 'none']);

/** For a daemon from before it said `waits`: the same rule, from the facts it did send. */
function waitOfOldDaemon(r: Record<string, unknown>): PostWait {
  if (r.answerable !== true || typeof r.dismissedAt === 'string') return 'none';
  return typeof r.readAt === 'string' ? 'seen' : 'new';
}

/**
 * This client's own act, shown before the daemon confirms it: opened, or with `clear` taken off the user's lists. Read, it still
 * waits; it only stops being new, and one that asks something stays listed (the daemon's `PostStore.Cleared`).
 */
export const asRead = <P extends Post>(p: P, at: string, clear = false): P =>
  ({
    ...p, readAt: p.readAt ?? at, cleared: p.cleared || clear || !needsUser(p), waits: p.waits === 'new' ? 'seen' : p.waits,
    ...(clear ? { needsYou: false } : {})
  });

export interface Post {
  id: string;
  /** `host`: about the machine as a whole (its server, its disk), filed in the host's own queue. */
  scope: 'project' | 'host';
  /** What it asks of the user, which places it: see {@link postSection}. Null: from {@link Post.kind}. */
  demand: PostDemand | null;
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
  /** Its page, to fetch (`pages.ts`); null from a host that sends it whole. */
  page: PageRef | null;
  /** Where the host wrote the HTML page, for the viewer. */
  htmlPath: string | null;
  actions: NoticeAction[];
  from: { processId: string | null; name: string | null; agent: string | null };
  /** The terminal it is about, when its poster named one: "Go to terminal" goes there. */
  terminal?: AboutTerminal | null;
  createdAt: string;
  updatedAt: string;
  /** When what it says now was posted: one posted again under its key keeps `createdAt`. Drafts belong to it. */
  postedAt: string;
  readAt: string | null;
  /**
   * Off the user's lists, the daemon's word (`PostStore.Cleared`): what only informs once it was read; what asks for an answer or
   * an act not by being opened, only by the user's "Mark read" or "Clear". A daemon from before it said so: read.
   */
  cleared: boolean;
  /** Counted and listed as "Needs you", the daemon's word (`PostStore.NeedsYou`); absent from a daemon from before it said so. Read {@link needsYou}. */
  needsYou?: boolean;
  /** `said`: what came of the press, in the daemon's words, where it asked the question itself. */
  pressed: { actionId: string; at: string; said?: string } | null;
  /**
   * What it asked for no longer applies, and why — the daemon's verdict (`InboxRule`): `pressed` (an action
   * was pressed), `answered` (the user typed into, or answered, its terminal after it was posted),
   * `poster-gone` (its terminal ended and its buttons went only to it). A resolved notice is also read.
   */
  /** `on`: the client the user settled it on (`desktop`, `web`); absent when the daemon settled it. */
  resolved: { reason: string; at: string; on?: ClientKind } | null;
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
  /**
   * How it waits on the user, the daemon's word (`PostStore.Waits`): what its terminal is marked with. `seen` was read and
   * still waits: it stays marked, with nothing moving, until it is answered, dismissed or withdrawn.
   */
  waits: PostWait;
  /** Set by the page, never on the wire: the user's answer waits on their own computer for this post's host (`given-list.svelte.ts`). */
  answerWaits?: boolean;
  /** Its agent has ended and can be resumed: an answer is kept for the process that resumes it. */
  awaitsResume: boolean;
  cwd: string | null;
  /** The repository its terminal was in when it asked (a surface's question), as the daemon resolved it. */
  repo: Record<string, unknown> | null;
  /** A Program Question / Edit round (the open protocols): its questions or file, claimed app, expiry, state. */
  round: PostRound | null;
}

/** A notice is a post: the name the queue's views have always used. */
export type Notice = Post;

export const str = (v: unknown) => (typeof v === 'string' ? v : null);
export const objOf = (v: unknown): Record<string, unknown> | null =>
  v && typeof v === 'object' && !Array.isArray(v) ? (v as Record<string, unknown>) : null;
const strings = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : []);
const STATES = new Set<PostState>(['open', 'answered', 'dismissed', 'withdrawn']);

function parseQuestion(v: unknown): PostQuestion | null {
  const q = objOf(v);
  if (!q) return null;
  const options = Array.isArray(q.options)
    ? (q.options as unknown[]).flatMap((o): PostOption[] => {
        const x = objOf(o);
        if (!x || typeof x.id !== 'string' || typeof x.label !== 'string') return [];
        const preview = str(x.preview);
        const previewMarkdown = str(x.previewMarkdown);
        return [{
          id: x.id, label: x.label, detail: str(x.detail),
          ...(preview ? { preview } : {}), ...(previewMarkdown ? { previewMarkdown } : {})
        }];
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
    label: str(a.label),
    ...(a.neverHeard === true ? { neverHeard: true as const } : {})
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
    page: parsePageRef(s.page),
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
    scope: r.scope === 'host' ? 'host' : 'project',
    demand: r.demand === 'ambient' || r.demand === 'outcome' || r.demand === 'decide' || r.demand === 'blocked' ? r.demand : null,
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
    page: parsePageRef(r.page),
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
    terminal: parseAboutTerminal(r.terminal),
    createdAt: str(r.createdAt) ?? '',
    updatedAt: str(r.updatedAt) ?? str(r.createdAt) ?? '',
    postedAt: str(r.postedAt) ?? str(r.createdAt) ?? '',
    readAt: str(r.readAt),
    cleared: typeof r.cleared === 'boolean' ? r.cleared : typeof r.readAt === 'string',
    ...(typeof r.needsYou === 'boolean' ? { needsYou: r.needsYou } : {}),
    pressed: pressed && typeof pressed.actionId === 'string' ? { actionId: pressed.actionId, at: str(pressed.at) ?? '', ...(str(pressed.said) ? { said: str(pressed.said)! } : {}) } : null,
    resolved: resolved && typeof resolved.reason === 'string'
      ? { reason: resolved.reason, at: str(resolved.at) ?? '', ...(clientKindOf(resolved.on) ? { on: clientKindOf(resolved.on)! } : {}) }
      : null,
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
    waits: WAITS.has(r.waits as PostWait) ? (r.waits as PostWait) : waitOfOldDaemon(r),
    awaitsResume: r.awaitsResume === true,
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
  /** A piece of an answer still being sent (an interview's upload): it does not complete it. */
  partial?: boolean;
  /** A Program Question round's answers: `{questionId: {choices, text}}`. */
  answers?: Record<string, { choices: string[]; text: string | null }>;
  /** An edit round's (or offer's) outcome, reported when the editor closes. */
  edit?: { outcome: 'saved' | 'cancelled' | 'conflict' | 'opened' };
}

/** The one line a notice is known by: its title, else its summary, else the start of its body. */
export function noticeHeadline(n: Notice): string {
  if (n.title) return n.title;
  if (n.summary) return n.summary;
  const text = withLocalTimes(n.body ?? '').replace(/\s+/g, ' ').trim();
  if (text) return text.length > 80 ? `${text.slice(0, 79)}…` : text;
  return n.hasHtml ? 'Page' : 'Notice';
}

/** Whether a post is in the queue (not dismissed or withdrawn): what the queue's views show. */
export const inQueue = (p: Post): boolean => p.dismissedAt === null;

/**
 * Whether a post still needs the user, read or not: a question or call to act that nobody has answered, pressed,
 * dismissed or withdrawn. Every fact in it is the daemon's (`answerable`, `resolved`, `pressed`, `state`).
 */
export const needsUser = (p: Post): boolean =>
  inQueue(p) && p.state === 'open' && p.resolved === null && !p.answerWaits && (p.answerable || (postSection(p) === 'needs' && p.pressed === null));

/**
 * Whether a post is one of the user's "Needs you" — the ONE rule behind that list and its count, in the window and on the phone.
 * The daemon says it; for one from before it did, the same rule from the facts it sent.
 */
export const needsYou = (p: Post): boolean =>
  !p.answerWaits && (p.needsYou ?? (needsUser(p) && !p.cleared && !((p.demand === 'outcome' || p.demand === 'ambient') && !p.question && !p.surface && !p.round)));

/** What a post's terminal says it waits for while its agent waits for the answer (`waitsForAnswerTo`): the post, by its daemon's name for it. */
export const waitedForAs = (p: Post): string => p.title ?? p.surface?.id ?? p.summary ?? 'a notice';

/**
 * Whether a post is on the default lists of notices — the rail's, the column's walk, the phone's: unread, or read and
 * still needing the user. Reading one takes it off them and deletes nothing: the rest are "Earlier".
 */
export const isCurrent = (p: Post): boolean => inQueue(p) && (p.readAt === null || needsUser(p));

/** Whether a post asks the user something: a question, a reply box, or a surface waiting on an answer. */
export const asks = (p: Post): boolean => p.question !== null || p.surface !== null || p.round !== null || p.replyable;

/**
 * Where the Inbox lists an unread post, from what it asks of the user: `ambient` nowhere (its queue and the
 * history only), `outcome` To review, `decide` / `blocked` Needs you. With no demand, its kind decides, as before:
 * `action` is Needs you, anything else To review.
 */
export function postSection(p: { kind: NoticeKind; demand: PostDemand | null }): 'needs' | 'review' | null {
  switch (p.demand) {
    case 'ambient': return null;
    case 'outcome': return 'review';
    case 'decide':
    case 'blocked': return 'needs';
    default: return p.kind === 'action' ? 'needs' : 'review';
  }
}
