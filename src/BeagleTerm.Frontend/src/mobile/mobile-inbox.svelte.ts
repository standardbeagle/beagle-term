/**
 * The phone's inbox store: what the host pushed, held per record, projected by `buildMobileInbox`.
 *
 * Reads only what DESIGN.md gives the observe scope — posts (`post:list` subscribes this page to
 * `post:changed` / `post:removed`), terminal activity (`process:listActivity` for what is true now, then
 * `process:activity` as it changes, turn outcomes included), and the redacted prompt lines of a terminal that is waiting
 * (`process:preview`, polled only for those rows, only while the page is visible). Writes only answers
 * (respond scope): `post:answer` for a question or a surface the agent waits on, `post:action` / `post:read`
 * for a call to act, and the clears — `post:dismiss` for a post, `process:settle-outcome` for an agent's ended turn —
 * which are the same writes the desktop window makes, so a cleared row is gone there too and stays gone after a
 * reload. It never connects a session, attaches a terminal or touches a desktop.
 *
 * Consent cards (the session server's `beagle-consent-` surfaces, from `surface:list` / `surface:changed`) are held
 * too, and answered only through `approvals.ts` — a fresh Face ID / fingerprint assertion each time, never a frame.
 *
 * Every host the web host is attached to is read the same way (W3-contract.md §3.3): this computer by naming
 * no host, each remote WSL/SSH host by naming its route id (`hosts:list` / `hosts:changed`) as `sessionManagerId`.
 * A push from a remote host carries that id as `sessionId`; its rows carry the host, and answers go back to it.
 * A host that goes offline takes its rows with it and shows as a banner instead — the phone never connects one. Only its
 * open questions stay: an answer to one waits on the user's computer until the host is back (`given`).
 *
 * The daemon owns every answer; nothing here is persisted. A reload (or a phone that slept) re-lists.
 */
import { flushSync } from 'svelte';
import { asks, asRead, errandsUp, onlyInforms, parseOver, planRoundOf, versionsOf, type Post, type PostAnswerInput } from '$lib/stores/post-model';
import { ACCEPTED_MS, acceptedWord } from '$lib/utils/post-answer';
import type { RpcOutcome } from '$lib/stores/rpc';
import type { LinkStatus, MobileTransport } from './transport';
import { loadPostPage, type PageProgress, type PageResult } from '$lib/stores/pages';
import { answerToGive, createGivenList, gotNoReply, hostDidNotAnswer, keepsAnswerTo, mintGivenId, neverLeft, notConfirmed, notSentAway, partNotSent, withGiven } from '$lib/stores/given-list.svelte';
import { createPushedMeanwhile } from '$lib/utils/pushed-meanwhile';
import { hostIdentity } from '$lib/stores/host-identity.svelte';
import type { Approvals } from './approvals';
import type { ShellListing, WindowsShell } from '$lib/utils/windows-shells';
import { parsePrompt, promptIdOf, promptRefusalWords, type ConsolePromptEnded, type ConsolePromptWire, type PromptAnswer } from './console-prompt';
import { questionInLines, quickAnswersFromLines } from './screen-model';
import { acceptHeld, keysRequest, messageRequest, sendTyping, type Asks, type HeldSend, type TypingOutcome, type TypingRequest } from './typing';
import { readMessages, type WaitingMessage } from '$lib/utils/unread-messages';
import { hostLabelOf } from '$lib/utils/host-name';
import { chosenName } from '$lib/utils/card-identity';
import { cardLooks, type CardLook } from './card-facts';
import { hostWorthShowing } from '$lib/utils/card-identity';
import { createProofs } from './proofs.svelte';
import { createRunCommand, type RunProject } from './run-command.svelte';
import { buildTerminalGroups, parseProject, parseProjects, type HostGroup, type HostProject } from './terminals-model';
import { ownActs } from '$lib/utils/question-hold.svelte';
import { createQuestionFiles, fileQuestionOf, postQuestion, takesFiles } from '$lib/utils/question-files';
import type { ChatAttachments } from '$lib/stores/chat-attachments.svelte';
import { holdUpdates } from './update-holds';
import { createPromptCacheStore, type PromptCacheList, type PromptCacheRecord } from '$lib/stores/prompt-cache.svelte';
import { answerPrompt, type PromptAnswerResult } from '$lib/utils/prompt-answer';
import type { PromptChoice } from '$lib/types/project-summary';
import { summaryOf, SUMMARY_TIMEOUT_MS, type MobileSummary } from './project-summary-model';
import {
  buildMobileInbox,
  projectMessageRows,
  consentKey,
  clearsByReading,
  waitOf,
  clearsWithAll,
  dismissible,
  type InboxRow,
  parseConsent,
  postHeadline,
  type ConsentCard,
  LOCAL_HOST,
  parseActivity,
  hasPlaceFacts,
  isRemoteRoute,
  THIS_COMPUTER,
  type InboxHost,
  type MobileInbox,
  type RowHost,
  type TerminalActivity,
  rowInforms
} from './inbox-model';

export const PREVIEW_INTERVAL_MS = 3000;
export const PREVIEW_LINES = 4;
/** While no host could be listed, try again this often (a backend that has no session yet gets one). */
export const LIST_RETRY_MS = 5000;
/** How often one listing is asked for again at most (`relist`). */
const MAX_ASKS = 5;
/** The clock "ago" and stall read: coarse on purpose, a phone glance does not need seconds. */
export const CLOCK_TICK_MS = 15_000;
/** How long a swiped-away row waits, with Undo, before it is cleared on its host. */
export const UNDO_MS = 5000;

/** A swipe-cleared row, or all that "Dismiss all" took, still within its Undo window. */
export interface PendingClear {
  key: string;
  /** What the snackbar says. */
  text: string;
}

/** A card's reply went in without its Enter. */
const NOT_SUBMITTED = 'Typed, but its Enter did not take. Open the terminal and press Enter.';

export interface RowStatus {
  busy: boolean;
  error: string | null;
  /** Someone answered it first, on another client: where, in words (no error). */
  settled?: string | null;
  /** The error says how the question posted at that moment ended: it is not shown on one asked since under the same id. */
  endedAsk?: { id: string; postedAt: Post['postedAt'] };
  /** A send refused because a window has the terminal open: what "Type anyway" repeats (`typing.ts`). */
  held?: HeldSend | null;
}

interface HostRecord {
  key: string;
  label: string | null;
}

/** A remote host as `hosts:list` / `hosts:changed` describe it (W3-contract.md §3.3). */
export interface RemoteHost {
  /** The route id requests about it name as `sessionManagerId` (`host:<connection key>`). */
  sessionManagerId: string;
  connectionKey: string;
  hostLabel: string | null;
  computerName: string | null;
  state: 'connecting' | 'online' | 'offline';
  why: string | null;
  /** With `needs-setup`: what the host lacks and the command that fixes it, composed by the web host. */
  setup?: string | null;
}

/** What the phone says about a host it cannot show, by the web host's word for why. */
export const OFFLINE_WORDS: Record<string, string> = {
  'not-running': 'is not running BeagleTerm right now. Open BeagleTerm on your computer to connect.',
  'sign-in': 'needs you to sign in. Open BeagleTerm on your computer to connect.',
  'too-old': 'runs an older BeagleTerm. Open BeagleTerm on your computer to update it.',
  'needs-setup': 'needs setup before BeagleTerm can run there.',
  unreachable: 'cannot be reached right now. Open BeagleTerm on your computer to connect.'
};

function parseRemoteHosts(raw: unknown): RemoteHost[] {
  const list = raw && typeof raw === 'object' ? (raw as { hosts?: unknown }).hosts : undefined;
  if (!Array.isArray(list)) return [];
  const str = (v: unknown) => (typeof v === 'string' && v ? v : null);
  const out: RemoteHost[] = [];
  for (const h of list) {
    if (!h || typeof h !== 'object') continue;
    const r = h as Record<string, unknown>;
    const id = str(r.sessionManagerId);
    const key = str(r.connectionKey);
    if (!id || !key || key === LOCAL_HOST) continue;
    const state = r.state === 'online' || r.state === 'offline' ? r.state : 'connecting';
    out.push({ sessionManagerId: id, connectionKey: key, hostLabel: str(r.hostLabel), computerName: str(r.computerName), state, why: str(r.why), ...(str(r.setup) ? { setup: str(r.setup) } : {}) });
  }
  return out;
}

interface PostListReply {
  sessionManagerId?: string | null;
  posts?: unknown[];
  daemonInstanceId?: unknown;
  rev?: unknown;
}

/** The daemon's post feed stamps (`PostFeed`): a revision gap means a lost frame, and the host is listed again. */
interface Revisioned { daemonInstanceId?: unknown; rev?: unknown }

/**
 * Refusals that say a post was settled before this answer reached its host (another window, the desktop, another
 * phone, a double tap): the row is re-read and shows how it ended, with no error on it. `poster-gone` is re-read too,
 * but it is a refusal: nobody got the answer, so what was typed is kept (`draft`) and the row says so.
 */
const SETTLED_ELSEWHERE = new Set(['answered', 'dismissed', 'withdrawn', 'expired']);
const POSTER_GONE = 'poster-gone';

interface ActivityListReply {
  processes?: unknown[];
}

interface PreviewReply {
  result?: { previews?: Record<string, { lines?: unknown }> };
  previews?: Record<string, { lines?: unknown }>;
}

/** Where a terminal is shown: the name its desktop gives it, and that desktop's name. */
export interface TerminalPlace {
  name: string | null;
  /** The name the user gave it (Rename), when they did: a name that is only its command is not one. */
  given?: string | null;
  desktop: string;
  /** It is that desktop's console (CardPlace.console). */
  console?: { target: string | null };
}

interface ListedDesktops {
  status?: string;
  desktops?: Array<{
    name?: unknown;
    detachedAt?: unknown;
    processes?: Array<{ id?: unknown; name?: unknown; nameSource?: unknown; command?: unknown; daemonProcessId?: unknown;
      role?: unknown; console?: { target?: unknown } | null }>;
    attachments?: Array<{ id?: unknown; kind?: unknown; command?: unknown }>;
  }>;
}

