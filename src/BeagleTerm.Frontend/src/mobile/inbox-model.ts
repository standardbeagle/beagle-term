/**
 * The phone's inbox, as a pure projection (DESIGN.md "Mobile UI › Inbox"). The store
 * (`mobile-inbox.svelte.ts`) holds what the host pushed and hands it here; this decides the rows.
 *
 * Sources, all things the observe scope may read: the posts (every notice and every question an agent
 * asked), each terminal's activity as the daemon classifies it (`process:activity`, including the turn
 * outcome it keeps for an agent that finished while nobody was looking), the redacted prompt lines of a
 * terminal that waits (`process:preview`), and whether the computer can be reached at all.
 *
 * Sections, in the desktop Inbox's order (`buildInbox`): Needs you, To review, Done, Working, Idle; and the hosts
 * that cannot be reached. The desktop's `buildInbox` itself is not reused: it projects the window's
 * desktops (rail nodes), and the phone must never load desktop state — restoring it attaches every PTY.
 *
 * One fact, one row, as on the desktop:
 *  - a question an agent asked by posting (a surface it waits on, a notice with options) is that agent's
 *    row; the terminal's own `needs-input` beside it (the daemon reads a program waiting on its own surface
 *    as waiting) is not listed again;
 *  - a turn that ended and a terminal that idles are one thing: the outcome is listed, the idle is not.
 */
import { readAttention, shownState, shownWhy, type AskAttention } from '$lib/utils/ask-attention';
import { PROOF_NOTICE } from '$lib/utils/proof';
import { promptIdOf } from './console-prompt';
import { asks, asksUser, errandWaits, isCurrent, needsYou, onlyInforms, postSection, snoozedOf, waitedForAs, type Post } from '$lib/stores/post-model';
import { unreadOf } from '$lib/utils/unread-messages';
import type { Quiet } from '$lib/utils/activity-state';
import { noStatusWord, readWhy, type ActivityWhy } from '$lib/utils/activity-why';
import { withLocalTimes } from '$lib/utils/time-link';
import { waitsForAnswerTo } from '$lib/utils/ask-text';

export type DaemonState = 'needs-input' | 'working' | 'idle' | 'unknown';

/** The computer itself: rows that name no remote host are this computer's. */
export const LOCAL_HOST = 'local';

/** Which host a row came from, and the id a request about it is routed by. */
export interface RowHost {
  /** The host's connection key (`local` for this computer, else a WSL distro or `user@host:22`). */
  key: string;
  /** The route id a request names to reach that host's daemon (`host:<key>`); null for this computer. */
  via: string | null;
}

export const THIS_COMPUTER: RowHost = { key: LOCAL_HOST, via: null };

/**
 * Whether an id is a remote host's route (`RemoteHostWatch.RoutePrefix`). The desktop window's own backend, which serves this
 * page in development, stamps this computer's frames `host:local` (`HostLinks`); the web host sends them with no route.
 */
export const isRemoteRoute = (id: unknown): id is string =>
  typeof id === 'string' && id.startsWith('host:') && id !== `host:${LOCAL_HOST}`;

