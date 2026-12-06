/**
 * The phone's inbox store: what the host pushed, held per record, projected by `buildMobileInbox`.
 *
 * Reads only what DESIGN.md gives the observe scope — posts (`post:list` subscribes this page to
 * `post:changed` / `post:removed`), terminal activity (`process:listActivity` for what is true now, then
 * `process:activity` as it changes, turn outcomes included), and the redacted prompt lines of a terminal that is waiting
 * (`process:preview`, polled only for those rows, only while the page is visible). Writes only answers
 * (respond scope): `post:answer` for a question or a surface the agent waits on, `post:action` / `post:read`
 * for a call to act. It never connects a session, attaches a terminal or touches a desktop.
 *
 * The daemon owns every answer; nothing here is persisted. A reload (or a phone that slept) re-lists.
 */
import { flushSync } from 'svelte';
import { parsePost, type Post, type PostAnswerInput } from '$lib/stores/post-model';
import type { RpcOutcome } from '$lib/stores/rpc';
import type { LinkStatus, MobileTransport } from './transport';
import { buildMobileInbox, parseActivity, type InboxHost, type MobileInbox, type TerminalActivity } from './inbox-model';

export const PREVIEW_INTERVAL_MS = 3000;
export const PREVIEW_LINES = 4;
/** While no host could be listed, try again this often (a backend that has no session yet gets one). */
export const LIST_RETRY_MS = 5000;
/** The clock "ago" and stall read: coarse on purpose, a phone glance does not need seconds. */
export const CLOCK_TICK_MS = 15_000;

export interface RowStatus {
  busy: boolean;
  error: string | null;
}

interface HostRecord {
  key: string;
  label: string | null;
}

interface PostListReply {
  sessionManagerId?: string | null;
  posts?: unknown[];
}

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
  desktop: string;
}

interface ListedDesktops {
  status?: string;
  desktops?: Array<{
    name?: unknown;
    detachedAt?: unknown;
    processes?: Array<{ id?: unknown; name?: unknown; daemonProcessId?: unknown }>;
    attachments?: Array<{ id?: unknown; kind?: unknown; command?: unknown }>;
  }>;
}

/** How soon a terminal nobody has named sends the desktops to be listed again (a burst is one listing). */
export const PLACES_DEBOUNCE_MS = 2000;

interface Stamped {
  sessionId?: string;
  sessionManagerId?: string;
}

const LOCAL = 'local';

export interface MobileInboxOptions {
  now?: () => number;
  /** Whether anyone can see the page: previews are not polled for nobody. */
  visible?: () => boolean;
}

