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
import { errandsUp, planRoundOf, versionsOf, type Post, type PostAnswerInput } from '$lib/stores/post-model';
import { ACCEPTED_MS, acceptedWord } from '$lib/utils/post-answer';
import type { LinkStatus, MobileTransport } from './transport';
import { loadPostPage, type PageProgress, type PageResult } from '$lib/stores/pages';
import { answerToGive, createGivenList, gotNoReply, hostDidNotAnswer, keepsAnswerTo, mintGivenId, neverLeft, notConfirmed, notSentAway, partNotSent, withGiven } from '$lib/stores/given-list.svelte';
import { createInboxClears, type PendingClear } from './inbox-clears.svelte';
import { createInboxHosts, type RemoteHost, type Stamped } from './inbox-hosts.svelte';
import { createInboxPosts, type Revisioned } from './inbox-posts.svelte';
import { createInboxRows, type RowStatus } from './inbox-rows.svelte';
import { createInboxTerminals } from './inbox-terminals.svelte';
import { createPushedMeanwhile } from '$lib/utils/pushed-meanwhile';
import type { Approvals } from './approvals';
import type { ShellListing, WindowsShell } from '$lib/utils/windows-shells';
import { parsePrompt, promptIdOf, promptRefusalWords, type ConsolePromptEnded, type ConsolePromptWire, type PromptAnswer } from './console-prompt';
import { quickAnswersFromLines } from './screen-model';
import { acceptHeld, keysRequest, messageRequest, sendTyping, type TypingRequest } from './typing';
import { readMessages, type WaitingMessage } from '$lib/utils/unread-messages';
import { hostLabelOf } from '$lib/utils/host-name';
import type { CardLook } from './card-facts';
import { createProofs } from './proofs.svelte';
import { createRunCommand, type RunProject } from './run-command.svelte';
import { buildTerminalGroups, parseProject, parseProjects, type HostGroup, type HostProject } from './terminals-model';
import { createQuestionFiles, fileQuestionOf, postQuestion, takesFiles } from '$lib/utils/question-files';
import type { ChatAttachments } from '$lib/stores/chat-attachments.svelte';
import { holdUpdates } from './update-holds';
import { createPromptCacheStore, type PromptCacheList, type PromptCacheRecord } from '$lib/stores/prompt-cache.svelte';
import { answerPrompt, type PromptAnswerResult } from '$lib/utils/prompt-answer';
import type { PromptChoice } from '$lib/types/project-summary';
import { summaryOf, SUMMARY_TIMEOUT_MS, type MobileSummary } from './project-summary-model';
import {
  buildMobileInbox, projectMessageRows, consentKey, clearsWithAll, type InboxRow, parseConsent, postHeadline, type ConsentCard, isRemoteRoute, LOCAL_HOST,
  type InboxHost, type MobileInbox, type RowHost, type TerminalActivity
} from './inbox-model';

export { UNDO_MS } from './inbox-clears.svelte';
export type { RemoteHost } from './inbox-hosts.svelte';

export const PREVIEW_INTERVAL_MS = 3000;
/** While no host could be listed, try again this often (a backend that has no session yet gets one). */
export const LIST_RETRY_MS = 5000;
/** The clock "ago" and stall read: coarse on purpose, a phone glance does not need seconds. */
export const CLOCK_TICK_MS = 15_000;

/**
 * Refusals that say a post was settled before this answer reached its host (another window, the desktop, another
 * phone, a double tap): the row is re-read and shows how it ended, with no error on it. `poster-gone` is re-read too,
 * but it is a refusal: nobody got the answer, so what was typed is kept (`draft`) and the row says so.
 */
const SETTLED_ELSEWHERE = new Set(['answered', 'dismissed', 'withdrawn', 'expired']);
const POSTER_GONE = 'poster-gone';