/** What the daemon last said about one terminal. */
export interface TerminalActivity {
  processId: string;
  sessionManagerId: string | null;
  /** The host it runs on (W3-contract.md §3.3): its key for `hostLabelOf`, and the route a preview is asked by. */
  hostKey: string;
  via: string | null;
  state: DaemonState;
  /** Working, but only on background work the agent started (its turn is over). */
  background: boolean;
  /** The screen line that justified the state (the question being asked). */
  evidence: string | null;
  /** The daemon's one line on it (`ActivityWhy.cs`); absent from an older daemon. */
  why?: ActivityWhy;
  /** What the user put away of its asks (`ask-attention.ts`): `state` and `why` already say so. */
  attention?: AskAttention;
  /** It does wait for the user, who put that away: `state` says idle, and `stateSince` is when the wait began. */
  waitPutAway?: boolean;
  /** The window title the program set: for Claude Code, what the session is about. */
  title: string | null;
  /** The agent CLI the daemon found running in it (`claude`, `codex`, …). */
  agent: string | null;
  /** Epoch ms of the last output, as of the frame that said it (frames are sent on change): never a stall measure. */
  lastOutputAt: number | null;
  /**
   * Gone quiet while working, as the daemon decided it (`ActivityQuiet.cs`): its last sign of life and what it checked.
   * The phone's "No output for a while" is this, never a timer over `lastOutputAt`.
   */
  quiet?: Quiet | null;
  /** Its last turn ended and nobody has read it (the daemon keeps it). */
  outcome: { at: number; said: string | null; kind: 'finished' | 'asked' } | null;
  /** When this state began (epoch ms): `stateSince` when the daemon knows it, else when this page first saw it. */
  since: number;
  /** When the daemon says this state began; null when it does not know, or is too old to say. */
  stateSince?: number | null;
  /** The project it was started in, as its host's daemon names it (`process:listActivity`); null when none or not said. */
  project: { key: string; name: string; branch?: string | null } | null;
  /** Where a terminal in no project works, as its daemon labels the folder (`~/notes`, `scratch/notes`); listing only. */
  folder?: string | null;
  /** Its tmux pane (`%3`), when it is one; listing only. */
  pane?: string | null;
  /** Epoch ms it started, when the listing said. */
  startedAt?: number | null;
  /** The program the daemon says runs in it (`node`, `bash`), when said: what a card is called when nothing else names it. */
  program?: string | null;
  /**
   * What the daemon calls it (`TerminalNaming`, docs/design/terminal-names.md) and where that name came from: the card's
   * headline, the same name the window's Inbox, dock and pane header show. Null from a daemon too old to say.
   */
  name?: string | null;
  nameSource?: string | null;
  /** The command line it runs: detail, never the headline. */
  commandLine?: string | null;
  /** Epoch ms its current turn began: "on task 12m". */
  turnStartedAt?: number | null;
  /** The program's own one-line status. */
  status?: string | null;
  /** A service's terminal: the Background line lists it (`MobileServices.svelte`). Absent for any other, and from an older daemon. */
  service?: boolean;
  /** Messages its agent has not read, as its daemon counts them; 0 from a daemon too old to push the count. */
  unread?: number;
}

export interface InboxHost {
  /** The routing id the page addresses the host by (a session manager id; null = the backend's default). */
  sessionManagerId: string | null;
  /** The host's connection key (`local`, a WSL distro, `user@host:22`); null for the link to the computer itself. */
  hostKey: string | null;
  /** The label the backend reported with it, for `hostLabelOf`; never printed as is. */
  label: string | null;
  reachable: boolean;
  /** Why not, in a sentence. */
  reason: string | null;
}

/**
 * `notice` is a message that asks the user nothing — a status update, a direct answer, something to be done. It is on
 * its project's sheet (Messages), read or not; the inbox lists one only under To review ({@link postIsToReview}).
 * `snoozed` is what the user put off, wherever it was listed.
 */
export type InboxSection = 'needs' | 'done' | 'working' | 'no-status' | 'idle' | 'notice' | 'snoozed';

/** The session server's consent questions (`UserConsent`): `beagle-consent-<n>` surfaces it posts on a held terminal. */
export const CONSENT_PREFIX = 'beagle-consent-';

/**
 * A consent card (DESIGN.md "Approvals"): the session server asks whether another client may act on a terminal the
 * window holds. From the phone it is answered only with Face ID / a fingerprint (`approvals.ts`), and only on this
 * computer; a remote host's card says to answer it there.
 */
export interface ConsentCard {
  id: string;
  ownerProcessId: string;
  title: string | null;
  /** Who asks and for what, as the session server wrote it. */
  markdown: string | null;
  hostKey: string;
  /** The route id of the host it is on; null for this computer. */
  via: string | null;
  /** When this page first saw it (epoch ms). */
  since: number;
}