export function createMobileInbox(transport: MobileTransport, options: MobileInboxOptions = {}) {
  const clock = options.now ?? (() => Date.now());
  const visible = options.visible ?? (() => typeof document === 'undefined' || document.visibilityState !== 'hidden');

  let posts = $state<Record<string, Post>>({});
  let activity = $state<Record<string, TerminalActivity>>({});
  let previews = $state<Record<string, string[]>>({});
  let link = $state<LinkStatus>('connecting');
  /** Hosts whose daemon announced it stopped: routing id → reason. */
  let stopped = $state<Record<string, string>>({});
  /** The last listing failed and nothing has been listed since: why. */
  let listError = $state<string | null>(null);
  let listed = $state(false);
  let rowStatus = $state<Record<string, RowStatus>>({});
  let now = $state(clock());
  /** Daemon process id → where it is shown (`desktop:list`: a read; no row is written). */
  let places = $state<Record<string, TerminalPlace>>({});
  let placesTimer: ReturnType<typeof setTimeout> | null = null;

  /** Session manager id → the host it reaches, learned from `sm:connected` (absent: this computer). */
  const hosts = new Map<string, HostRecord>();
  /** One routing id per host to list posts through; `null` is the backend's default host. */
  const listVia = new Map<string, string | null>([[LOCAL, null]]);

  let unsubs: Array<() => void> = [];
  let timers: Array<ReturnType<typeof setInterval>> = [];
  let retry: ReturnType<typeof setTimeout> | null = null;
  let previewInFlight = false;
  let stoppedStore = false;

  const hostKeyOf = (sessionManagerId: string | null | undefined): string =>
    (sessionManagerId && hosts.get(sessionManagerId)?.key) || LOCAL;
  const stampOf = (p: Stamped): string | null => p.sessionManagerId ?? p.sessionId ?? null;

  function put(raw: unknown, sessionManagerId: string | null): void {
    const p = parsePost(raw, hostKeyOf(sessionManagerId), sessionManagerId ?? '');
    if (!p) return;
    const prior = posts[p.id];
    // A late frame never undoes a newer one.
    if (prior && prior.updatedAt > p.updatedAt) return;
    posts = { ...posts, [p.id]: p };
  }

  async function listHost(routing: string | null): Promise<boolean> {
    const outcome = await transport.request<PostListReply>('post:list', routing ? { sessionManagerId: routing } : {});
    if (stoppedStore) return false;
    if (!outcome.ok) {
      listError = outcome.error.message;
      flushSync();
      return false;
    }
    const via = outcome.value.sessionManagerId ?? routing;
    const host = hostKeyOf(via);
    // The host's set, replaced: a post missing from a fresh listing is gone.
    const kept: Record<string, Post> = {};
    for (const [id, p] of Object.entries(posts)) if (p.hostKey !== host) kept[id] = p;
    posts = kept;
    for (const raw of outcome.value.posts ?? []) put(raw, via);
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
        const place = { name: str(p.name), desktop };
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
  async function listActivity(): Promise<void> {
    void transport.request('surface:list', {});
    void transport.request('project:list', {});
    const asked = activity;
    const outcome = await transport.request<ActivityListReply>('process:listActivity', {});
    if (stoppedStore || !outcome.ok) return;
    const at = clock();
    const listedRows: Record<string, TerminalActivity> = {};
    for (const raw of outcome.value.processes ?? []) {
      const id = raw && typeof raw === 'object' ? (raw as { processId?: unknown }).processId : undefined;
      if (typeof id !== 'string') continue;
      const row = parseActivity(raw, at, activity[id]);
      if (row && row.state !== 'unknown') listedRows[id] = row;
    }
    const next: Record<string, TerminalActivity> = {};
    for (const [id, current] of Object.entries(activity)) {
      // A push that landed while the listing was out is newer than it; one from before the listing yields to it.
      if (current !== asked[id]) next[id] = current;
    }
    for (const [id, row] of Object.entries(listedRows)) {
      if (id in next) continue;
      // The listing carries no turn outcome, title or agent: what a push already said is kept.
      const prior = activity[id];
      next[id] = prior ? { ...row, outcome: row.outcome ?? prior.outcome, title: row.title ?? prior.title, agent: row.agent ?? prior.agent } : row;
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

  async function refresh(): Promise<void> {
    void listDesktops();
    void listActivity();
    if (retry) {
      clearTimeout(retry);
      retry = null;
    }
    const results = await Promise.all([...listVia.values()].map((routing) => listHost(routing)));
    if (!stoppedStore && !results.some(Boolean)) retry = setTimeout(() => void refresh(), LIST_RETRY_MS);
  }

  function onActivity(raw: unknown): void {
    const id = raw && typeof raw === 'object' ? (raw as { processId?: unknown }).processId : undefined;
    if (typeof id !== 'string') return;
    const next = parseActivity(raw, clock(), activity[id]);
    if (!next || (next.state === 'unknown' && !next.outcome)) {
      forgetProcess(id);
      return;
    }
    activity = { ...activity, [id]: next };
    flushSync();
    if (!(id in places)) placeSoon(id);
    if (next.state === 'needs-input') void pollPreviews();
  }

  function forgetProcess(id: string): void {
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
      const sm = a.sessionManagerId ?? '';
      bySm.set(sm, [...(bySm.get(sm) ?? []), a.processId]);
    }
    return bySm;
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
          const outcome: RpcOutcome<PreviewReply> = await transport.request<PreviewReply>(
            'process:preview',
            { processIds: ids, ...(sm ? { sessionManagerId: sm } : {}) },
            { timeoutMs: 5000 }
          );
          // No preview (an older daemon, a refusal) is not a broken terminal: the row shows its evidence.
          if (!outcome.ok) return;
          const got = outcome.value.result?.previews ?? outcome.value.previews ?? {};
          for (const [id, p] of Object.entries(got)) {
            if (Array.isArray(p?.lines)) fresh[id] = (p.lines as unknown[]).filter((l): l is string => typeof l === 'string').slice(-PREVIEW_LINES);
          }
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

  function setRow(key: string, status: RowStatus | null): void {
    if (status) rowStatus = { ...rowStatus, [key]: status };
    else {
      const { [key]: _gone, ...rest } = rowStatus;
      rowStatus = rest;
    }
  }

  /** One write about a post: marks its row busy, settles it with the daemon's answer or its refusal. */
  async function act(p: Post, method: string, payload: Record<string, unknown>): Promise<string | null> {
    const key = `post:${p.id}`;
    if (rowStatus[key]?.busy) return null;
    setRow(key, { busy: true, error: null });
    const outcome = await transport.request<{ post?: unknown; notice?: unknown }>(method, {
      ...(p.sessionManagerId ? { sessionManagerId: p.sessionManagerId } : {}),
      ...payload
    });
    if (stoppedStore) return null;
    if (!outcome.ok) {
      setRow(key, { busy: false, error: outcome.error.message });
      flushSync();
      return outcome.error.message;
    }
    // The daemon answers with the post as it now stands; post:changed brings the same, whichever lands first.
    const updated = outcome.value.post ?? outcome.value.notice;
    if (updated) put(updated, p.sessionManagerId || null);
    setRow(key, null);
    flushSync();
    return null;
  }

  /** Projected on read; a component holds it in a `$derived`, which caches it between changes. */
  function project(): MobileInbox {
    const hostList: InboxHost[] = [];
    for (const [routing, reason] of Object.entries(stopped)) {
      hostList.push({ sessionManagerId: routing, hostKey: hosts.get(routing)?.key ?? null, label: hosts.get(routing)?.label ?? null, reachable: false, reason });
    }
    if (link === 'disconnected') {
      hostList.push({ sessionManagerId: null, hostKey: null, label: null, reachable: false, reason: 'The connection dropped. Reconnecting…' });
    }
    return buildMobileInbox({ posts: Object.values(posts), activity: Object.values(activity), hosts: hostList, now });
  }

  return {
    /** The rows, section by section. */
    get inbox(): MobileInbox {
      return project();
    },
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
    /** Where a terminal is shown, when a desktop shows it. */
    place(processId: string): TerminalPlace | undefined {
      return places[processId];
    },
    preview(processId: string): string[] | undefined {
      return previews[processId];
    },
    rowStatus(key: string): RowStatus | undefined {
      return rowStatus[key];
    },
    /** Answer a question: its options, its text, or one of its surface's actions. Resolves to a refusal, or null. */
    answer(p: Post, input: PostAnswerInput): Promise<string | null> {
      return act(p, 'post:answer', {
        id: p.id,
        ...(input.choices?.length ? { choices: input.choices } : {}),
        ...(input.text?.trim() ? { text: input.text.trim() } : {}),
        ...(input.actionId ? { actionId: input.actionId } : {})
      });
    },
    /** Press one of a notice's own actions. */
    press(p: Post, actionId: string): Promise<string | null> {
      return act(p, 'post:action', { id: p.id, actionId });
    },
    /** "Got it": a call to act the user has seen to. */
    markRead(p: Post): Promise<string | null> {
      return act(p, 'post:read', { ids: [p.id] });
    },
    refresh,
    pollPreviews,
    start(): void {
      if (unsubs.length) return;
      stoppedStore = false;
      link = transport.linkStatus();
      unsubs = [
        transport.on<Stamped & { post?: unknown; notice?: unknown }>('post:changed', (p) => {
          put(p.post ?? p.notice, stampOf(p));
          flushSync();
        }),
        // `{ ids, reason }` (W3-contract.md §3.5); a single `id` is read too.
        transport.on<Stamped & { id?: unknown; ids?: unknown }>('post:removed', (p) => {
          const ids = [...(Array.isArray(p.ids) ? p.ids : []), p.id].filter((id): id is string => typeof id === 'string' && id in posts);
          if (!ids.length) return;
          const rest = { ...posts };
          for (const id of ids) delete rest[id];
          posts = rest;
          flushSync();
        }),
        transport.on('process:activity', onActivity),
        transport.on<{ processId?: string }>('process:exited', (p) => {
          if (p.processId) forgetProcess(p.processId);
        }),
        // A host the backend connected (any window's doing): learn its name, and list it if it is new.
        transport.on<{ sessionManagerId?: string; connectionKey?: string | null; hostLabel?: string | null }>('sm:connected', (p) => {
          if (!p.sessionManagerId) return;
          const key = p.connectionKey || LOCAL;
          hosts.set(p.sessionManagerId, { key, label: p.hostLabel ?? null });
          if (p.sessionManagerId in stopped) {
            const { [p.sessionManagerId]: _back, ...rest } = stopped;
            stopped = rest;
          }
          if (!listVia.has(key) || (key === LOCAL && !listed)) {
            listVia.set(key, p.sessionManagerId);
            void listHost(p.sessionManagerId);
          }
          flushSync();
        }),
        transport.on<Stamped & { reason?: string }>('sm:daemon-stopped', (p) => {
          const routing = stampOf(p);
          if (!routing) return;
          stopped = { ...stopped, [routing]: p.reason ? `Its session server stopped (${p.reason}).` : 'Its session server stopped.' };
          flushSync();
        }),
        transport.onLink((status, reconnected) => {
          link = status;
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
      stoppedStore = true;
      for (const u of unsubs) u();
      unsubs = [];
      for (const t of timers) clearInterval(t);
      timers = [];
      if (retry) clearTimeout(retry);
      retry = null;
      if (placesTimer) clearTimeout(placesTimer);
      placesTimer = null;
    }
  };
}

export type MobileInboxStore = ReturnType<typeof createMobileInbox>;