export interface MobileInboxOptions {
  now?: () => number;
  /** Whether anyone can see the page: previews are not polled for nobody. */
  visible?: () => boolean;
  /** Answers consent cards with WebAuthn (the web host only); without it a consent card says to answer at the computer. */
  approvals?: (Pick<Approvals, 'answer'> & Partial<Pick<Approvals, 'answerPrompt'>>) | null;
  /** What is on the screen now, terminal, chat and sheet alike: a slow start opens only where it was asked for. */
  where?: () => string;
}

export function createMobileInbox(transport: MobileTransport, options: MobileInboxOptions = {}) {
  const clock = options.now ?? (() => Date.now());
  const visible = options.visible ?? (() => typeof document === 'undefined' || document.visibilityState !== 'hidden');

  /** Answers on the user's computer, waiting for hosts that are away. */
  const given = createGivenList((method, payload) => transport.request(method, payload));
  const proofs = createProofs(transport);
  /** Open consent questions, by `consentKey`. */
  let consents = $state<Record<string, ConsentCard>>({});
  let link = $state<LinkStatus>('connecting');
  /** Hosts whose daemon announced it stopped: routing id → reason. */
  let stopped = $state<Record<string, string>>({});
  let now = $state(clock());
  /** The terminal open in the terminal view (W5), by process id; null = the inbox. */
  let opened = $state<string | null>(null);
  /** The terminal whose unread messages are on screen. */
  let messagesFor = $state<string | null>(null);
  /** The opened terminal as it was when opened: a terminal that leaves the listing (it ended) keeps its view. */
  let openedAs: TerminalActivity | null = null;
  /** Projects each host's daemon knows (`project:list` / `project:changed`), by `<hostKey>|<key>`. */
  let projects = $state<Record<string, HostProject>>({});

  const hosts = createInboxHosts({ gone: dropHost, online: listRemote });
  /** The files on questions, sent with their answers. */
  const questionFiles = createQuestionFiles((method, payload, opts) => transport.request(method, payload, opts), (q) => {
    const via = hosts.listVia.get(q.hostKey) ?? (q.hostKey === LOCAL_HOST ? null : q.sessionManagerId);
    return via ? { sessionManagerId: via } : {};
  }, holdUpdates);

  const { fromHiddenHost, rowHostOf, rowHostVia, stampOf, isOffline } = hosts;
  const rows = createInboxRows(() => stoppedStore);
  const posts = createInboxPosts({ transport, hosts, rows, questionFiles, clock, stopped: () => stoppedStore });
  const terminals = createInboxTerminals({
    transport, hosts, clock, visible, stopped: () => stoppedStore, describe: (routing) => void listActivity(routing)
  });
  const clears = createInboxClears({ transport, hosts, marks: rows, posts, terminals, stopped: () => stoppedStore });

  let unsubs: Array<() => void> = [];
  let timers: Array<ReturnType<typeof setInterval>> = [];
  let retry: ReturnType<typeof setTimeout> | null = null;
  let stoppedStore = false;

  /** Consents announced while a listing of them was out, by `consentKey`. */
  const meanwhile = createPushedMeanwhile();

  /**
   * What is true now on one host. The surface and project listings are asked for what they subscribe this backend to;
   * their rows reach the inbox as posts.
   */
  function listActivity(routing: string | null = null): Promise<void> {
    const via = routing ? { sessionManagerId: routing } : {};
    const host = rowHostVia(routing);
    void listConsents(via, host);
    void listProjects(via, host);
    void transport.request<PromptCacheList>('process:promptCaches', via).then((r) => {
      if (!stoppedStore && r.ok) promptCache.listed(host.key, r.value);
    });
    return terminals.list(via, host);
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
    void terminals.listDesktops();
    void listRemoteHosts();
    for (const routing of hosts.listVia.values()) void listActivity(routing);
    if (retry) {
      clearTimeout(retry);
      retry = null;
    }
    const results = await Promise.all([...hosts.listVia.values()].map((routing) => posts.listHost(routing)));
    if (!stoppedStore && !results.some(Boolean)) retry = setTimeout(() => void refresh(), LIST_RETRY_MS);
  }

  /** `hosts:list`: the remote hosts the web host watches. A backend without them (the dev server) answers nothing. */
  async function listRemoteHosts(): Promise<void> {
    const outcome = await transport.request<{ hosts?: unknown[] }>('hosts:list', {});
    if (stoppedStore || !outcome.ok) return;
    hosts.apply(outcome.value);
  }

  /** Everything a host came online with: its posts, its terminals, its surfaces and projects (each subscribes). */
  function listRemote(routing: string): void {
    void posts.listHost(routing);
    void listActivity(routing);
  }

  /**
   * A host that is not online any more: what it last said is not shown as if it were current. Its open questions stay when it
   * is only `away`: an answer to one waits on the user's computer for it (`given`).
   */
  function dropHost(key: string, away = false): void {
    const keptConsents: Record<string, ConsentCard> = {};
    for (const [k, c] of Object.entries(consents)) if (c.hostKey !== key) keptConsents[k] = c;
    const keptProjects: Record<string, HostProject> = {};
    for (const [k, p] of Object.entries(projects)) if (p.hostKey !== key) keptProjects[k] = p;
    promptCache.forgetHost(key);
    projects = keptProjects;
    posts.dropHost(key, away);
    terminals.dropHost(key);
    consents = keptConsents;
  }

  let accepted = $state<string | null>(null);
  let acceptedTimer: ReturnType<typeof setTimeout> | undefined;

  /** One write about a post: marks its row busy, settles it with the daemon's answer or its refusal. */
  async function act(p: Post, method: string, payload: Record<string, unknown>, answer?: { id: string; input: PostAnswerInput; uploads: readonly string[]; lost: () => void }): Promise<string | null> {
    const key = `post:${p.id}`;
    if (rows.status(key)?.busy) return null;
    rows.setRow(key, { busy: true, error: null });
    // Kept on the user's computer while the host is away, under the id the live answer has: one that arrived all the same is given once.
    const keep = async (tried: boolean): Promise<string | null> => {
      const unsaid = (!tried ? notSentAway : answer?.input.partial ? partNotSent : notConfirmed)(hostLabelOf(p.hostKey));
      // Files are on that host, and an answer kept here would arrive without them.
      const notKept = answer && !answer.uploads.length && keepsAnswerTo(p) ? await given.give(answerToGive(p, answer.input, answer.id, postHeadline(p))) : unsaid;
      // Not kept, but tried before: that try may have arrived.
      return rows.settleInput(key, notKept && tried ? unsaid : notKept);
    };
    if (isOffline(p.hostKey)) return keep(false);
    const outcome = await transport.request<{ post?: unknown; notice?: unknown; said?: unknown }>(method, {
      ...(p.sessionManagerId ? { sessionManagerId: p.sessionManagerId } : {}),
      ...payload
    });
    if (stoppedStore) return null;
    if (!outcome.ok) {
      // Not its host's word: the host did not answer, or it went meanwhile and the computer's own daemon spoke for it.
      if (p.hostKey !== LOCAL_HOST && answer && (hostDidNotAnswer(outcome.error) || isOffline(p.hostKey))) return keep(!neverLeft(outcome.error));
      const p2 = outcome.error.payload && typeof outcome.error.payload === 'object' ? (outcome.error.payload as Record<string, unknown>) : null;
      if (typeof p2?.code === 'string' && (SETTLED_ELSEWHERE.has(p2.code) || p2.code === POSTER_GONE)) {
        if (p2.code !== POSTER_GONE) answer?.lost();
        // First answer wins: it was settled elsewhere. Show the post as it now stands — no error on the row.
        const now = await transport.request<{ post?: unknown }>('post:get', {
          ...(p.sessionManagerId ? { sessionManagerId: p.sessionManagerId } : {}),
          id: p.id
        });
        if (stoppedStore) return null;
        if (now.ok && now.value.post) posts.put(now.value.post, p.sessionManagerId || null);
        // An answer that lost is told of here when the post could not be read: nothing else would say it was not taken.
        const refused = p2.code === POSTER_GONE || (answer && !(now.ok && now.value.post)) ? outcome.error.message : null;
        // The closed post says it itself; an older host leaves it open, so the row has to.
        rows.setRow(key, refused && (method === 'post:action' || (posts.all[p.id] ?? p).answerable) ? { busy: false, error: refused, endedAsk: { id: p.id, postedAt: p.postedAt } } : null);
        flushSync();
        return refused;
      }
      const said = answer && gotNoReply(outcome.error)
        ? (answer.input.partial ? partNotSent : notConfirmed)(hostLabelOf(p.hostKey)) : outcome.error.message;
      rows.setRow(key, { busy: false, error: said });
      flushSync();
      return said;
    }
    // A daemon that does not say `cleared` answers, and echoes, no more than that it was read.
    if (payload.clear === true) posts.markReadHere([p]);
    // The daemon answers with the post as it now stands; post:changed brings the same, whichever lands first.
    const updated = outcome.value.post ?? outcome.value.notice;
    if (updated) posts.put(updated, p.sessionManagerId || null);
    rows.setRow(key, null);
    if (method === 'post:action') sayAccepted(posts.all[p.id] ?? p, String(payload.actionId), outcome.value.said);
    flushSync();
    return null;
  }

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

  /** Projected on read; a component holds it in a `$derived`, which caches it between changes. */
  function project(): MobileInbox {
    const hostList: InboxHost[] = [];
    hostList.push(...hosts.offline());
    for (const [routing, reason] of Object.entries(stopped)) {
      hostList.push({ sessionManagerId: routing, hostKey: hosts.hosts.get(routing)?.key ?? null, label: hosts.hosts.get(routing)?.label ?? null, reachable: false, reason });
    }
    if (link === 'disconnected') {
      hostList.push({ sessionManagerId: null, hostKey: null, label: null, reachable: false, reason: 'The connection dropped. Reconnecting…' });
    }
    const built = buildMobileInbox({ posts: Object.values(posts.all).map((p) => withGiven(p, given)), activity: Object.values(terminals.activity), hosts: hostList, now, consents: Object.values(consents) });
    // A swiped-away row is gone from view while its Undo is offered.
    const hidden = clears.pendingKeys();
    if (!hidden.size) return built;
    const keep = (rows: InboxRow[]) => rows.filter((r) => !hidden.has(r.key));
    return { ...built, needs: keep(built.needs), review: keep(built.review), done: keep(built.done), working: keep(built.working), noStatus: keep(built.noStatus), idle: keep(built.idle) };
  }

  /** The hosts the page cannot reach now, by key (their terminal cards say disconnected). */
  function unreachableKeys(): Set<string> {
    const out = new Set<string>();
    for (const h of hosts.remote) if (h.state === 'offline') out.add(h.connectionKey);
    if (link === 'disconnected') for (const a of Object.values(terminals.activity)) out.add(a.hostKey);
    return out;
  }

  /** False when it is not listed (it has ended): then nothing opens. */
  function openTerminal(processId: string): boolean {
    const row = terminals.activity[processId];
    if (!row) return false;
    opened = processId;
    openedAs = row;
    flushSync();
    return true;
  }

  const where = options.where ?? (() => opened ?? '');
  const promptCache = createPromptCacheStore();
  const run = createRunCommand({ start: (p) => terminals.start(p), where, open: openTerminal });

  return {
    /** What finished work shows for itself; listed while something holds it. */
    proofs,
    /** The terminal open in the terminal view, as the inbox last heard of it (null: the inbox is showing). */
    get opened(): TerminalActivity | null {
      return opened ? (terminals.activity[opened] ?? openedAs) : null;
    },
    /** It is still listed: `opened` is what is true now, not what was true when it was opened. */
    get openedListed(): boolean {
      return !!opened && !!terminals.activity[opened];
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
      return posts.listed;
    },
    get listError(): string | null {
      return posts.listError;
    },
    get now(): number {
      return now;
    },
    /** The remote hosts the web host watches, and whether each is online. */
    get remoteHosts(): readonly RemoteHost[] {
      return hosts.remote;
    },
    /** Where a terminal is shown, when a desktop shows it. */
    place(processId: string): ReturnType<typeof terminals.place> {
      return terminals.place(processId);
    },
    /**
     * Who a terminal's card is (`card-identity.ts`): its project and branch, its agent, its host / desktop / name, and
     * what tells it apart from a card that would read the same. Undefined for a terminal the phone does not hold.
     */
    look(processId: string): CardLook | undefined {
      return terminals.look(processId);
    },
    /** Whether a card on this host names it (only when the cards span hosts, and never for this computer). */
    showsHost(hostKey: string | null | undefined): boolean {
      return terminals.showsHost(hostKey);
    },
    /** What answering a paused agent costs, when its host says that it does. */
    promptCache(agentId: string | null | undefined): PromptCacheRecord | undefined {
      return promptCache.of(agentId);
    },
    /** The open round with the questions of a backlog item's plan. */
    planRound(hostKey: string, itemId: string): Post | undefined {
      return planRoundOf(Object.values(posts.all), hostKey, itemId);
    },
    preview(processId: string): string[] | undefined {
      return terminals.previews[processId];
    },
    draft(key: string): string {
      return rows.draft(key);
    },
    setDraft: rows.setDraft,
    rowStatus(key: string): RowStatus | undefined {
      const s = rows.status(key);
      const now = s?.endedAsk && posts.all[s.endedAsk.id];
      return now && now.postedAt !== s?.endedAsk?.postedAt ? undefined : s;
    },
    /** A post as it stands now, by its id. */
    postOf(id: string): Post | undefined {
      return posts.all[id];
    },
    /** A post's page, from its host (`pages.ts`). */
    page(p: Post, onProgress?: PageProgress): Promise<PageResult> {
      return loadPostPage(p, p.sessionManagerId || null, 'post:get', (method, payload) => transport.request(method, payload), onProgress);
    },
    /** Answer a question: its options, its text, one of its surface's actions, or a program's round. Resolves to a refusal, or null. */
    async answer(p: Post, input: PostAnswerInput): Promise<string | null> {
      if (rows.status(`post:${p.id}`)?.busy) return null;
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
      if (rows.status(key)?.busy) return null;
      if (!options.approvals) return 'Answer this one on your computer.';
      rows.setRow(key, { busy: true, error: null });
      flushSync();
      let error: string | null;
      try {
        error = await options.approvals.answer({ id: card.id, ownerProcessId: card.ownerProcessId, via: card.via }, allow);
      } catch {
        error = 'Your computer did not take the answer. Try again.';
      }
      if (stoppedStore) return error;
      if (error) rows.setRow(key, { busy: false, error });
      else {
        rows.setRow(key, null);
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
      return Object.values(posts.all)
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
      if (rows.status(key)?.busy) return null;
      rows.setRow(key, { busy: true, error: null });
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
        rows.setRow(key, { busy: false, error: null, settled: error ?? 'This prompt is no longer waiting.' });
        flushSync();
        return null;
      }
      rows.setRow(key, error ? { busy: false, error } : null);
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
      return clears.clear([row]);
    },
    /**
     * The rows about one project on one host (the project screen's Messages): what needs the user, the project's
     * notices read or not (as the desktop's project queue lists them), and what is done.
     */
    rowsForProject(projectKey: string, hostKey: string): InboxRow[] {
      const hidden = clears.pendingKeys();
      return projectMessageRows(this.inbox, Object.values(posts.all), projectKey, hostKey).filter((r) => !hidden.has(r.key));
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
        activity: Object.values(terminals.activity),
        projects: Object.values(projects),
        now,
        unreachable: unreachableKeys(),
        placeName: (id) => terminals.place(id)?.name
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
      return messagesFor ? terminals.activity[messagesFor] ?? null : null;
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
      const started = await terminals.start(project, shell);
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
        words: quickAnswersFromLines(terminals.previews[a.processId]).find((q) => q.keys === keys)?.label,
        stillAsked: terminals.sameMoment(a)
      };
      return rows.typeFrom(rowKey, () => sendTyping(transport, request));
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
        stillAsked: terminals.sameMoment(a)
      };
      return rows.typeFrom(rowKey, () => sendTyping(transport, request));
    },
    /** "Type anyway" on a card: repeats what was refused there, naming the window that has the terminal open. */
    async typeAnyway(rowKey: string): Promise<string | null> {
      const held = rows.status(rowKey)?.held;
      return held ? rows.typeFrom(rowKey, () => acceptHeld(transport, held)) : null;
    },
    /** Not typed after all: the refusal on a card goes. */
    dismissHeld(rowKey: string): void {
      if (rows.status(rowKey)?.held) rows.setRow(rowKey, null);
    },
    swipeClear: clears.swipeClear,
    dismissAll: clears.dismissAll,
    undoClear: clears.undoClear,
    /** Swiped rows within their Undo window, oldest first. */
    get pending(): readonly PendingClear[] {
      return clears.pending;
    },
    /** "Clear all": clears these rows (the Done section, `clearAllRows`) on their hosts. Resolves to the first refusal, or null. */
    clearAll(rows: readonly InboxRow[]): Promise<string | null> {
      return clears.clear(rows.filter(clearsWithAll));
    },
    /** "Got it": a call to act the user has seen to. */
    markRead(p: Post): Promise<string | null> {
      return act(p, 'post:read', { ids: [p.id], clear: true, ...versionsOf([p]) });
    },
    /** What only the user can do elsewhere, and stands above everything until it is done. */
    get errands(): Post[] {
      return errandsUp(Object.values(posts.all));
    },
    /** The user did it, at a place that does not say so itself. */
    async errandDone(p: Post): Promise<string | null> {
      const key = `post:${p.id}`;
      if (rows.status(key)?.busy) return null;
      if (isOffline(p.hostKey)) return notSentAway(hostLabelOf(p.hostKey));
      rows.setRow(key, { busy: true, error: null });
      const outcome = await transport.request<{ ids?: unknown }>('post:dismiss', {
        ...(p.sessionManagerId ? { sessionManagerId: p.sessionManagerId } : {}), ids: [p.id], done: true, postedAt: p.postedAt
      });
      if (stoppedStore) return null;
      rows.setRow(key, null);
      if (outcome.ok && Array.isArray(outcome.value.ids) && outcome.value.ids.includes(p.id)) posts.dropDismissed([p]);
      flushSync();
      return outcome.ok ? null : outcome.error.message;
    },
    /** Puts away one that failed or ran out. */
    async errandDismiss(p: Post): Promise<string | null> {
      if (isOffline(p.hostKey)) return notSentAway(hostLabelOf(p.hostKey));
      const outcome = await transport.request<{ ids?: unknown }>('post:dismiss', { ...(p.sessionManagerId ? { sessionManagerId: p.sessionManagerId } : {}), ids: [p.id], ...versionsOf([p]) });
      if (stoppedStore) return null;
      // Not taken: another was posted in its place, and waits.
      if (outcome.ok && Array.isArray(outcome.value.ids) && outcome.value.ids.includes(p.id)) posts.dropDismissed([p]);
      flushSync();
      return outcome.ok ? null : outcome.error.message;
    },
    /** Puts it off until a moment, or brings it back now (null). */
    snooze(p: Post, until: number | null): Promise<string | null> {
      return act(p, 'post:snooze', { ids: [p.id], until: until === null ? null : new Date(until).toISOString() });
    },
    /** Never raise this terminal's asks again, or raise them again. Resolves to the refusal, or null. */
    async ignore(a: TerminalActivity, ignored: boolean, rowKey?: string): Promise<string | null> {
      if (rowKey) rows.setRow(rowKey, { busy: true, error: null });
      const refused = await terminals.setAttention(a, { ignored });
      if (stoppedStore) return refused;
      if (rowKey) rows.setRow(rowKey, refused ? { busy: false, error: refused } : null);
      flushSync();
      return refused;
    },
    /** The terminals the user ignores, by name, so each can be turned back on. */
    get ignored(): TerminalActivity[] {
      return Object.values(terminals.activity).filter((a) => a.attention?.ignored).sort((x, y) => (x.processId < y.processId ? -1 : 1));
    },
    refresh,
    pollPreviews: terminals.pollPreviews,
    start(): void {
      if (unsubs.length) return;
      stoppedStore = false;
      link = transport.linkStatus();
      unsubs = [
        transport.on<Stamped & Revisioned & { post?: unknown; notice?: unknown }>('post:changed', (p) => {
          if (fromHiddenHost(p) || !posts.inOrder(p)) return;
          posts.put(p.post ?? p.notice, stampOf(p));
          flushSync();
        }),
        // `{ ids, reason }` (W3-contract.md §3.5); a single `id` is read too.
        transport.on<Stamped & Revisioned & { id?: unknown; ids?: unknown }>('post:removed', (p) => {
          if (!fromHiddenHost(p) && !posts.inOrder(p)) return;
          const ids = [...(Array.isArray(p.ids) ? p.ids : []), p.id].filter((id): id is string => typeof id === 'string' && id in posts.all);
          if (!ids.length) return;
          posts.remove(ids);
          flushSync();
        }),
        transport.on<Parameters<typeof given.apply>[0]>('delivery:givenChanged', given.apply),
        // A console pointed at another machine: its card names the new one.
        transport.on('desktop:changed', terminals.desktopChanged),
        transport.on('process:activity', terminals.apply),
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
          if (p.processId) terminals.forget(p.processId);
        }),
        // The remote hosts the web host watches (W3-contract.md §3.3): online ones are listed, offline ones dropped.
        transport.on<{ hosts?: unknown[] }>('hosts:changed', (p) => hosts.apply(p)),
        transport.on<Stamped & { reason?: string }>('sm:daemon-stopped', (p) => {
          const routing = stampOf(p);
          if (!routing) return;
          stopped = { ...stopped, [routing]: p.reason ? `Its session server stopped (${p.reason}).` : 'Its session server stopped.' };
          flushSync();
        }),
        transport.onLink((status, reconnected) => {
          link = status;
          if (status !== 'connected') terminals.linkLost();
          flushSync();
          // The backend may have forgotten this page's subscriptions: list again.
          if (status === 'connected' && reconnected) void refresh();
        })
      ];
      timers = [
        setInterval(() => {
          now = clock();
        }, CLOCK_TICK_MS),
        setInterval(() => void terminals.pollPreviews(), PREVIEW_INTERVAL_MS)
      ];
      void refresh();
    },
    stop(): void {
      // A swipe's Undo window ends with the page: what was swiped is cleared, as the user asked.
      clears.commitAll();
      stoppedStore = true;
      for (const u of unsubs) u();
      unsubs = [];
      for (const t of timers) clearInterval(t);
      timers = [];
      clearTimeout(acceptedTimer);
      if (retry) clearTimeout(retry);
      retry = null;
      terminals.stop();
    }
  };
}

export type MobileInboxStore = ReturnType<typeof createMobileInbox>;