/** A `surface:changed` / `surface:list` surface, when it is an open consent question; else null. */
export function parseConsent(raw: unknown, now: number, host: RowHost = THIS_COMPUTER, prev?: ConsentCard): ConsentCard | null {
  if (!raw || typeof raw !== 'object') return null;
  const s = raw as Record<string, unknown>;
  if (typeof s.id !== 'string' || !s.id.startsWith(CONSENT_PREFIX) || !/^\d+$/.test(s.id.slice(CONSENT_PREFIX.length))) return null;
  if (s.carrier !== 'daemon' || typeof s.ownerProcessId !== 'string' || !s.ownerProcessId || s.state === 'closed') return null;
  const data = s.data && typeof s.data === 'object' ? (s.data as Record<string, unknown>) : {};
  return {
    id: s.id,
    ownerProcessId: s.ownerProcessId,
    title: typeof s.title === 'string' && s.title ? s.title : null,
    markdown: typeof data.markdown === 'string' && data.markdown ? data.markdown : null,
    hostKey: host.key,
    via: host.via,
    since: prev?.since ?? now
  };
}

/** The key a consent card is held under (one per terminal and id: two daemons may both have `beagle-consent-1`). */
export const consentKey = (c: { ownerProcessId: string; id: string }): string => `consent:${c.ownerProcessId}/${c.id}`;

export type InboxRow =
  | { kind: 'post'; key: string; section: InboxSection; at: number; post: Post }
  | { kind: 'terminal'; key: string; section: InboxSection; at: number; activity: TerminalActivity; stalled: boolean }
  | { kind: 'outcome'; key: string; section: InboxSection; at: number; activity: TerminalActivity }
  | { kind: 'consent'; key: string; section: 'needs'; at: number; consent: ConsentCard };

export interface MobileInbox {
  needs: InboxRow[];
  /** Messages that ask nothing and that the user should still see here ({@link postIsToReview}). */
  review: InboxRow[];
  done: InboxRow[];
  working: InboxRow[];
  /** Agents whose state the daemon does not know. */
  noStatus: InboxRow[];
  idle: InboxRow[];
  /** What the user put off, the one that comes back first on top. */
  snoozed: InboxRow[];
  /** Hosts the page cannot reach: their rows above are what was last heard. */
  unreachable: InboxHost[];
}

export interface InboxInput {
  posts: readonly Post[];
  activity: readonly TerminalActivity[];
  hosts: readonly InboxHost[];
  now: number;
  /** Open consent questions (always Needs you). */
  consents?: readonly ConsentCard[];
}

/** How far back Done reaches: a phone glance is "what finished today", not the archive. */
export const DONE_WINDOW_MS = 24 * 60 * 60 * 1000;
/** At most this many Done rows (newest first); the desktop's archive keeps the rest. */
export const DONE_LIMIT = 30;

const time = (iso: string | null | undefined): number => {
  const t = iso ? Date.parse(iso) : NaN;
  return Number.isFinite(t) ? t : 0;
};

/** A question or surface of an agent that still takes an answer, whether the user has looked at it or not. */
export function questionWaits(p: Post): boolean {
  return asks(p) && p.answerable && p.dismissedAt === null && p.state === 'open' && !p.resolved;
}

/**
 * A PowerShell console command blocked on a prompt that is still open: its host notice is the prompt, answered in the
 * row (ConsolePromptCard).
 */
function promptWaits(p: Post): boolean {
  return promptIdOf(p) !== null && p.dismissedAt === null && p.state === 'open' && !p.resolved;
}

/**
 * A post that is waiting on the user now, by the one rule the window's Inbox lists and counts by. Opening one anywhere takes it
 * off nowhere; put away on one device it leaves them all, stays answerable in its project's messages ({@link postIsNotice}), and
 * its terminal stays marked until it is dealt with (`waits`).
 */
export const postNeedsYou = needsYou;