/** How soon a terminal nobody has named sends the desktops to be listed again (a burst is one listing). */
export const PLACES_DEBOUNCE_MS = 2000;

interface Stamped {
  sessionId?: string;
  sessionManagerId?: string;
}

const LOCAL = LOCAL_HOST;

export interface MobileInboxOptions {
  now?: () => number;
  /** Whether anyone can see the page: previews are not polled for nobody. */
  visible?: () => boolean;
  /** Answers consent cards with WebAuthn (the web host only); without it a consent card says to answer at the computer. */
  approvals?: (Pick<Approvals, 'answer'> & Partial<Pick<Approvals, 'answerPrompt'>>) | null;
  /** What is on the screen now, terminal, chat and sheet alike: a slow start opens only where it was asked for. */
  where?: () => string;
}

/** The daemon has not said which question it waits on: a new wait it has not looked at yet, or a server from before it did. */
const ASK_NOT_NAMED = 'Its session server has not said yet which question this is. Try again in a moment. If that keeps happening, update the server.';
const OLDER_SERVER = 'The session server it runs on is an older version that cannot clear or ignore this. Update it, then try again.';

export function createMobileInbox(transport: MobileTransport, options: MobileInboxOptions = {}) {
  const clock = options.now ?? (() => Date.now());
  const visible = options.visible ?? (() => typeof document === 'undefined' || document.visibilityState !== 'hidden');

  let posts = $state<Record<string, Post>>({});
  /** Answers on the user's computer, waiting for hosts that are away. */
  const given = createGivenList((method, payload) => transport.request(method, payload));
  const proofs = createProofs(transport);
  /** Open consent questions, by `consentKey`. */
  let consents = $state<Record<string, ConsentCard>>({});
  let activity = $state<Record<string, TerminalActivity>>({});
  let previews = $state<Record<string, string[]>>({});
  let link = $state<LinkStatus>('connecting');
  /** Hosts whose daemon announced it stopped: routing id → reason. */
  let stopped = $state<Record<string, string>>({});
  /** The last listing failed and nothing has been listed since: why. */
  let listError = $state<string | null>(null);
  let listed = $state(false);
  let rowStatus = $state<Record<string, RowStatus>>({});
  /** What is typed on a row and not sent yet. Held here, not in the row: a post that stops asking moves section. */
  let drafts = $state<Record<string, string>>({});
  let now = $state(clock());
  /** Daemon process id → where it is shown (`desktop:list`: a read; no row is written). */
  let places = $state<Record<string, TerminalPlace>>({});
  /** The terminal open in the terminal view (W5), by process id; null = the inbox. */
  let opened = $state<string | null>(null);
  /** The terminal whose unread messages are on screen. */
  let messagesFor = $state<string | null>(null);
  /** The opened terminal as it was when opened: a terminal that leaves the listing (it ended) keeps its view. */
  let openedAs: TerminalActivity | null = null;
  let placesTimer: ReturnType<typeof setTimeout> | null = null;
  /** Projects each host's daemon knows (`project:list` / `project:changed`), by `<hostKey>|<key>`. */
  let projects = $state<Record<string, HostProject>>({});
  /** Swiped-away rows within their Undo window, oldest first; hidden from the inbox until cleared or undone. */
  let pending = $state<PendingClear[]>([]);
  /** What is on its way to its host after that: out of view, and past undoing. */
  let leaving = $state.raw<readonly InboxRow[]>([]);
  const pendingRows = new Map<string, { rows: readonly InboxRow[]; still: (r: InboxRow) => boolean; timer: ReturnType<typeof setTimeout> }>();

  /** Route id → the remote host it reaches, from `hosts:list` / `hosts:changed` (absent: this computer). */
  const hosts = new Map<string, HostRecord>();
  /** One routing id per host to list through; `null` is this computer. A remote host is here while it is online. */
  const listVia = new Map<string, string | null>([[LOCAL, null]]);
  /** Every remote host the web host watches, as it last said. */
  let remote = $state<RemoteHost[]>([]);

  /** Every terminal's card identity, disambiguated across all of them (one rule, `card-identity.ts`). */
  const looks = $derived(cardLooks(Object.values(activity), (id) => places[id], (key) => hostLabelOf(key)));
  /** Whether a card names its host: the one rule (`hostWorthShowing`) over every terminal the phone holds. */
  const showsHost = $derived(hostWorthShowing(Object.values(activity).map((a) => a.hostKey)));

  /** The files on questions, sent with their answers. */
  const questionFiles = createQuestionFiles((method, payload, opts) => transport.request(method, payload, opts), (q) => {
    const via = listVia.get(q.hostKey) ?? (q.hostKey === LOCAL ? null : q.sessionManagerId);
    return via ? { sessionManagerId: via } : {};
  }, holdUpdates);

  let unsubs: Array<() => void> = [];
  let timers: Array<ReturnType<typeof setInterval>> = [];
  let retry: ReturnType<typeof setTimeout> | null = null;
  let previewInFlight = false;
  /** How often the link was lost: what was heard before is not what is so now (`sameMoment`). */
  let drops = 0;
  let stoppedStore = false;

  const hostKeyOf = (sessionManagerId: string | null | undefined): string =>
    (sessionManagerId && hosts.get(sessionManagerId)?.key) || LOCAL;
  /** The id a frame is attributed by: a known remote host's route id first, else what it names. */
  const stampOf = (p: Stamped): string | null => rowHostOf(p).via ?? p.sessionManagerId ?? p.sessionId ?? null;
  /** A frame naming a remote route this page does not show (offline, forgotten, raced its drop): not a row. */
  const fromHiddenHost = (p: Stamped): boolean =>
    [p.sessionId, p.sessionManagerId].some((id) => isRemoteRoute(id) && !isListed(id));
  const isListed = (routeId: string): boolean => {
    const known = hosts.get(routeId);
    return !!known && listVia.get(known.key) === routeId;
  };
  /**
   * The host a frame came from. A remote host's pushes carry its route id as `sessionId` (and a daemon's own
   * `sessionManagerId` beside it, which this page does not route by), so the route id is looked for in both.
   */
  function rowHostOf(p: Stamped): RowHost {
    for (const id of [p.sessionId, p.sessionManagerId]) {
      const known = id ? hosts.get(id) : undefined;
      if (id && known) return { key: known.key, via: id };
    }
    return THIS_COMPUTER;
  }
  const rowHostVia = (routing: string | null): RowHost =>
    routing && hosts.has(routing) ? { key: hosts.get(routing)!.key, via: routing } : THIS_COMPUTER;

  /** `before`: what was held of the post, where the list it stood in has been replaced. */
  function put(raw: unknown, sessionManagerId: string | null, before: Record<string, Post> = posts): void {
    const p = parseOver(raw, hostKeyOf(sessionManagerId), sessionManagerId ?? '', (id) => before[id]);
    if (!p) return;
    const prior = posts[p.id];
    // A late frame never undoes a newer one.
    if (prior && prior.updatedAt > p.updatedAt) return;
    // Posted again in place: what was typed was for the one before.
    const held = prior ?? before[p.id];
    if (held && held.postedAt !== p.postedAt) setDraft(`post:${p.id}`, '');
    posts = { ...posts, [p.id]: p };
    questionFiles.changed(held, p);
  }

  /** Each host's place in its daemon's post feed (host key → instance and last revision applied). */
  const feed = new Map<string, { instance: string; rev: number }>();
  const relisting = new Set<string>();
  /** The last frame skipped because its host was to be listed. */
  const skipped = new Map<string, { instance: string; rev: number }>();
  /** What was announced while a listing without revisions was out: terminals by process id, consents by `consentKey`. */
  const meanwhile = createPushedMeanwhile();

  /** Lists a host until the answer is from after every frame that was skipped for it (model `listing-older-than-a-change`). */
  async function relist(host: string, routing: string | null): Promise<void> {
    relisting.add(host);
    try {
      for (let ask = 0; ask < MAX_ASKS; ask++) {
        if (!(await listHost(routing))) return;
        const at = feed.get(host);
        const last = skipped.get(host);
        if (!at || !last || (at.instance === last.instance && at.rev >= last.rev)) return;
      }
    } finally {
      relisting.delete(host);
      skipped.delete(host);
    }
  }

  /** Whether to apply a post frame; on a gap (or a new daemon) the host is listed again and the frame skipped. */
  function inOrder(p: Stamped & Revisioned): boolean {
    if (typeof p.rev !== 'number' || typeof p.daemonInstanceId !== 'string') return true;
    const routing = stampOf(p);
    const host = hostKeyOf(routing);
    const at = feed.get(host);
    if (!at || at.instance !== p.daemonInstanceId || p.rev > at.rev + 1) {
      skipped.set(host, { instance: p.daemonInstanceId, rev: p.rev });
      if (!relisting.has(host)) void relist(host, routing && hosts.has(routing) ? routing : null);
      return false;
    }
    if (p.rev <= at.rev) return false;
    feed.set(host, { instance: at.instance, rev: p.rev });
    return true;
  }

  async function listHost(routing: string | null): Promise<boolean> {
    const outcome = await transport.request<PostListReply>('post:list', routing ? { sessionManagerId: routing } : {});
    if (stoppedStore) return false;
    if (!outcome.ok) {
      listError = outcome.error.message;
      flushSync();
      return false;
    }
    // A remote host is addressed by its route id, whatever its daemon calls itself in the reply.
    const via = routing && hosts.has(routing) ? routing : (outcome.value.sessionManagerId ?? routing);
    const host = hostKeyOf(via);
    const held = feed.get(host);
    // From before a frame applied since it was asked for: what the phone holds is newer.
    if (held && outcome.value.daemonInstanceId === held.instance && typeof outcome.value.rev === 'number' && outcome.value.rev < held.rev) return true;
    if (typeof outcome.value.rev === 'number' && typeof outcome.value.daemonInstanceId === 'string')
      feed.set(host, { instance: outcome.value.daemonInstanceId, rev: outcome.value.rev });
    else feed.delete(host);
    // The host's set, replaced: a post missing from a fresh listing is gone.
    const kept: Record<string, Post> = {};
    const before = posts;
    for (const [id, p] of Object.entries(before)) if (p.hostKey !== host) kept[id] = p;
    posts = kept;
    for (const raw of outcome.value.posts ?? []) put(raw, via, before);
    for (const [id, p] of Object.entries(before)) if (!(id in posts)) questionFiles.over(postQuestion(p));
    listed = true;
    listError = null;
    flushSync();
    return true;
  }

  async function listDesktops(): Promise<void> {
    const outcome = await transport.request<ListedDesktops>('desktop:list', {}, {
      resultTypes: ['desktop:listed'],
      errorTypes: ['desktop:list:error']
    });
    if (stoppedStore || !outcome.ok || outcome.value.status !== 'ok') return;
    const str = (v: unknown) => (typeof v === 'string' && v ? v : null);
    const next: Record<string, TerminalPlace> = {};
    for (const d of outcome.value.desktops ?? []) {
      const desktop = str(d.name) ?? 'Desktop';
      for (const p of d.processes ?? []) {
        // With no command to compare against, only a name the layout says the user chose counts as one.
        const place = { name: str(p.name), given: chosenName(str(p.name), str(p.command) ?? str(p.name), str(p.nameSource)), desktop,
          ...(p.role === 'cli' ? { console: { target: str(p.console?.target) } } : {}) };
        for (const id of [str(p.daemonProcessId), str(p.id)]) if (id) next[id] = place;
      }
      // Terminals and chats a tab shows inline: named by what they run.
      for (const a of d.attachments ?? []) {
        const id = str(a.id);
        // `/x claude --continue` is claude: a slash command names how it was started, not what runs.
        const words = str(a.command)?.trim().split(/\s+/) ?? [];
        const command = (words[0]?.startsWith('/') && words.length > 1 ? words[1] : words[0]?.replace(/^\//, '')) || null;
        if (id && !next[id]) next[id] = { name: command ?? str(a.kind), desktop };
      }
    }
    places = next;
    flushSync();
  }

  /** Terminals a re-listing has been asked for, so one in no folder at all does not ask again and again. */
  const describedAsked: Record<string, true> = {};
  const describeTimers = new Map<string | null, ReturnType<typeof setTimeout>>();

  /** A terminal a push introduced: list its host again (debounced per host) so its row carries its project. */
  function describeSoon(id: string, routing: string | null): void {
    describedAsked[id] = true;
    if (describeTimers.has(routing) || stoppedStore) return;
    describeTimers.set(routing, setTimeout(() => {
      describeTimers.delete(routing);
      if (!stoppedStore) void listActivity(routing);
    }, PLACES_DEBOUNCE_MS));
  }

  /** Terminals a listing has been asked for: one no desktop shows (unplaced) does not ask again and again. */
  const placeAsked = new Set<string>();

  /** A terminal the last listing did not name: list again, once a burst is over. */
  function placeSoon(id: string): void {
    if (placeAsked.has(id)) return;
    placeAsked.add(id);
    if (placesTimer || stoppedStore) return;
    placesTimer = setTimeout(() => {
      placesTimer = null;
      void listDesktops();
    }, PLACES_DEBOUNCE_MS);
  }

  /**
   * What is true now (W3-contract.md §3.4): every terminal's activity, so one already waiting on the user shows at
   * once rather than at its next change. A terminal the listing no longer has is gone. The surface and project
   * listings are asked for what they subscribe this backend to; their rows reach the inbox as posts.
   */
  async function listActivity(routing: string | null = null): Promise<void> {
    const via = routing ? { sessionManagerId: routing } : {};
    const host = rowHostVia(routing);
    void listConsents(via, host);
    void listProjects(via, host);
    void transport.request<PromptCacheList>('process:promptCaches', via).then((r) => {
      if (!stoppedStore && r.ok) promptCache.listed(host.key, r.value);
    });
    const asked = activity;
    const answered = meanwhile.asking();
    const outcome = await transport.request<ActivityListReply>('process:listActivity', via);
    const pushed = answered();
    if (stoppedStore || !outcome.ok) return;
    const at = clock();
    const listedRows: Record<string, TerminalActivity> = {};
    for (const raw of outcome.value.processes ?? []) {
      const id = raw && typeof raw === 'object' ? (raw as { processId?: unknown }).processId : undefined;
      if (typeof id !== 'string') continue;
      const row = parseActivity(raw, at, activity[id], host);
      // Every live terminal, whatever its state: one the classifier has no word for yet (a shell that has drawn
      // nothing) is still a terminal the user can open.
      if (row) listedRows[id] = row;
    }
    const next: Record<string, TerminalActivity> = {};
    for (const [id, current] of Object.entries(activity)) {
      // Another host's rows are not this listing's to replace.
      if (current.hostKey !== host.key) next[id] = current;
      // A push that landed while the listing was out is newer than it; one from before the listing yields to it.
      else if (current !== asked[id]) next[id] = current;
    }
    for (const [id, row] of Object.entries(listedRows)) {
      // One that ended meanwhile is in a listing from before it did.
      if (id in next || pushed.has(id)) continue;
      // The listing says how the turn stands, no outcome included: one kept from before would outlive its turn.
      // Its title, agent and project may be missing, and what a push already said of those is kept.
      const prior = activity[id];
      next[id] = prior ? { ...row, title: row.title ?? prior.title, agent: row.agent ?? prior.agent, project: row.project ?? prior.project } : row;
    }
    activity = next;
    if (Object.keys(previews).some((id) => !(id in next))) {
      const kept: Record<string, string[]> = {};
      for (const [id, lines] of Object.entries(previews)) if (id in next) kept[id] = lines;
      previews = kept;
    }
    flushSync();
    for (const id of Object.keys(next)) if (!(id in places)) placeSoon(id);
    void pollPreviews();
  }

  /** `project:list` (which also subscribes to `project:changed` / `project:removed`): the host's projects, replaced. */
  async function listProjects(via: Record<string, unknown>, host: RowHost): Promise<void> {
    const outcome = await transport.request<{ projects?: unknown[] }>('project:list', via);
    if (stoppedStore || !outcome.ok) return;
    const next: Record<string, HostProject> = {};
    for (const [k, p] of Object.entries(projects)) if (p.hostKey !== host.key) next[k] = p;
    for (const p of parseProjects(outcome.value, host.key, host.via)) next[`${p.hostKey}|${p.key}`] = p;
    projects = next;
    flushSync();
  }

  /** `surface:list` (which also subscribes): the host's open consent questions, replacing what it had. */
  async function listConsents(via: Record<string, unknown>, host: RowHost): Promise<void> {
    const answered = meanwhile.asking();
    const outcome = await transport.request<{ surfaces?: unknown[] }>('surface:list', via);
    const pushed = answered();
    if (stoppedStore || !outcome.ok) return;
    const at = clock();
    const next: Record<string, ConsentCard> = {};
    for (const [k, c] of Object.entries(consents)) if (c.hostKey !== host.key || pushed.has(k)) next[k] = c;
    for (const raw of outcome.value?.surfaces ?? []) {
      const c = parseConsent(raw, at, host, consents[consentKey((raw ?? {}) as ConsentCard)]);
      if (c && !pushed.has(consentKey(c))) next[consentKey(c)] = c;
    }
    consents = next;
    flushSync();
  }

  function onSurfaceChanged(p: Stamped & { surface?: unknown }): void {
    if (fromHiddenHost(p) || !p.surface || typeof p.surface !== 'object') return;
    const s = p.surface as { id?: unknown; ownerProcessId?: unknown };
    if (typeof s.id !== 'string' || typeof s.ownerProcessId !== 'string') return;
    const key = consentKey({ id: s.id, ownerProcessId: s.ownerProcessId });
    meanwhile.heard(key);
    const c = parseConsent(p.surface, clock(), rowHostOf(p), consents[key]);
    if (c) consents = { ...consents, [key]: c };
    else if (key in consents) {
      const { [key]: _gone, ...rest } = consents;
      consents = rest;
    } else return;
    flushSync();
  }

  function onSurfaceRemoved(p: { id?: unknown; ownerProcessId?: unknown }): void {
    if (typeof p.id !== 'string' || typeof p.ownerProcessId !== 'string') return;
    const key = consentKey({ id: p.id, ownerProcessId: p.ownerProcessId });
    meanwhile.heard(key);
    if (!(key in consents)) return;
    const { [key]: _gone, ...rest } = consents;
    consents = rest;
    flushSync();
  }

  async function refresh(): Promise<void> {
    void given.refresh();
    void listDesktops();
    void listRemoteHosts();
    for (const routing of listVia.values()) void listActivity(routing);
    if (retry) {
      clearTimeout(retry);
      retry = null;
    }
    const results = await Promise.all([...listVia.values()].map((routing) => listHost(routing)));
    if (!stoppedStore && !results.some(Boolean)) retry = setTimeout(() => void refresh(), LIST_RETRY_MS);
  }

  /** `hosts:list`: the remote hosts the web host watches. A backend without them (the dev server) answers nothing. */
  async function listRemoteHosts(): Promise<void> {
    const outcome = await transport.request<{ hosts?: unknown[] }>('hosts:list', {});
    if (stoppedStore || !outcome.ok) return;
    applyRemoteHosts(parseRemoteHosts(outcome.value));
  }

  /** Everything a host came online with: its posts, its terminals, its surfaces and projects (each subscribes). */
  function listRemote(routing: string): void {
    void listHost(routing);
    void listActivity(routing);
  }

  const isOffline = (hostKey: string): boolean => remote.some((h) => h.connectionKey === hostKey && h.state !== 'online');

  /**
   * A host that is not online any more: what it last said is not shown as if it were current. Its open questions stay when it
   * is only `away`: an answer to one waits on the user's computer for it (`given`).
   */
  function dropHost(key: string, away = false): void {
    const keptPosts: Record<string, Post> = {};
    const stays = (p: Post) => away && asks(p) && p.answerable && p.state === 'open' && keepsAnswerTo(p);
    for (const [id, p] of Object.entries(posts)) if (p.hostKey !== key || stays(p)) keptPosts[id] = p;
    const keptActivity: Record<string, TerminalActivity> = {};
    for (const [id, a] of Object.entries(activity)) if (a.hostKey !== key) keptActivity[id] = a;
    const keptPreviews: Record<string, string[]> = {};
    for (const [id, lines] of Object.entries(previews)) if (id in keptActivity) keptPreviews[id] = lines;
    const keptConsents: Record<string, ConsentCard> = {};
    for (const [k, c] of Object.entries(consents)) if (c.hostKey !== key) keptConsents[k] = c;
    const keptProjects: Record<string, HostProject> = {};
    for (const [k, p] of Object.entries(projects)) if (p.hostKey !== key) keptProjects[k] = p;
    promptCache.forgetHost(key);
    projects = keptProjects;
    posts = keptPosts;
    activity = keptActivity;
    previews = keptPreviews;
    consents = keptConsents;
  }

  /**
   * The web host's whole list, as `hosts:list` answers and `hosts:changed` pushes it. A host that came online is
   * listed through its route id; one that went offline is dropped and shown as a banner; one no longer watched
   * is forgotten.
   */
  function applyRemoteHosts(next: RemoteHost[]): void {
    const was = new Map(remote.map((h) => [h.sessionManagerId, h] as const));
    const now = new Set(next.map((h) => h.sessionManagerId));
    for (const [id, h] of was) {
      if (now.has(id)) continue;
      hosts.delete(id);
      listVia.delete(h.connectionKey);
      dropHost(h.connectionKey);
    }
    const toList: string[] = [];
    for (const h of next) {
      hosts.set(h.sessionManagerId, { key: h.connectionKey, label: h.hostLabel });
      if (h.computerName) hostIdentity.learn(h.connectionKey, h.computerName);
      const online = h.state === 'online';
      const listedNow = listVia.get(h.connectionKey) === h.sessionManagerId;
      if (online && !listedNow) {
        listVia.set(h.connectionKey, h.sessionManagerId);
        toList.push(h.sessionManagerId);
      } else if (!online && listedNow) {
        listVia.delete(h.connectionKey);
        dropHost(h.connectionKey, true);
      }
    }
    remote = next;
    flushSync();
    for (const id of toList) listRemote(id);
  }

  function onActivity(raw: unknown): void {
    const id = raw && typeof raw === 'object' ? (raw as { processId?: unknown }).processId : undefined;
    if (typeof id !== 'string') return;
    if (fromHiddenHost(raw as Stamped)) return;
    const host = rowHostOf(raw as Stamped);
    const prev = activity[id];
    const next = parseActivity(raw, clock(), prev, host);
    if (!next) {
      forgetProcess(id);
      return;
    }
    activity = { ...activity, [id]: next };
    flushSync();
    // A push names the project but not its branch or folder (the listing does): a terminal no listing has described yet
    // — one started since — has its host listed again, once a burst is over, so its card leads with where it works.
    if (!(prev && hasPlaceFacts(prev)) && !(id in describedAsked)) describeSoon(id, host.via);
    // Desktops are this computer's (a remote host's places are not listed yet), so only a local terminal asks.
    if (host.via === null && !(id in places)) placeSoon(id);
    if (next.state === 'needs-input') void pollPreviews();
  }

  function forgetProcess(id: string): void {
    meanwhile.heard(id);
    if (!(id in activity) && !(id in previews)) return;
    const { [id]: _a, ...restA } = activity;
    const { [id]: _p, ...restP } = previews;
    activity = restA;
    previews = restP;
    flushSync();
  }

  /** The terminals whose rows show a prompt: waiting on the user, or ended their turn on a question. */
  function previewTargets(): Map<string, string[]> {
    const bySm = new Map<string, string[]>();
    for (const a of Object.values(activity)) {
      if (a.state !== 'needs-input' && a.outcome?.kind !== 'asked') continue;
      // Asked of the host it runs on: a remote host's route id, else this computer's session manager.
      const sm = a.via ?? a.sessionManagerId ?? '';
      bySm.set(sm, [...(bySm.get(sm) ?? []), a.processId]);
    }
    return bySm;
  }

  /** The prompts of these terminals of one host, as they are now. None (an older daemon, a refusal) is not a broken terminal: the row shows its evidence. */
  async function readPreviews(sm: string, ids: string[]): Promise<Record<string, string[]>> {
    const outcome: RpcOutcome<PreviewReply> = await transport.request<PreviewReply>(
      'process:preview',
      { processIds: ids, ...(sm ? { sessionManagerId: sm } : {}) },
      { timeoutMs: 5000 }
    );
    const read: Record<string, string[]> = {};
    if (!outcome.ok) return read;
    for (const [id, p] of Object.entries(outcome.value.result?.previews ?? outcome.value.previews ?? {})) {
      if (Array.isArray(p?.lines)) read[id] = (p.lines as unknown[]).filter((l): l is string => typeof l === 'string').slice(-PREVIEW_LINES);
    }
    return read;
  }

  async function pollPreviews(): Promise<void> {
    if (previewInFlight || stoppedStore || !visible()) return;
    const targets = previewTargets();
    if (targets.size === 0) return;
    previewInFlight = true;
    try {
      const fresh: Record<string, string[]> = {};
      await Promise.all(
        [...targets].map(async ([sm, ids]) => {
          Object.assign(fresh, await readPreviews(sm, ids));
        })
      );
      if (stoppedStore) return;
      const live = new Set([...targets.values()].flat());
      const next: Record<string, string[]> = {};
      let changed = false;
      for (const id of live) {
        const v = fresh[id] ?? previews[id];
        if (v) next[id] = v;
        if (v !== previews[id] && JSON.stringify(v) !== JSON.stringify(previews[id])) changed = true;
      }
      if (changed || Object.keys(next).length !== Object.keys(previews).length) {
        previews = next;
        flushSync();
      }
    } finally {
      previewInFlight = false;
    }
  }

  let accepted = $state<string | null>(null);
  let acceptedTimer: ReturnType<typeof setTimeout> | undefined;

  function setRow(key: string, status: RowStatus | null): void {
    // Busy is this page's own act on the row: what comes next may follow it at once (question-hold).
    if (status?.busy) ownActs.mark(key);
    else if (status?.error) ownActs.undo(key);
    if (status) rowStatus = { ...rowStatus, [key]: status };
    else {
      const { [key]: _gone, ...rest } = rowStatus;
      rowStatus = rest;
    }
  }

  function setDraft(key: string, text: string): void {
    if (text) drafts = { ...drafts, [key]: text };
    else if (key in drafts) {
      const { [key]: _gone, ...rest } = drafts;
      drafts = rest;
    }
  }

  function settleInput(rowKey: string, error: string | null): string | null {
    if (stoppedStore) return null;
    setRow(rowKey, error ? { busy: false, error } : null);
    flushSync();
    return error;
  }

  /** Types into a terminal from its card, the row busy meanwhile. Resolves to the refusal in words, or null. */
  async function typeFrom(rowKey: string, send: () => Promise<TypingOutcome>): Promise<string | null> {
    if (rowStatus[rowKey]?.busy) return null;
    setRow(rowKey, { busy: true, error: null });
    const outcome = await send();
    if (stoppedStore) return null;
    // Typed without its Enter is said too: the card has no Enter key, the terminal has.
    const error = outcome.kind === 'sent' ? null : outcome.kind === 'not-submitted' ? NOT_SUBMITTED : outcome.text;
    setRow(rowKey, error ? { busy: false, error, held: outcome.held } : null);
    flushSync();
    return error;
  }

  /**
   * What a terminal waits for: an answer given to it must not go to the next thing it asks. Its prompt is read again
   * when that is asked; where it cannot be, what this phone last heard counts, unless the link was lost since.
   * A terminal no longer listed is the session server's to refuse.
   */
  function sameMoment(at: TerminalActivity): () => Promise<Asks> {
    const { processId } = at;
    const waitsFor = (lines: string[] | undefined) => {
      const a = activity[processId];
      return a ? JSON.stringify([a.state, a.since, a.outcome?.at, a.state === 'needs-input' ? a.evidence : null, questionInLines(lines)]) : null;
    };
    const asked = waitsFor(previews[processId]);
    const seen = drops;
    return async () => {
      const lines = (await readPreviews(at.via ?? at.sessionManagerId ?? '', [processId]))[processId];
      if (!lines && drops !== seen) return 'unknown';
      const now = waitsFor(lines ?? previews[processId]);
      return now === null || now === asked ? 'same' : 'changed';
    };
  }

  /** One write about a post: marks its row busy, settles it with the daemon's answer or its refusal. */
  async function act(p: Post, method: string, payload: Record<string, unknown>, answer?: { id: string; input: PostAnswerInput; uploads: readonly string[]; lost: () => void }): Promise<string | null> {
    const key = `post:${p.id}`;
    if (rowStatus[key]?.busy) return null;
    setRow(key, { busy: true, error: null });
    // Kept on the user's computer while the host is away, under the id the live answer has: one that arrived all the same is given once.
    const keep = async (tried: boolean): Promise<string | null> => {
      const unsaid = (!tried ? notSentAway : answer?.input.partial ? partNotSent : notConfirmed)(hostLabelOf(p.hostKey));
      // Files are on that host, and an answer kept here would arrive without them.
      const notKept = answer && !answer.uploads.length && keepsAnswerTo(p) ? await given.give(answerToGive(p, answer.input, answer.id, postHeadline(p))) : unsaid;
      // Not kept, but tried before: that try may have arrived.
      return settleInput(key, notKept && tried ? unsaid : notKept);
    };
    if (isOffline(p.hostKey)) return keep(false);
    const outcome = await transport.request<{ post?: unknown; notice?: unknown; said?: unknown }>(method, {
      ...(p.sessionManagerId ? { sessionManagerId: p.sessionManagerId } : {}),
      ...payload
    });
    if (stoppedStore) return null;
    if (!outcome.ok) {
      // Not its host's word: the host did not answer, or it went meanwhile and the computer's own daemon spoke for it.
      if (p.hostKey !== LOCAL && answer && (hostDidNotAnswer(outcome.error) || isOffline(p.hostKey))) return keep(!neverLeft(outcome.error));
      const p2 = outcome.error.payload && typeof outcome.error.payload === 'object' ? (outcome.error.payload as Record<string, unknown>) : null;
      if (typeof p2?.code === 'string' && (SETTLED_ELSEWHERE.has(p2.code) || p2.code === POSTER_GONE)) {
        if (p2.code !== POSTER_GONE) answer?.lost();
        // First answer wins: it was settled elsewhere. Show the post as it now stands — no error on the row.
        const now = await transport.request<{ post?: unknown }>('post:get', {
          ...(p.sessionManagerId ? { sessionManagerId: p.sessionManagerId } : {}),
          id: p.id
        });
        if (stoppedStore) return null;
        if (now.ok && now.value.post) put(now.value.post, p.sessionManagerId || null);
        // An answer that lost is told of here when the post could not be read: nothing else would say it was not taken.
        const refused = p2.code === POSTER_GONE || (answer && !(now.ok && now.value.post)) ? outcome.error.message : null;
        // The closed post says it itself; an older host leaves it open, so the row has to.
        setRow(key, refused && (method === 'post:action' || (posts[p.id] ?? p).answerable) ? { busy: false, error: refused, endedAsk: { id: p.id, postedAt: p.postedAt } } : null);
        flushSync();
        return refused;
      }
      const said = answer && gotNoReply(outcome.error)
        ? (answer.input.partial ? partNotSent : notConfirmed)(hostLabelOf(p.hostKey)) : outcome.error.message;
      setRow(key, { busy: false, error: said });
      flushSync();
      return said;
    }
    // A daemon that does not say `cleared` answers, and echoes, no more than that it was read.
    if (payload.clear === true) markReadHere([p]);
    // The daemon answers with the post as it now stands; post:changed brings the same, whichever lands first.
    const updated = outcome.value.post ?? outcome.value.notice;
    if (updated) put(updated, p.sessionManagerId || null);
    setRow(key, null);
    if (method === 'post:action') sayAccepted(posts[p.id] ?? p, String(payload.actionId), outcome.value.said);
    flushSync();
    return null;
  }

  /** Whether the post is still the one that was shown: posted again in place since, it is news. */
  const isStillShown = (p: Post): boolean => !posts[p.id] || posts[p.id].postedAt === p.postedAt;
  const stillShown = (shown: readonly Post[]): string[] => shown.filter(isStillShown).map((p) => p.id);

  /** The row of an accepted press leaves Needs you at once, so the page says what came of it for a moment. */
  function sayAccepted(p: Post, actionId: string, said: unknown): void {
    const text = acceptedWord({ ...p, pressed: { actionId, at: '', ...(typeof said === 'string' ? { said } : {}) } });
    if (!text) return;
    clearTimeout(acceptedTimer);
    accepted = text;
    acceptedTimer = setTimeout(() => {
      accepted = null;
      flushSync();
    }, ACCEPTED_MS);
  }

  /** A post has left the queue: what only informed is gone, what asked is kept closed (the host's frames confirm it). */
  function dropDismissed(shown: readonly Post[]): void {
    const at = new Date(clock()).toISOString();
    const next = { ...posts };
    for (const id of stillShown(shown)) {
      setDraft(`post:${id}`, '');
      const p = next[id];
      if (!p) continue;
      questionFiles.over(postQuestion(p));
      if (asks(p)) next[id] = { ...p, dismissedAt: p.dismissedAt ?? at, state: p.state === 'open' ? 'dismissed' : p.state };
      else delete next[id];
    }
    posts = next;
  }

  /** Cleared questions leave Needs you with their host's word; its post:changed brings the same. */
  function markReadHere(shown: readonly Post[]): void {
    const at = new Date(clock()).toISOString();
    const next = { ...posts };
    for (const id of stillShown(shown)) if (next[id]) next[id] = asRead(next[id], at, true);
    posts = next;
  }

  /** An agent's ended turn was read: its row leaves (the daemon's next `process:activity` carries no outcome). */
  function dropOutcome(processId: string): void {
    const a = activity[processId];
    if (a?.outcome) activity = { ...activity, [processId]: { ...a, outcome: null } };
  }

  /** The route a terminal's daemon is reached by: a remote host's route id, else this computer's session manager. */
  const terminalRoute = (a: TerminalActivity): string | null => a.via ?? a.sessionManagerId ?? null;

  /**
   * Clears rows on their hosts: posts with one `post:dismiss` per host, questions that still wait with one `post:read`
   * (their agent hears nothing), ended turns with `process:settle-outcome` each, a waiting terminal's ask with
   * `process:set-attention` each. A row is dropped here only once its host took the clear; one that was refused keeps its
   * row, with the refusal on it. Resolves to the first refusal in words, or null.
   */
  async function clear(rows: readonly InboxRow[]): Promise<string | null> {
    // One asked anew while Undo was offered is not the one that was swiped away. Asked anew after this, its host leaves it (`versionsOf`).
    const todo = rows.filter((r) => dismissible(r) && !rowStatus[r.key]?.busy && (r.kind !== 'post' || isStillShown(r.post)));
    if (!todo.length) return null;
    for (const r of todo) setRow(r.key, { busy: true, error: null });
    flushSync();
    const byHost = new Map<string, { sessionManagerId: string; method: 'post:read' | 'post:dismiss'; closed: boolean; group: Array<Extract<InboxRow, { kind: 'post' }>> }>();
    const outcomes: Array<Extract<InboxRow, { kind: 'outcome' }>> = [];
    const asks: Array<Extract<InboxRow, { kind: 'terminal' }>> = [];
    for (const r of todo) {
      if (r.kind === 'post') {
        const { sessionManagerId } = r.post;
        const method = clearsByReading(r) ? 'post:read' : 'post:dismiss';
        // Shown as done: one that has asked again since, under the same id, is not dismissed with it.
        const closed = method === 'post:dismiss' && r.section === 'done';
        const key = `${method} ${closed} ${sessionManagerId}`;
        byHost.set(key, { sessionManagerId, method, closed, group: [...(byHost.get(key)?.group ?? []), r] });
      } else if (r.kind === 'outcome') outcomes.push(r);
      else if (r.kind === 'terminal') asks.push(r);
    }
    let refused: string | null = null;
    const settleRows = (group: readonly InboxRow[], error: string | null) => {
      for (const r of group) setRow(r.key, error ? { busy: false, error } : null);
      if (error) refused ??= error;
    };
    await Promise.all([
      ...[...byHost.values()].map(async ({ sessionManagerId, method, closed, group }) => {
        const ids = group.map((r) => r.post.id);
        // The ask as it is now: one that comes up while the host answers is not the one these rows showed.
        const waits = group.flatMap((r) => {
          const a = r.post.from.processId ? activity[r.post.from.processId] : undefined;
          const ask = method === 'post:read' ? waitOf(r.post, a) : null;
          return a && ask !== null ? [{ a, ask }] : [];
        });
        if (isOffline(group[0].post.hostKey)) return settleRows(group, notSentAway(hostLabelOf(group[0].post.hostKey)));
        const outcome = await transport.request<{ ids?: unknown }>(method, {
          ...(sessionManagerId ? { sessionManagerId } : {}),
          ids,
          ...versionsOf(group.map((r) => r.post)),
          ...(method === 'post:read' ? { clear: true } : {}),
          ...(closed ? { closed: true } : {})
        });
        if (stoppedStore) return;
        if (!outcome.ok) return settleRows(group, outcome.error.message);
        const shown = group.map((r) => r.post);
        if (method === 'post:read') markReadHere(shown);
        else {
          const gone = outcome.value?.ids;
          dropDismissed(closed && Array.isArray(gone) ? shown.filter((p) => gone.includes(p.id)) : shown);
        }
        // Refused, the terminal's wait stays, and gets its own row to clear.
        await Promise.all(waits.map(({ a, ask }) => setAttention(a, { clear: ask })));
        settleRows(group, null);
      }),
      ...outcomes.map(async (r) => {
        const route = terminalRoute(r.activity);
        const outcome = await transport.request('process:settle-outcome', {
          processId: r.activity.processId,
          // The outcome this phone showed: a turn that ended since is news, and is not settled with it.
          ...(r.activity.outcome ? { at: r.activity.outcome.at } : {}),
          ...(route ? { sessionManagerId: route } : {})
        });
        if (stoppedStore) return;
        if (!outcome.ok) return settleRows([r], outcome.error.message);
        dropOutcome(r.activity.processId);
        settleRows([r], null);
      }),
      ...asks.map(async (r) => {
        const ask = r.activity.attention?.ask ?? null;
        settleRows([r], ask === null ? ASK_NOT_NAMED : await setAttention(r.activity, { clear: ask }));
      })
    ]);
    if (!stoppedStore) flushSync();
    return refused;
  }

  /**
   * Clears a terminal's ask, or ignores it, on its daemon. The row changes with the daemon's own report, never here:
   * every window and phone then says the same. Resolves to the refusal in words, or null.
   */
  async function setAttention(a: TerminalActivity, what: { clear: number } | { ignored: boolean }): Promise<string | null> {
    if (isOffline(a.hostKey)) return notSentAway(hostLabelOf(a.hostKey));
    const route = terminalRoute(a);
    const outcome = await transport.request('process:set-attention', { processId: a.processId, ...what, ...(route ? { sessionManagerId: route } : {}) });
    if (outcome.ok) return null;
    return (outcome.error.payload as { code?: string } | undefined)?.code === 'unsupported' ? OLDER_SERVER : outcome.error.message;
  }

  /** Projected on read; a component holds it in a `$derived`, which caches it between changes. */
  function project(): MobileInbox {
    const hostList: InboxHost[] = [];
    for (const h of remote) {
      if (h.state !== 'offline') continue;
      hostList.push({
        sessionManagerId: h.sessionManagerId,
        hostKey: h.connectionKey,
        label: h.hostLabel,
        reachable: false,
        reason: h.why === 'needs-setup' && h.setup ? `needs setup: ${h.setup}` : OFFLINE_WORDS[h.why ?? 'unreachable'] ?? OFFLINE_WORDS.unreachable
      });
    }
    for (const [routing, reason] of Object.entries(stopped)) {
      hostList.push({ sessionManagerId: routing, hostKey: hosts.get(routing)?.key ?? null, label: hosts.get(routing)?.label ?? null, reachable: false, reason });
    }
    if (link === 'disconnected') {
      hostList.push({ sessionManagerId: null, hostKey: null, label: null, reachable: false, reason: 'The connection dropped. Reconnecting…' });
    }
    const built = buildMobileInbox({ posts: Object.values(posts).map((p) => withGiven(p, given)), activity: Object.values(activity), hosts: hostList, now, consents: Object.values(consents) });
    if (!pending.length && !leaving.length) return built;
    // A swiped-away row is gone from view while its Undo is offered.
    const hidden = pendingKeys();
    const keep = (rows: InboxRow[]) => rows.filter((r) => !hidden.has(r.key));
    return { ...built, needs: keep(built.needs), review: keep(built.review), done: keep(built.done), working: keep(built.working), noStatus: keep(built.noStatus), idle: keep(built.idle) };
  }

  /** The rows gone from view: their Undo is offered, or their host has yet to answer. */
  const pendingKeys = (): Set<string> =>
    new Set([...pending.flatMap((p) => { const held = pendingRows.get(p.key); return held ? held.rows.filter(held.still) : []; }), ...leaving].map((r) => r.key));

  /** Takes rows out of view and clears them on their hosts after `UNDO_MS`, those that are `still` what was taken. One Undo for all. */
  function holdClear(key: string, rows: readonly InboxRow[], text: string, still: (r: InboxRow) => boolean = () => true): void {
    pendingRows.set(key, { rows, still, timer: setTimeout(() => commitPending(key), UNDO_MS) });
    pending = [...pending, { key, text }];
    for (const r of rows) ownActs.mark(r.key);
    flushSync();
  }

  /** Redrawn under its id, or asking since: it says something the user has not seen. */
  function unchanged(r: InboxRow): boolean {
    const p = r.kind === 'post' ? posts[r.post.id] : undefined;
    return !!p && onlyInforms(p) && p.updatedAt === (r as Extract<InboxRow, { kind: 'post' }>).post.updatedAt;
  }

  /** Clears a swiped row once its Undo window has passed (or at once, when the store stops). */
  function commitPending(key: string): void {
    const held = pendingRows.get(key);
    if (!held) return;
    clearTimeout(held.timer);
    pendingRows.delete(key);
    pending = pending.filter((p) => p.key !== key);
    const going = held.rows.filter(held.still);
    leaving = [...leaving, ...going];
    // Each host by itself: one that is slow keeps nothing of the others out of view.
    const hostOf = (r: InboxRow) => (r.kind === 'post' ? r.post.sessionManagerId : null);
    for (const host of new Set(going.map(hostOf))) {
      const group = going.filter((r) => hostOf(r) === host);
      void clear(group).finally(() => {
        if (stoppedStore) return;
        leaving = leaving.filter((r) => !group.includes(r));
        flushSync();
      });
    }
    if (!stoppedStore) flushSync();
  }

  function pendingText(row: InboxRow): string {
    return row.kind === 'outcome' ? 'Marked as read' : 'Cleared';
  }

  /** The hosts the page cannot reach now, by key (their terminal cards say disconnected). */
  function unreachableKeys(): Set<string> {
    const out = new Set<string>();
    for (const h of remote) if (h.state === 'offline') out.add(h.connectionKey);
    if (link === 'disconnected') for (const a of Object.values(activity)) out.add(a.hostKey);
    return out;
  }

  /** Starts a shell in the project's folder and lists it; nothing opens. Null when this page is going away. */
  async function startTerminal(project: RunProject, shell?: string): Promise<{ processId: string } | { refused: string } | null> {
    const outcome = await transport.request<{ processId?: string; sessionManagerId?: string | null }>('process:spawnInProject', {
      project: project.key,
      ...(shell ? { shell } : {}),
      ...(project.via ? { sessionManagerId: project.via } : {})
    });
    if (stoppedStore) return null;
    if (!outcome.ok) return { refused: outcome.error.message };
    const processId = outcome.value.processId;
    if (!processId) return { refused: 'Your computer did not start the terminal.' };
    if (!activity[processId]) {
      const host: RowHost = project.via ? { key: project.hostKey, via: project.via } : THIS_COMPUTER;
      const row = parseActivity(
        { processId, sessionManagerId: outcome.value.sessionManagerId ?? null, state: 'idle', project: { key: project.key, name: project.name } },
        clock(),
        undefined,
        host
      );
      if (row) activity = { ...activity, [processId]: row };
    }
    return { processId };
  }

  /** False when it is not listed (it has ended): then nothing opens. */
  function openTerminal(processId: string): boolean {
    const row = activity[processId];
    if (!row) return false;
    opened = processId;
    openedAs = row;
    flushSync();
    return true;
  }

  const where = options.where ?? (() => opened ?? '');
  const promptCache = createPromptCacheStore();
  const run = createRunCommand({ start: (p) => startTerminal(p), where, open: openTerminal });

  return {
    /** What finished work shows for itself; listed while something holds it. */
    proofs,
    /** The terminal open in the terminal view, as the inbox last heard of it (null: the inbox is showing). */
    get opened(): TerminalActivity | null {
      return opened ? (activity[opened] ?? openedAs) : null;
    },
    /** It is still listed: `opened` is what is true now, not what was true when it was opened. */
    get openedListed(): boolean {
      return !!opened && !!activity[opened];
    },
    /** Opens a terminal's view (W5): a read-only watch of its screen, with typing where the server allows it. */
    /** Opens a terminal this phone lists. False when it lists no such terminal (it ended, or its host is not attached). */
    open(processId: string): boolean {
      return openTerminal(processId);
    },
    close(): void {
      opened = null;
      openedAs = null;
      flushSync();
    },
    /** The rows, section by section. */
    get inbox(): MobileInbox {
      return project();
    },
    /** Answers that wait on the user's computer for hosts that are away, and what became of them. */
    given,
    get link(): LinkStatus {
      return link;
    },
    /** Something has been listed (an empty inbox is then really empty, not still loading). */
    get listed(): boolean {
      return listed;
    },
    get listError(): string | null {
      return listError;
    },
    get now(): number {
      return now;
    },
    /** The remote hosts the web host watches, and whether each is online. */
    get remoteHosts(): readonly RemoteHost[] {
      return remote;
    },
    /** Where a terminal is shown, when a desktop shows it. */
    place(processId: string): TerminalPlace | undefined {
      return places[processId];
    },
    /**
     * Who a terminal's card is (`card-identity.ts`): its project and branch, its agent, its host / desktop / name, and
     * what tells it apart from a card that would read the same. Undefined for a terminal the phone does not hold.
     */
    look(processId: string): CardLook | undefined {
      return looks.get(processId);
    },
    /** Whether a card on this host names it (only when the cards span hosts, and never for this computer). */
    showsHost(hostKey: string | null | undefined): boolean {
      return showsHost(hostKey);
    },
    /** What answering a paused agent costs, when its host says that it does. */
    promptCache(agentId: string | null | undefined): PromptCacheRecord | undefined {
      return promptCache.of(agentId);
    },
    /** The open round with the questions of a backlog item's plan. */
    planRound(hostKey: string, itemId: string): Post | undefined {
      return planRoundOf(Object.values(posts), hostKey, itemId);
    },
    preview(processId: string): string[] | undefined {
      return previews[processId];
    },
    draft(key: string): string {
      return drafts[key] ?? '';
    },
    setDraft,
    rowStatus(key: string): RowStatus | undefined {
      const s = rowStatus[key];
      const now = s?.endedAsk && posts[s.endedAsk.id];
      return now && now.postedAt !== s?.endedAsk?.postedAt ? undefined : s;
    },
    /** A post as it stands now, by its id. */
    postOf(id: string): Post | undefined {
      return posts[id];
    },
    /** A post's page, from its host (`pages.ts`). */
    page(p: Post, onProgress?: PageProgress): Promise<PageResult> {
      return loadPostPage(p, p.sessionManagerId || null, 'post:get', (method, payload) => transport.request(method, payload), onProgress);
    },
    /** Answer a question: its options, its text, one of its surface's actions, or a program's round. Resolves to a refusal, or null. */
    async answer(p: Post, input: PostAnswerInput): Promise<string | null> {
      if (rowStatus[`post:${p.id}`]?.busy) return null;
      const id = mintGivenId();
      const on = fileQuestionOf(p);
      let settled = false;
      const give = async (uploads: readonly string[]) => ({ refused: await act(p, 'post:answer', {
        id: p.id,
        ...(input.choices?.length ? { choices: input.choices } : {}),
        ...(input.text?.trim() ? { text: input.text.trim() } : {}),
        ...(input.actionId ? { actionId: input.actionId } : {}),
        ...(input.values ? { values: input.values } : {}),
        ...(input.answers ? { answers: input.answers } : {}),
        ...(input.partial ? { partial: true } : {}),
        ...(uploads.length ? { files: uploads.map((uploadId) => ({ uploadId, ...(on ? { question: on } : {}) })) } : {}),
        // The version the user read: a question re-posted since is refused as superseded, never answered blind.
        ...(p.updatedAt && (!p.round || input.answers) ? { seen: p.updatedAt } : {}),
        ...(p.updatedAt && !p.round ? { answerId: id } : {})
      }, { id, input, uploads, lost: () => { settled = true; } }), settled });
      return (input.partial ? await give([]) : await questionFiles.send(postQuestion(p), give)).refused;
    },
    /** The files on a question that takes some; null for any other. The phone may attach them only with its Transfer files permission. */
    filesOf(p: Post): ChatAttachments | null {
      return takesFiles(p) ? questionFiles.of(postQuestion(p)) : null;
    },
    /** Whether consent cards can be answered from this page at all (the web host, with WebAuthn). */
    get canApprove(): boolean {
      return !!options.approvals;
    },
    /**
     * Answer a consent card: Face ID / a fingerprint, then the web host verifies and relays it. Must be called straight
     * from the tap. Resolves to a refusal in words, or null when the computer took the answer.
     */
    async answerConsent(card: ConsentCard, allow: boolean): Promise<string | null> {
      const key = consentKey(card);
      if (rowStatus[key]?.busy) return null;
      if (!options.approvals) return 'Answer this one on your computer.';
      setRow(key, { busy: true, error: null });
      flushSync();
      let error: string | null;
      try {
        error = await options.approvals.answer({ id: card.id, ownerProcessId: card.ownerProcessId, via: card.via }, allow);
      } catch {
        error = 'Your computer did not take the answer. Try again.';
      }
      if (stoppedStore) return error;
      if (error) setRow(key, { busy: false, error });
      else {
        setRow(key, null);
        const { [key]: _gone, ...rest } = consents;
        consents = rest;
      }
      flushSync();
      return error;
    },
    /**
     * The console prompts waiting on the user, from every host: each is the host notice its daemon posted (the shared
     * record), drawn as a form (`ConsolePromptCard`) in the inbox and above the terminals.
     */
    get consolePrompts(): Post[] {
      return Object.values(posts)
        .filter((p) => p.state === 'open' && !p.dismissedAt && promptIdOf(p) !== null)
        .sort((a, b) => a.createdAt.localeCompare(b.createdAt));
    },
    /** The device's scopes (Full terminal answers a shell's prompt). */
    deviceScopes(): Promise<readonly string[]> {
      return transport.scopes();
    },
    /** What a prompt notice's prompt asks, or how it ended. */
    async promptGet(p: Post): Promise<{ prompt: ConsolePromptWire | null; ended: ConsolePromptEnded | null; error: string | null }> {
      const promptId = promptIdOf(p);
      if (!promptId) return { prompt: null, ended: null, error: 'Not a prompt.' };
      const r = await transport.request<{ prompt?: unknown; ended?: unknown }>('prompt:get', {
        ...(p.sessionManagerId ? { sessionManagerId: p.sessionManagerId } : {}),
        promptId
      });
      if (!r.ok) return { prompt: null, ended: null, error: r.error.message };
      const e = r.value.ended && typeof r.value.ended === 'object' ? (r.value.ended as Record<string, unknown>) : null;
      return {
        prompt: parsePrompt(r.value.prompt),
        ended: e ? { outcome: String(e.outcome ?? ''), on: e.on === 'desktop' || e.on === 'web' ? e.on : null } : null,
        error: null
      };
    },
    /**
     * Answers a console prompt (or cancels it). A secret goes through Face ID / a fingerprint (`approvals.answerPrompt`),
     * anything else over the socket. Must be called straight from the tap. Resolves to a refusal in words, or null when
     * the computer took it; a prompt someone else answered first resolves to `{ settled }` with where.
     */
    async answerPrompt(p: Post, prompt: ConsolePromptWire, answer: PromptAnswer | 'cancel'): Promise<string | null> {
      const key = `post:${p.id}`;
      if (rowStatus[key]?.busy) return null;
      setRow(key, { busy: true, error: null });
      flushSync();
      const via = isRemoteRoute(p.sessionManagerId) ? p.sessionManagerId : null;
      let error: string | null = null;
      let code: string | null = null;
      if (answer !== 'cancel' && prompt.sensitive) {
        if (!options.approvals?.answerPrompt) error = 'Type this secret on your computer: this page cannot verify you.';
        else {
          try {
            error = await options.approvals.answerPrompt({ promptId: prompt.promptId, via }, answer);
          } catch {
            error = 'Your computer did not take the answer. Try again.';
          }
          if (error === 'Already answered elsewhere.') code = 'answered';
        }
      } else {
        const r = await transport.request('prompt:answer', {
          ...(p.sessionManagerId ? { sessionManagerId: p.sessionManagerId } : {}),
          promptId: prompt.promptId,
          ...(answer === 'cancel' ? { cancel: true } : answer)
        });
        if (!r.ok) {
          const payload = r.error.payload && typeof r.error.payload === 'object' ? (r.error.payload as Record<string, unknown>) : null;
          code = typeof payload?.code === 'string' ? payload.code : null;
          error = code === 'answered' ? r.error.message : promptRefusalWords(code, r.error.message);
        }
      }
      if (stoppedStore) return error;
      if (code === 'answered' || code === 'prompt-gone' || code === 'gone') {
        // First answer wins: it was settled elsewhere. Its notice leaves with the daemon's post:removed; say where.
        setRow(key, { busy: false, error: null, settled: error ?? 'This prompt is no longer waiting.' });
        flushSync();
        return null;
      }
      setRow(key, error ? { busy: false, error } : null);
      flushSync();
      return error;
    },
    /** What came of the last press on a notice's button, for the moment it is said; null otherwise. */
    get accepted(): string | null {
      return accepted;
    },
    /** Press one of a notice's own actions. */
    press(p: Post, actionId: string): Promise<string | null> {
      return act(p, 'post:action', { id: p.id, actionId, ...(p.updatedAt ? { seen: p.updatedAt } : {}) });
    },
    /** Clears one row from the inbox, on its host (it is gone in the desktop window too). Resolves to a refusal, or null. */
    dismiss(row: InboxRow): Promise<string | null> {
      return clear([row]);
    },
    /**
     * A swipe: the row leaves the view at once and is cleared on its host after `UNDO_MS`, unless `undoClear` takes
     * it back first. Every message can be swiped, a waiting question too (it leaves Needs you, unanswered).
     */
    swipeClear(row: InboxRow): void {
      if (!dismissible(row) || pendingRows.has(row.key) || rowStatus[row.key]?.busy) return;
      holdClear(row.key, [row], pendingText(row));
    },
    /** "Dismiss all": the rows that only want to be read, as one swipe with one Undo. The window's rule (`onlyInforms`). */
    dismissAll(rows: readonly InboxRow[]): void {
      const todo = rows.filter((r) => rowInforms(r) && !rowStatus[r.key]?.busy);
      if (todo.length) holdClear(`all:${todo[0].key}`, todo, `${todo.length} ${todo.length === 1 ? 'notice' : 'notices'} dismissed`, unchanged);
    },
    /** Undo a swipe still within its window: the row comes back, nothing was sent. */
    undoClear(key: string): void {
      const held = pendingRows.get(key);
      if (!held) return;
      clearTimeout(held.timer);
      pendingRows.delete(key);
      pending = pending.filter((p) => p.key !== key);
      for (const r of held.rows) ownActs.mark(r.key);
      flushSync();
    },
    /** Swiped rows within their Undo window, oldest first. */
    get pending(): readonly PendingClear[] {
      return pending;
    },
    /**
     * The rows about one project on one host (the project screen's Messages): what needs the user, the project's
     * notices read or not (as the desktop's project queue lists them), and what is done.
     */
    rowsForProject(projectKey: string, hostKey: string): InboxRow[] {
      const hidden = pendingKeys();
      return projectMessageRows(this.inbox, Object.values(posts), projectKey, hostKey).filter((r) => !hidden.has(r.key));
    },
    /**
     * The user looked at a project's Messages: its unread notices are read, on their host (`post:read`), so the
     * desktop's project count and every other window drop with the daemon's post:changed. Nothing is marked here:
     * the rows turn read when that frame arrives. Resolves to the first refusal, or null.
     */
    async readNotices(list: readonly Post[]): Promise<string | null> {
      const byRoute = new Map<string, string[]>();
      for (const p of list.filter((x) => x.readAt === null)) byRoute.set(p.sessionManagerId, [...(byRoute.get(p.sessionManagerId) ?? []), p.id]);
      let refused: string | null = null;
      for (const [sessionManagerId, ids] of byRoute) {
        const outcome = await transport.request('post:read', { ...(sessionManagerId ? { sessionManagerId } : {}), ids });
        if (!outcome.ok) refused ??= outcome.error.message;
      }
      return refused;
    },
    /** Every terminal on every host, grouped by host and project (the Terminals view). */
    get terminals(): HostGroup[] {
      return buildTerminalGroups({
        activity: Object.values(activity),
        projects: Object.values(projects),
        now,
        unreachable: unreachableKeys(),
        placeName: (id) => places[id]?.name
      });
    },
    /**
     * One project's summary in detail (`project:summary {hostKey, key}`, the observe scope): asked of that project's
     * host only, through the web host, which reaches each attached host itself — no routing id needed.
     */
    async projectSummary(project: { hostKey: string; key: string }): Promise<MobileSummary> {
      const outcome = await transport.request<unknown>('project:summary', { hostKey: project.hostKey, key: project.key },
        { timeoutMs: SUMMARY_TIMEOUT_MS });
      if (!outcome.ok) return { view: null, error: outcome.error.message };
      return summaryOf(outcome.value, project.hostKey, project.key);
    },
    /** The user's press on a choice of the question a terminal shows (`project:answerPrompt`, the respond scope). */
    pressChoice(at: { hostKey: string; processId: string }, promptId: string, choice: PromptChoice): Promise<PromptAnswerResult> {
      return answerPrompt((method, payload, options) => transport.request(method, payload, options), at, promptId, choice);
    },
    /** What waits unread for one terminal's agent, to show (`process:messages`, the observe scope). Takes nothing. */
    async loadMessages(a: Pick<TerminalActivity, 'processId' | 'via'>): Promise<{ ok: true; messages: WaitingMessage[] } | { ok: false; error: string }> {
      const outcome = await transport.request<{ messages?: unknown }>('process:messages', { processId: a.processId, ...(a.via ? { sessionManagerId: a.via } : {}) });
      return outcome.ok ? { ok: true, messages: readMessages(outcome.value.messages) } : { ok: false, error: outcome.error.message };
    },
    /** The terminal whose unread messages the sheet shows, as it is now; null when it is closed (or the terminal ended). */
    get messagesFor(): TerminalActivity | null {
      return messagesFor ? activity[messagesFor] ?? null : null;
    },
    showMessages(processId: string | null): void {
      messagesFor = processId;
    },
    /** The Windows shells a project's host can open now (`shell:list`); none on a host that is not WSL, or that cannot say. */
    async windowsShells(project: Pick<HostProject, 'via'>): Promise<WindowsShell[]> {
      const outcome = await transport.request<ShellListing>('shell:list', project.via ? { sessionManagerId: project.via } : {});
      return outcome.ok ? (outcome.value.windows?.shells ?? []).filter((s) => s.available) : [];
    },
    /**
     * "New terminal here": the user's shell in the project's folder on its host, started by that host's daemon
     * (`process:spawnInProject`; the Full terminal scope on the web host). Opens it. Resolves to a refusal, or null.
     * `shell` names one of the host's Windows shells (`windowsShells`) in place of the user's own.
     */
    async newTerminal(
      project: RunProject,
      shell?: string,
      /** Called as it comes up on the screen; not when the user went elsewhere meanwhile. */
      onOpen?: () => void
    ): Promise<string | null> {
      const before = where();
      const started = await startTerminal(project, shell);
      if (!started) return null;
      if ('refused' in started) return started.refused;
      // The user went elsewhere while a slow host started this one: that stays in front, with what is being typed
      // there. The new one is in the list.
      if (where() === before && openTerminal(started.processId)) onOpen?.();
      else flushSync();
      return null;
    },
    /** "Run a command": the line, where it runs, and a run that is starting. */
    run,
    /**
     * One tap from the inbox card into the terminal that asks: a menu's digit or `y`/`n` read from its prompt
     * preview (`quickAnswersFromLines`), sent as the phone's keys (`screen:input`, the respond scope). The session
     * server judges it exactly as from the terminal view: an agent's terminal only, never a secret prompt, never
     * beside an unsent line at the computer. Resolves to the refusal in words, or null.
     */
    async quickKeys(a: TerminalActivity, keys: string, rowKey: string): Promise<string | null> {
      const request: TypingRequest = {
        ...keysRequest({ processId: a.processId, sessionManagerId: a.via }, keys),
        words: quickAnswersFromLines(previews[a.processId]).find((q) => q.keys === keys)?.label,
        stillAsked: sameMoment(a)
      };
      return typeFrom(rowKey, () => sendTyping(transport, request));
    },
    /**
     * A quick reply ("continue", "yes", "stop" — the phone's settings) to an agent, as the user's own words at its
     * prompt: `msg:send`, typed now (a busy agent's TUI queues it itself), exactly as the terminal view's compose box sends it.
     */
    async quickReply(a: TerminalActivity, text: string, rowKey: string): Promise<string | null> {
      const line = text.trim();
      if (!line) return null;
      const request: TypingRequest = {
        ...messageRequest({ processId: a.processId, sessionManagerId: a.via }, line),
        stillAsked: sameMoment(a)
      };
      return typeFrom(rowKey, () => sendTyping(transport, request));
    },
    /** "Type anyway" on a card: repeats what was refused there, naming the window that has the terminal open. */
    async typeAnyway(rowKey: string): Promise<string | null> {
      const held = rowStatus[rowKey]?.held;
      return held ? typeFrom(rowKey, () => acceptHeld(transport, held)) : null;
    },
    /** Not typed after all: the refusal on a card goes. */
    dismissHeld(rowKey: string): void {
      if (rowStatus[rowKey]?.held) setRow(rowKey, null);
    },
    /** "Clear all": clears these rows (the Done section, `clearAllRows`) on their hosts. Resolves to the first refusal, or null. */
    clearAll(rows: readonly InboxRow[]): Promise<string | null> {
      return clear(rows.filter(clearsWithAll));
    },
    /** "Got it": a call to act the user has seen to. */
    markRead(p: Post): Promise<string | null> {
      return act(p, 'post:read', { ids: [p.id], clear: true, ...versionsOf([p]) });
    },
    /** What only the user can do elsewhere, and stands above everything until it is done. */
    get errands(): Post[] {
      return errandsUp(Object.values(posts));
    },
    /** The user did it, at a place that does not say so itself. */
    async errandDone(p: Post): Promise<string | null> {
      const key = `post:${p.id}`;
      if (rowStatus[key]?.busy) return null;
      if (isOffline(p.hostKey)) return notSentAway(hostLabelOf(p.hostKey));
      setRow(key, { busy: true, error: null });
      const outcome = await transport.request<{ ids?: unknown }>('post:dismiss', {
        ...(p.sessionManagerId ? { sessionManagerId: p.sessionManagerId } : {}), ids: [p.id], done: true, postedAt: p.postedAt
      });
      if (stoppedStore) return null;
      setRow(key, null);
      if (outcome.ok && Array.isArray(outcome.value.ids) && outcome.value.ids.includes(p.id)) dropDismissed([p]);
      flushSync();
      return outcome.ok ? null : outcome.error.message;
    },
    /** Puts away one that failed or ran out. */
    async errandDismiss(p: Post): Promise<string | null> {
      if (isOffline(p.hostKey)) return notSentAway(hostLabelOf(p.hostKey));
      const outcome = await transport.request<{ ids?: unknown }>('post:dismiss', { ...(p.sessionManagerId ? { sessionManagerId: p.sessionManagerId } : {}), ids: [p.id], ...versionsOf([p]) });
      if (stoppedStore) return null;
      // Not taken: another was posted in its place, and waits.
      if (outcome.ok && Array.isArray(outcome.value.ids) && outcome.value.ids.includes(p.id)) dropDismissed([p]);
      flushSync();
      return outcome.ok ? null : outcome.error.message;
    },
    /** Puts it off until a moment, or brings it back now (null). */
    snooze(p: Post, until: number | null): Promise<string | null> {
      return act(p, 'post:snooze', { ids: [p.id], until: until === null ? null : new Date(until).toISOString() });
    },
    /** Never raise this terminal's asks again, or raise them again. Resolves to the refusal, or null. */
    async ignore(a: TerminalActivity, ignored: boolean, rowKey?: string): Promise<string | null> {
      if (rowKey) setRow(rowKey, { busy: true, error: null });
      const refused = await setAttention(a, { ignored });
      if (stoppedStore) return refused;
      if (rowKey) setRow(rowKey, refused ? { busy: false, error: refused } : null);
      flushSync();
      return refused;
    },
    /** The terminals the user ignores, by name, so each can be turned back on. */
    get ignored(): TerminalActivity[] {
      return Object.values(activity).filter((a) => a.attention?.ignored).sort((x, y) => (x.processId < y.processId ? -1 : 1));
    },
    refresh,
    pollPreviews,
    start(): void {
      if (unsubs.length) return;
      stoppedStore = false;
      link = transport.linkStatus();
      unsubs = [
        transport.on<Stamped & Revisioned & { post?: unknown; notice?: unknown }>('post:changed', (p) => {
          if (fromHiddenHost(p) || !inOrder(p)) return;
          put(p.post ?? p.notice, stampOf(p));
          flushSync();
        }),
        // `{ ids, reason }` (W3-contract.md §3.5); a single `id` is read too.
        transport.on<Stamped & Revisioned & { id?: unknown; ids?: unknown }>('post:removed', (p) => {
          if (!fromHiddenHost(p) && !inOrder(p)) return;
          const ids = [...(Array.isArray(p.ids) ? p.ids : []), p.id].filter((id): id is string => typeof id === 'string' && id in posts);
          if (!ids.length) return;
          const rest = { ...posts };
          for (const id of ids) {
            if (rest[id]) questionFiles.over(postQuestion(rest[id]));
            delete rest[id];
            setDraft(`post:${id}`, '');
          }
          posts = rest;
          flushSync();
        }),
        transport.on<Parameters<typeof given.apply>[0]>('delivery:givenChanged', given.apply),
        // A console pointed at another machine: its card names the new one.
        transport.on<Pick<ListedDesktops, 'desktops'>>('desktop:changed', (p) => {
          const moved = (p.desktops ?? []).some((d) => (d.processes ?? []).some((row) => row.role === 'cli' && typeof row.id === 'string'
            && places[row.id]?.console && (row.console?.target ?? null) !== places[row.id].console!.target));
          if (moved) void listDesktops();
        }),
        transport.on('process:activity', onActivity),
        transport.on<Stamped & PromptCacheList>('process:promptCache', (p) => {
          if (!fromHiddenHost(p)) promptCache.apply(p);
        }),
        transport.on<Stamped & { project?: unknown }>('project:changed', (p) => {
          if (fromHiddenHost(p)) return;
          const host = rowHostOf(p);
          const parsed = parseProject(p.project, host.key, host.via);
          if (!parsed) return;
          projects = { ...projects, [`${parsed.hostKey}|${parsed.key}`]: parsed };
          flushSync();
        }),
        transport.on<Stamped & { key?: unknown }>('project:removed', (p) => {
          if (fromHiddenHost(p) || typeof p.key !== 'string') return;
          const k = `${rowHostOf(p).key}|${p.key}`;
          if (!(k in projects)) return;
          const { [k]: _gone, ...rest } = projects;
          projects = rest;
          flushSync();
        }),
        transport.on<Stamped & { surface?: unknown }>('surface:changed', onSurfaceChanged),
        transport.on<{ id?: unknown; ownerProcessId?: unknown }>('surface:removed', onSurfaceRemoved),
        transport.on<{ processId?: string }>('process:exited', (p) => {
          if (p.processId) forgetProcess(p.processId);
        }),
        // The remote hosts the web host watches (W3-contract.md §3.3): online ones are listed, offline ones dropped.
        transport.on<{ hosts?: unknown[] }>('hosts:changed', (p) => applyRemoteHosts(parseRemoteHosts(p))),
        transport.on<Stamped & { reason?: string }>('sm:daemon-stopped', (p) => {
          const routing = stampOf(p);
          if (!routing) return;
          stopped = { ...stopped, [routing]: p.reason ? `Its session server stopped (${p.reason}).` : 'Its session server stopped.' };
          flushSync();
        }),
        transport.onLink((status, reconnected) => {
          link = status;
          if (status !== 'connected') drops++;
          flushSync();
          // The backend may have forgotten this page's subscriptions: list again.
          if (status === 'connected' && reconnected) void refresh();
        })
      ];
      timers = [
        setInterval(() => {
          now = clock();
        }, CLOCK_TICK_MS),
        setInterval(() => void pollPreviews(), PREVIEW_INTERVAL_MS)
      ];
      void refresh();
    },
    stop(): void {
      // A swipe's Undo window ends with the page: what was swiped is cleared, as the user asked.
      for (const key of [...pendingRows.keys()]) commitPending(key);
      stoppedStore = true;
      for (const u of unsubs) u();
      unsubs = [];
      for (const t of timers) clearInterval(t);
      timers = [];
      clearTimeout(acceptedTimer);
      if (retry) clearTimeout(retry);
      retry = null;
      if (placesTimer) clearTimeout(placesTimer);
      for (const t of describeTimers.values()) clearTimeout(t);
      describeTimers.clear();
      placesTimer = null;
    }
  };
}

export type MobileInboxStore = ReturnType<typeof createMobileInbox>;