/**
 * A post the user has dealt with: a question answered, or a call to act that was pressed or resolved — and not yet
 * cleared. A dismissed post has left the queue (`post:dismiss`, from this phone or the desktop window), answered or
 * not: it is the archive's, not Done's. (Only the user's dismiss closes an answered post; its poster closing the
 * surface withdraws only what is still open.)
 */
export function postIsDone(p: Post): boolean {
  if (p.dismissedAt !== null) return false;
  if (p.state === 'answered' || p.answer) return true;
  return p.kind === 'action' && (p.pressed !== null || p.resolved !== null);
}

/**
 * A post in its project's queue that is neither waiting on the user nor done: what the desktop's project queue
 * (`notices.forProject`) lists: what only informs, and a question that was cleared and still takes an answer.
 * Read or unread is the daemon's `readAt`, nothing here.
 */
export function postIsNotice(p: Post): boolean {
  return p.dismissedAt === null && !postNeedsYou(p) && !postIsDone(p) && (!asks(p) || questionWaits(p));
}

/** The project key of a message that belongs to no project: it is in its host's own queue (`Post.HostProjectKey`). */
const HOST_QUEUE = 'host:';

/**
 * A message the inbox lists under To review until it is put away: one that wants something done and asks nothing, and, of a
 * host's own queue, what only informs too, because no project's sheet on the phone shows that queue. The window lists every
 * project's unread news there as well; here that stays on its project's sheet. The proof of finished work is listed until the user
 * answered it, read or not: with its agent gone its project can have no terminal, and then the phone has no sheet of it.
 */
export function postIsToReview(p: Post): boolean {
  if (!postIsNotice(p)) return false;
  // News that was read counts as cleared; this waits for the user's yes or no all the same.
  if (p.category === PROOF_NOTICE) return !p.resolved && !p.snoozedUntil;
  if (p.cleared || p.answerWaits) return false;
  const section = postSection(p);
  return section === 'needs' || (section === 'review' && p.projectKey === HOST_QUEUE);
}

/**
 * One project's messages on one host (the project sheet's Messages): what needs the user first, then the project's
 * notices newest first, then what is done. `inbox` is the built inbox (its rows are reused, so a row that needs the
 * user keeps its answer controls); `posts` is every post the page holds, for the notices the inbox does not list.
 */
export function projectMessageRows(inbox: Pick<MobileInbox, 'needs' | 'done'>, posts: readonly Post[], projectKey: string, hostKey: string): InboxRow[] {
  const mine = (r: InboxRow): boolean => {
    if (r.kind === 'post') return r.post.projectKey === projectKey && r.post.hostKey === hostKey;
    if (r.kind === 'consent') return false;
    return r.activity.project?.key === projectKey && r.activity.hostKey === hostKey;
  };
  const notices: InboxRow[] = posts
    .filter((p) => p.projectKey === projectKey && p.hostKey === hostKey && postIsNotice(p))
    .map((p) => ({ kind: 'post' as const, key: `post:${p.id}`, section: 'notice' as const, at: time(p.updatedAt), post: p }))
    .sort((x, y) => y.at - x.at || (x.key < y.key ? -1 : 1));
  return [...inbox.needs.filter(mine), ...notices, ...inbox.done.filter(mine)];
}

/**
 * A project's message rows as its sheet lists them: `current` — what needs the user, what is unread, an agent's ended
 * turn — and `earlier`, the posts already read (the window's rule, `isCurrent`). `held` are the rows on screen when they
 * were read: they stay until the user leaves the list, so none goes from under them.
 */
export function splitMessageRows(rows: readonly InboxRow[], held: ReadonlySet<string>): { current: InboxRow[]; earlier: InboxRow[] } {
  const current: InboxRow[] = [];
  const earlier: InboxRow[] = [];
  for (const r of rows) (r.kind !== 'post' || r.section === 'needs' || isCurrent(r.post) || held.has(r.key) ? current : earlier).push(r);
  return { current, earlier };
}

/** The unread notices among a project's message rows: what looking at its Messages reads (`post:read`). */
export function unreadNotices(rows: readonly InboxRow[]): Post[] {
  return rows.flatMap((r) => (r.kind === 'post' && r.section === 'notice' && r.post.readAt === null ? [r.post] : []));
}

/** When a post entered the section it is in. */
const postAt = (p: Post, section: InboxSection): number =>
  section === 'done' ? time(p.answer?.at) || time(p.resolved?.at) || time(p.pressed?.at) || time(p.updatedAt) : time(p.createdAt);

export function buildMobileInbox(input: InboxInput): MobileInbox {
  const { now } = input;
  const needs: InboxRow[] = [];
  const review: InboxRow[] = [];
  const done: InboxRow[] = [];
  const working: InboxRow[] = [];
  const noStatus: InboxRow[] = [];
  const idle: InboxRow[] = [];

  // Terminals the session server asks about here: the card stands for the terminal's wait.
  const held = new Set<string>();
  // Terminals with a question listed: a turn that ended on a question too asked the same thing twice.
  const asking = new Set<string>();
  // Every question still open, put away or not: its terminal's wait for the answer is the same ask. What the terminal asks
  // besides keeps its own row, and so does the wait of an agent whose post asks nothing: that post does not say it.
  const open = input.posts.filter((p) => p.waits !== 'none' && p.dismissedAt === null && !p.errand && (postNeedsYou(p) || asksUser(p) || p.answerWaits));
  for (const c of input.consents ?? []) {
    needs.push({ kind: 'consent', key: consentKey(c), section: 'needs', at: c.since, consent: c });
    held.add(c.ownerProcessId);
  }
  for (const p of input.posts) {
    // Put off, its terminal's question is put off with it (the daemon's `NeedsYou.Decide`).
    if (p.snoozedUntil && p.from.processId && !p.errand && asksUser(p)) asking.add(p.from.processId);
    if (postNeedsYou(p)) {
      // An errand is no question of its terminal's.
      if (p.from.processId && !p.errand) asking.add(p.from.processId);
      needs.push({ kind: 'post', key: `post:${p.id}`, section: 'needs', at: postAt(p, 'needs'), post: p });
    } else if (postIsDone(p)) {
      const at = postAt(p, 'done');
      if (now - at <= DONE_WINDOW_MS) done.push({ kind: 'post', key: `post:${p.id}`, section: 'done', at, post: p });
    } else if (postIsToReview(p)) {
      review.push({ kind: 'post', key: `post:${p.id}`, section: 'notice', at: postAt(p, 'notice'), post: p });
    }
  }

  for (const a of input.activity) {
    if (inBackground(a)) continue;
    const key = `term:${a.processId}`;
    if (a.state === 'needs-input') {
      if (!held.has(a.processId) && !open.some((p) => isWaitFor(p, a))) needs.push({ kind: 'terminal', key, section: 'needs', at: a.since, activity: a, stalled: false });
    } else if (a.outcome && a.state !== 'working' && !(a.outcome.kind === 'asked' && a.attention?.ignored)) {
      // An agent that ended its turn on a question is asking, though its prompt is idle; a finished one is news.
      if (a.outcome.kind === 'asked') {
        if (!asking.has(a.processId) && !held.has(a.processId)) needs.push({ kind: 'outcome', key, section: 'needs', at: a.outcome.at, activity: a });
      } else if (a.outcome.kind === 'finished' && now - a.outcome.at <= DONE_WINDOW_MS) {
        done.push({ kind: 'outcome', key, section: 'done', at: a.outcome.at, activity: a });
      }
    } else if (a.state === 'working') {
      const stalled = isQuiet(a);
      working.push({ kind: 'terminal', key, section: 'working', at: a.since, activity: a, stalled });
    } else if (a.state === 'idle' && a.agent) {
      // An idle agent is waiting for its next prompt; an idle shell is just a shell, and not listed.
      idle.push({ kind: 'terminal', key, section: 'idle', at: a.since, activity: a, stalled: false });
    } else if (noStatusWord(a.agent, a.state, a.why)) {
      noStatus.push({ kind: 'terminal', key, section: 'no-status', at: a.since, activity: a, stalled: false });
    }
  }

  // Needs you: longest waiting first. To review: newest first. Done: newest first, bounded. Working and Idle: longest first.
  needs.sort((x, y) => x.at - y.at || (x.key < y.key ? -1 : 1));
  review.sort((x, y) => y.at - x.at || (x.key < y.key ? -1 : 1));
  done.sort((x, y) => y.at - x.at || (x.key < y.key ? -1 : 1));
  working.sort((x, y) => x.at - y.at || (x.key < y.key ? -1 : 1));
  noStatus.sort((x, y) => x.at - y.at || (x.key < y.key ? -1 : 1));
  idle.sort((x, y) => x.at - y.at || (x.key < y.key ? -1 : 1));

  return {
    needs,
    review,
    done: done.slice(0, DONE_LIMIT),
    working,
    noStatus,
    idle,
    snoozed: snoozedOf(input.posts).map((p) => ({ kind: 'post', key: `post:${p.id}`, section: 'snoozed', at: time(p.updatedAt), post: p })),
    unreachable: input.hosts.filter((h) => !h.reachable)
  };
}

/**
 * Whether a row can be cleared from the phone, and how it is cleared on the host (so it is gone from every window
 * and after a reload, never hidden here only): a post is dismissed (`post:dismiss`), a question that still waits is only
 * read ({@link clearsByReading}), an agent's ended turn is read (`process:settle-outcome`), a waiting terminal's ask is
 * cleared (`process:set-attention`; the terminal is not touched). A consent card is not the user's to clear: its caller
 * waits for Allow or Deny. A waiting question already cleared has nothing left to clear.
 */
export function dismissible(row: InboxRow): boolean {
  if (row.kind === 'post' && errandWaits(row.post)) return false;
  if (row.kind === 'post') return !clearsByReading(row) || !row.post.cleared;
  return row.kind === 'outcome' || (row.kind === 'terminal' && row.section === 'needs');
}

/** Whether "Dismiss all" takes a row: a message that only wants to be read. */
export const rowInforms = (row: InboxRow): boolean => row.kind === 'post' && onlyInforms(row.post);

/**
 * Whether "Clear all" takes a row: one that can be cleared, except a question that ended without the user (its terminal ended,
 * it was taken back). They have not seen it close, and would look for it: it goes with its own ✕.
 */
export function clearsWithAll(row: InboxRow): boolean {
  // `replyable` goes when a notice closes: one that only wrote its question into the text is known by its kind.
  if (row.kind === 'post' && row.section === 'done' && (asks(row.post) || (row.post.kind === 'action' && row.post.actions.length === 0))) {
    const p = row.post;
    if (!p.answer && p.state !== 'answered' && !p.pressed && p.resolved?.reason !== 'answered') return false;
  }
  return dismissible(row);
}

/**
 * Whether clearing a row marks its post read instead of dismissing it: a question or a console prompt still waiting on
 * an answer. Dismissing a question tells its agent "dismissed", which is an answer; clearing never answers, so it stays
 * open and findable.
 */
export function clearsByReading(row: InboxRow): boolean {
  return row.kind === 'post' && (questionWaits(row.post) || promptWaits(row.post));
}

/** Whether what a post's terminal waits on is the post's own question. */
function isWaitFor(p: Post, activity: TerminalActivity): boolean {
  if (activity.processId !== p.from.processId || activity.state !== 'needs-input') return false;
  return waitsForAnswerTo(activity.evidence, waitedForAs(p));
}

/**
 * The ask of a post's terminal that is the post's own question, or null: the row stood for both, so clearing it clears
 * both. A terminal that waits on something else keeps that: the question did not say it, and it gets its own row.
 */
export function waitOf(p: Post, activity: TerminalActivity | undefined): number | null {
  return activity && isWaitFor(p, activity) ? activity.attention?.ask ?? null : null;
}

const KNOWN = new Set<DaemonState>(['needs-input', 'working', 'idle']);

/**
 * A `process:activity` payload as the phone holds it, or null when it carries nothing worth a row (a state
 * this build does not know). `prev` carries `since` across updates that did not change the state.
 */
/** The daemon's quiet from a wire row, or null. */
function quietOf(raw: unknown): Quiet | null {
  if (!raw || typeof raw !== 'object') return null;
  const q = raw as Record<string, unknown>;
  if (typeof q.since !== 'number' || !Number.isFinite(q.since)) return null;
  const why = typeof q.why === 'string' && q.why.trim() ? q.why.trim().slice(0, 200) : undefined;
  return { since: q.since, ...(why ? { why } : {}) };
}

/** Working and gone quiet, as the daemon says (its turn in the background is never quiet: the daemon says so too). */
export function isQuiet(a: Pick<TerminalActivity, 'state' | 'background' | 'quiet'>): boolean {
  return a.state === 'working' && !a.background && !!a.quiet;
}

export function parseActivity(raw: unknown, now: number, prev?: TerminalActivity, host: RowHost = THIS_COMPUTER): TerminalActivity | null {
  if (!raw || typeof raw !== 'object') return null;
  const p = raw as Record<string, unknown>;
  if (typeof p.processId !== 'string' || !p.processId) return null;
  const attention = readAttention(p.attention);
  const told = KNOWN.has(p.state as DaemonState) ? (p.state as DaemonState) : 'unknown';
  const state = shownState(told, attention);
  const str = (v: unknown) => (typeof v === 'string' && v ? v : null);
  const o = p.outcome && typeof p.outcome === 'object' ? (p.outcome as Record<string, unknown>) : null;
  const said = o ? str(o.said) : null;
  const outcome =
    o && typeof o.at === 'number'
      ? { at: o.at, said, kind: o.kind === 'asked' || o.kind === 'finished' ? o.kind : said?.trimEnd().endsWith('?') ? ('asked' as const) : ('finished' as const) }
      : null;
  const last = str(p.lastOutputAt);
  // A daemon that lost the time (restarted, or updated from one that did not say) sends null: what it said before stands.
  const held = prev && prev.state === state ? prev : null;
  const stateSince = typeof p.stateSince === 'number' && p.stateSince > 0 ? p.stateSince : held?.stateSince ?? null;
  return {
    processId: p.processId,
    sessionManagerId: str(p.sessionManagerId),
    hostKey: host.key,
    via: host.via,
    state,
    background: state === 'working' && p.phase === 'background',
    evidence: str(p.evidence),
    why: shownWhy(readWhy(p.why), attention),
    ...(attention ? { attention } : {}),
    ...(told === 'needs-input' && state !== told ? { waitPutAway: true } : {}),
    title: str(p.title),
    agent: str(p.agent),
    lastOutputAt: last ? time(last) || null : null,
    quiet: state === 'working' ? quietOf(p.quiet) : null,
    outcome,
    // Nothing reads a plain shell's state: `unknown` began when it started, whatever it has run since. Its output is newer.
    since: (state === 'unknown' && !str(p.agent) && last ? time(last) || null : null) ?? stateSince ?? (held ? held.since : now),
    stateSince,
    // Only the listing says it; a push keeps what the listing said.
    project: withBranch(p.project, prev?.project) ?? prev?.project ?? null,
    folder: str(p.folder) ?? prev?.folder ?? null,
    pane: str(p.pane) ?? prev?.pane ?? null,
    startedAt: (str(p.startedAt) ? time(str(p.startedAt)) || null : null) ?? prev?.startedAt ?? null,
    // `name` is the daemon's resolved name when it says where it came from; an older daemon's `name` is its spawn name.
    program: str(p.commandLine) ?? str(p.spawnName) ?? (str(p.nameSource) ? null : str(p.name)) ?? prev?.program ?? null,
    name: (str(p.nameSource) ? str(p.name) : null) ?? prev?.name ?? null,
    nameSource: (str(p.name) ? str(p.nameSource) : null) ?? prev?.nameSource ?? null,
    commandLine: str(p.commandLine) ?? prev?.commandLine ?? null,
    turnStartedAt: typeof p.turnStartedAt === 'number' && p.turnStartedAt > 0 ? p.turnStartedAt : state === 'working' ? prev?.turnStartedAt ?? null : null,
    status: str(p.status),
    unread: unreadOf(p.mail) ?? 0,
    // Absent: an older daemon, or a push that does not say; false takes it back.
    ...((typeof p.service === 'boolean' ? p.service : prev?.service) ? { service: true } : {})
  };
}

/** A service that asks nothing of the user: one of the Background line's, never a row or a card of its own. */
export const inBackground = (a: Pick<TerminalActivity, 'service' | 'state'>): boolean => !!a.service && a.state !== 'needs-input';

function projectOf(v: unknown): { key: string; name: string; branch: string | null } | null {
  if (!v || typeof v !== 'object') return null;
  const r = v as Record<string, unknown>;
  if (typeof r.key !== 'string' || !r.key) return null;
  return {
    key: r.key,
    name: typeof r.name === 'string' && r.name ? r.name : r.key,
    branch: typeof r.branch === 'string' && r.branch ? r.branch : null
  };
}

/** A push names the project but not its branch: it keeps the branch a listing gave the same project. */
function withBranch(raw: unknown, prev: TerminalActivity['project'] | undefined): TerminalActivity['project'] {
  const next = projectOf(raw);
  if (!next || 'branch' in (raw as object)) return next;
  return prev && prev.key === next.key ? { ...next, branch: prev.branch ?? null } : next;
}

/** Whether a row carries what a card leads with (where it works). */
export function hasPlaceFacts(a: TerminalActivity): boolean {
  return a.project !== null || !!a.folder;
}

/** What a terminal row is called: the daemon's name for it, else what it said it is about, else the agent, else "Terminal". */
export function terminalName(a: TerminalActivity): string {
  return a.name ?? a.title ?? (a.agent ? a.agent[0].toUpperCase() + a.agent.slice(1) : 'Terminal');
}

/** The post's headline: its title, else its summary, else the first line of its body. */
export function postHeadline(p: Post): string {
  const firstLine = (p.body && withLocalTimes(p.body))?.split('\n').find((l) => l.trim())?.replace(/^#+\s*/, '').trim();
  return p.title ?? p.summary ?? firstLine ?? 'A question';
}

/** "just now", "4 min ago", "2 h ago", "3 d ago". */
export function ago(at: number, now: number): string {
  const s = Math.max(0, Math.round((now - at) / 1000));
  if (s < 45) return 'just now';
  const m = Math.round(s / 60);
  if (m < 60) return `${m} min ago`;
  const h = Math.round(m / 60);
  if (h < 48) return `${h} h ago`;
  return `${Math.round(h / 24)} d ago`;
}

/**
 * The row a notification's `ref` (`term:<processId>` / `post:<postId>`) points at, or null when the inbox does not
 * show it (yet). A terminal whose question is listed as a post is that post's row (one fact, one row).
 */
export function rowKeyForRef(ref: string | null, inbox: MobileInbox): string | null {
  if (!ref) return null;
  const rows = [...inbox.needs, ...inbox.review, ...inbox.done, ...inbox.working, ...inbox.noStatus, ...inbox.idle];
  if (rows.some((r) => r.key === ref)) return ref;
  if (ref.startsWith('term:')) {
    const pid = ref.slice('term:'.length);
    const post = rows.find((r) => (r.kind === 'post' && r.post.from.processId === pid) || (r.kind === 'consent' && r.consent.ownerProcessId === pid));
    if (post) return post.key;
  }
  return null;
}
