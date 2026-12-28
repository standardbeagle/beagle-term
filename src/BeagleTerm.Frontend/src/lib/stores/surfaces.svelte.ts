/**
 * Surfaces (docs/features/surfaces.md): what programs in this window's terminals asked BeagleTerm
 * to show beside them — a pinned note, a plan to approve, a table, a chart, a form, a frame.
 *
 * The daemon owns them (`surface.*`); this store mirrors each connected host's set. For every
 * host link (host-links.svelte.ts) it asks `surface:list`, which also subscribes this window to `surface:changed` /
 * `surface:removed` for that host, so a reconnect re-reads rather than trusting what it held.
 * Keyed by the id the host is reached by, owner process and the emitter's id: two hosts' process ids never
 * collide here even if their spellings do.
 */
import { createPushedMeanwhile } from '$lib/utils/pushed-meanwhile';
import { flushSync } from 'svelte';
import { on } from './messages';
import { hostKeyOfRoute, hostLinks } from './host-links.svelte';
import { tryRequest } from './rpc';
import { ownActs, surfaceAskedAs } from '$lib/utils/question-hold.svelte';
import { gotNoReply, notConfirmed, notSentAway, partNotSent } from './given-list.svelte';
import { surfaceKey } from '$lib/utils/surface-key';
import { surfaceQuestion, type FileQuestion, type Given } from '$lib/utils/question-files';
import { questionFiles } from './question-files';
import { parseAboutTerminal, type AboutTerminal } from './post-model';
import type { RepoIdentity } from '$lib/types';

export type SurfaceKind = 'markdown' | 'table' | 'chart' | 'form' | 'list' | 'progress' | 'frame' | 'command';
/** A program may also ask for `overlay`, from when questions opened over the window: it lands in the panel. */
export type SurfacePlacement = 'inline' | 'pinned' | 'panel';
export type SurfaceState = 'fresh' | 'stale' | 'closed';

export interface SurfaceEffect {
  type: 'event' | 'open' | 'command';
  target?: string | null;
  command?: string | null;
}

export interface SurfaceAction {
  id: string;
  label: string;
  key?: string | null;
  style?: 'primary' | 'danger' | null;
  effect: SurfaceEffect;
}

export interface Surface {
  id: string;
  ownerProcessId: string;
  emitter?: { processId?: string; name?: string; paneId?: string | null };
  carrier?: string;
  kind: SurfaceKind;
  title?: string | null;
  placement: SurfacePlacement;
  data: Record<string, unknown>;
  actions: SurfaceAction[];
  state: SurfaceState;
  seq: number;
  updatedAt?: string;
  /**
   * Set by the daemon when its emitter waits on the user's answer (a review panel): `pending` is
   * listed under Needs you and its project; `submitted` has been answered and archived, and leaves
   * the strip until the emitter publishes it again. Absent for anything nobody is waiting on.
   */
  review?: SurfaceReview;
  /**
   * A published widget (`bctl widget publish`, `surface.publish`): its data was validated and
   * rebuilt by the daemon — a table's rows are `{id?, status?, cells}` — and it stays, ended, after its
   * publisher exits. Republishing the same name replaces it in place.
   */
  published?: boolean;
  /** A program waits for the rows the user ticks in this table (docs/features/tbl.md). The daemon decides the state. */
  pick?: SurfacePick;
  /** The button the user pressed, kept by the daemon until the surface asks something else: the answer was given. */
  chosen?: { actionId: string; at?: string };
  /** The terminal it is about, when its emitter named one. */
  terminal?: AboutTerminal | null;
  /** Why its emitter keeps it after the answer; without a reason the daemon closes an answered page by itself. */
  keep?: string;
  /** Which host's daemon holds it. Stamped here, never by the daemon. */
  sessionManagerId: string;
}

export interface SurfacePick {
  id: string;
  state: 'waiting' | 'returned' | 'cancelled';
  /** The ids of the rows that went back, once they have. */
  rows: string[];
}

/** The carrier of a table made at the user's own prompt: it opens beside the terminal, never over it. */
export const PROMPT_CARRIER = 'prompt';

/** The session server's Allow / Deny questions (`UserConsent.IdPrefix`): `beagle-consent-<n>`, by the carrier no program can claim. */
export const CONSENT_PREFIX = 'beagle-consent-';
export function isConsentQuestion(s: Pick<Surface, 'id' | 'carrier' | 'state'>): boolean {
  return s.carrier === 'daemon' && s.id.startsWith(CONSENT_PREFIX) && s.state !== 'closed';
}

export interface SurfaceReview {
  state: 'pending' | 'submitted';
  /** When the emitter started waiting (ISO). */
  since: string;
  /** Where its terminal was then: the project it is listed under. */
  cwd?: string | null;
  repo?: RepoIdentity | null;
}

function parseReview(raw: unknown): SurfaceReview | undefined {
  if (!raw || typeof raw !== 'object') return undefined;
  const r = raw as Record<string, unknown>;
  if ((r.state !== 'pending' && r.state !== 'submitted') || typeof r.since !== 'string') return undefined;
  return {
    state: r.state,
    since: r.since,
    cwd: typeof r.cwd === 'string' ? r.cwd : null,
    repo: r.repo && typeof r.repo === 'object' ? (r.repo as RepoIdentity) : null
  };
}

function parsePick(raw: unknown): SurfacePick | undefined {
  if (!raw || typeof raw !== 'object') return undefined;
  const p = raw as Record<string, unknown>;
  if (typeof p.id !== 'string' || (p.state !== 'waiting' && p.state !== 'returned' && p.state !== 'cancelled')) return undefined;
  return { id: p.id, state: p.state, rows: Array.isArray(p.rows) ? p.rows.filter((r): r is string => typeof r === 'string') : [] };
}

function parseChosen(raw: unknown): Surface['chosen'] {
  const r = raw && typeof raw === 'object' ? (raw as Record<string, unknown>) : {};
  if (typeof r.actionId !== 'string') return undefined;
  return { actionId: r.actionId, ...(typeof r.at === 'string' ? { at: r.at } : {}) };
}

const KINDS = new Set<SurfaceKind>(['markdown', 'table', 'chart', 'form', 'list', 'progress', 'frame']);
const PLACEMENTS = new Set<SurfacePlacement>(['inline', 'pinned', 'panel']);

/** A page open for days could hear many hosts; this bounds what one window holds. */
export const MAX_SURFACES = 256;

export { surfaceKey };

/** A wire record made safe to hold, or null when it is not one. */
export function parseSurface(raw: unknown, sessionManagerId: string): Surface | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.id !== 'string' || typeof r.ownerProcessId !== 'string') return null;
  if (!KINDS.has(r.kind as SurfaceKind)) return null;
  const placement = PLACEMENTS.has(r.placement as SurfacePlacement) ? (r.placement as SurfacePlacement) : 'panel';
  const state: SurfaceState = r.state === 'stale' || r.state === 'closed' ? r.state : 'fresh';
  const data = r.data && typeof r.data === 'object' && !Array.isArray(r.data) ? (r.data as Record<string, unknown>) : {};
  const actions = Array.isArray(r.actions)
    ? (r.actions as unknown[]).flatMap((a): SurfaceAction[] => {
        if (!a || typeof a !== 'object') return [];
        const x = a as Record<string, unknown>;
        if (typeof x.id !== 'string' || typeof x.label !== 'string') return [];
        const e = (x.effect ?? {}) as Record<string, unknown>;
        const type = e.type === 'open' || e.type === 'command' ? e.type : 'event';
        return [{
          id: x.id,
          label: x.label,
          key: typeof x.key === 'string' ? x.key : null,
          style: x.style === 'primary' || x.style === 'danger' ? x.style : null,
          effect: {
            type,
            target: typeof e.target === 'string' ? e.target : null,
            command: typeof e.command === 'string' ? e.command : null
          }
        }];
      })
    : [];
  return {
    id: r.id,
    ownerProcessId: r.ownerProcessId,
    emitter: (r.emitter as Surface['emitter']) ?? undefined,
    carrier: typeof r.carrier === 'string' ? r.carrier : undefined,
    kind: r.kind as SurfaceKind,
    title: typeof r.title === 'string' ? r.title : null,
    placement,
    data,
    actions,
    state,
    seq: typeof r.seq === 'number' ? r.seq : 0,
    updatedAt: typeof r.updatedAt === 'string' ? r.updatedAt : undefined,
    review: parseReview(r.review),
    chosen: parseChosen(r.chosen),
    ...(typeof r.keep === 'string' && r.keep ? { keep: r.keep } : {}),
    published: r.published === true,
    pick: parsePick(r.pick),
    terminal: parseAboutTerminal(r.terminal),
    sessionManagerId
  };
}

interface ChangedPayload { surface?: unknown; sessionId?: string; sessionManagerId?: string }
interface RemovedPayload { ownerProcessId?: string; id?: string; reason?: string; sessionId?: string; sessionManagerId?: string }
interface ListResult { surfaces?: unknown[]; sessionManagerId?: string }

/** The daemon's refusal reason, which the relay passes on as `code`. */
export function refusalCode(payload: unknown): string | undefined {
  const code = payload && typeof payload === 'object' ? (payload as { code?: unknown }).code : undefined;
  return typeof code === 'string' ? code : undefined;
}

/** A refusal that says the question was already settled — answered elsewhere, or ended — not that this failed. */
export function settledElsewhere(payload: unknown): boolean {
  const code = refusalCode(payload);
  return code === 'answered' || code === 'expired';
}

function hostOf(p: { sessionId?: string; sessionManagerId?: string }): string | undefined {
  return p.sessionManagerId ?? p.sessionId;
}

/**
 * One surface once, should two routes to a host each have brought it. Owner ids are daemon-minted GUIDs, so the owner and id name the surface; the newest copy wins.
 */
function distinct(list: Surface[]): Surface[] {
  const seen = new Map<string, Surface>();
  for (const s of list) {
    const k = `${s.ownerProcessId}\u001f${s.id}`;
    const prior = seen.get(k);
    if (!prior || s.seq > prior.seq) seen.set(k, s);
  }
  return [...seen.values()];
}

/**
 * Answers a surface that is a post's question; null for any other. `settled`: the question had ended before. `shownAs`: it is
 * answered as its surface and shown as its post, which is what the user's own press is known by.
 */
export type SurfaceAnswerer = (s: Surface, actionId: string, values: Record<string, unknown> | undefined, uploads: readonly string[]) =>
  Promise<Given> | { shownAs: string } | null;

/** The question the files attached to a surface are for. */
export const fileQuestionOfSurface = (s: Surface): FileQuestion => surfaceQuestion(s, hostKeyOfRoute(s.sessionManagerId) ?? s.sessionManagerId);

function createSurfacesStore() {
  let byKey = $state<Record<string, Surface>>({});
  let answerer: SurfaceAnswerer | null = null;
  let isAsked: ((s: Surface) => boolean) | null = null;
  let unsubs: Array<() => void> = [];

  /** A listing may be from before a frame that came while it was out. */
  const meanwhile = createPushedMeanwhile();

  function put(s: Surface) {
    const key = surfaceKey(s.sessionManagerId, s.ownerProcessId, s.id);
    const prior = byKey[key];
    if (prior && prior.seq > s.seq) return; // a late frame never undoes a newer one
    // A question a program waits on is always held; the daemon has 16 open at most.
    if (!prior && !isConsentQuestion(s) && Object.keys(byKey).length >= MAX_SURFACES) return;
    byKey = { ...byKey, [key]: s };
  }

  /**
   * Gives up the files on pages that are gone. Not while another route still shows the page, nor while its question stays open as
   * its post, for the agent to come back to: the post says when that is over.
   */
  function giveUpFiles(gone: readonly Surface[]) {
    if (!gone.length) return;
    const here = new Set(Object.values(byKey).filter((s) => s.state !== 'closed').map((s) => fileQuestionOfSurface(s)).map((q) => `${q.hostKey}\u001f${q.for}`));
    for (const s of gone) {
      const q = fileQuestionOfSurface(s);
      if (!here.has(`${q.hostKey}\u001f${q.for}`) && !isAsked?.(s)) questionFiles.over(q);
    }
  }

  function changed(p: ChangedPayload) {
    const host = hostOf(p);
    if (!host) return;
    const s = parseSurface(p.surface, host);
    if (!s) return;
    meanwhile.heard(surfaceKey(host, s.ownerProcessId, s.id));
    put(s);
    // Its terminal ended and the page stays to be read: it takes no answer any more.
    if (s.state === 'closed') giveUpFiles([s]);
    flushSync();
  }

  function removed(p: RemovedPayload) {
    const host = hostOf(p);
    if (!host || !p.ownerProcessId || !p.id) return;
    const key = surfaceKey(host, p.ownerProcessId, p.id);
    meanwhile.heard(key);
    if (!(key in byKey)) return;
    const { [key]: _gone, ...rest } = byKey;
    byKey = rest;
    if (p.reason === 'owner-exited') giveUpFiles([_gone]);
    else questionFiles.over(fileQuestionOfSurface(_gone));
    flushSync();
  }

  /** Replaces a host's set with what its daemon listed, less what was `pushed` since it was asked. */
  function replaceHost(host: string, list: unknown[], pushed: ReadonlySet<string>) {
    const kept: Record<string, Surface> = {};
    const before: Surface[] = [];
    for (const [k, v] of Object.entries(byKey)) {
      if (v.sessionManagerId !== host || pushed.has(k)) kept[k] = v;
      else before.push(v);
    }
    byKey = kept;
    for (const raw of list) {
      const s = parseSurface(raw, host);
      if (s && !pushed.has(surfaceKey(host, s.ownerProcessId, s.id))) put(s);
    }
    giveUpFiles(before);
    flushSync();
  }

  function forgetHost(host: string) {
    const kept: Record<string, Surface> = {};
    let dropped = false;
    for (const [k, v] of Object.entries(byKey)) {
      if (v.sessionManagerId === host) dropped = true;
      else kept[k] = v;
    }
    if (!dropped) return;
    byKey = kept;
    flushSync();
  }

  /**
   * The question `s` showed was settled before this window's answer got there (first answer wins): no error. One the user
   * reviews stays, as answered: its post shows what was said, and where. Any other goes, as the daemon's surface.removed
   * says. A frame that came since is the daemon's own word and stands: the question may have been asked again.
   */
  function settleCopy(s: Surface) {
    const key = surfaceKey(s.sessionManagerId, s.ownerProcessId, s.id);
    const held = byKey[key];
    if (!held || held.seq !== s.seq) return;
    if (!held.review) return removed({ sessionManagerId: s.sessionManagerId, ownerProcessId: s.ownerProcessId, id: s.id });
    byKey = { ...byKey, [key]: { ...held, review: { ...held.review, state: 'submitted' } } };
    flushSync();
  }

  async function act(s: Surface, actionId: string, values: Record<string, unknown> | undefined,
    opts: { partial?: boolean; change?: boolean } | undefined, uploads: readonly string[]): Promise<Given> {
    const given = opts?.partial ? null : answerer?.(s, actionId, values, uploads);
    if (given && !('shownAs' in given)) {
      const done = await given;
      if (done.settled) settleCopy(s);
      return done;
    }
    // A tab on the host keeps its cards here while the connection is gone: nothing is tried, so nothing can have arrived.
    const host = hostKeyOfRoute(s.sessionManagerId);
    if (host && hostLinks.isAway(host)) return { refused: notSentAway('its computer') };
    const pressed = opts?.partial ? [] : [surfaceAskedAs(s), ...(given ? [given.shownAs] : [])];
    for (const as of pressed) ownActs.mark(as);
    const outcome = await tryRequest('surface:action', {
      sessionManagerId: s.sessionManagerId, ownerProcessId: s.ownerProcessId, id: s.id, actionId,
      ...(values ? { values } : {}),
      ...(uploads.length ? { files: uploads.map((uploadId) => ({ uploadId })) } : {}),
      // Part of an answer still being sent (an interview's upload): it does not complete the review.
      ...(opts?.partial ? { partial: true } : {}),
      // The user changes the answer they gave here: without it the daemon refuses a second press.
      ...(opts?.change ? { change: true } : {})
    });
    if (outcome.ok) return { refused: null };
    if (settledElsewhere(outcome.error.payload)) {
      settleCopy(s);
      return { refused: null, settled: true };
    }
    // Pressed already, here or in another window: nothing went out twice, and the card shows what was chosen.
    if (refusalCode(outcome.error.payload) === 'answer-given'
      && byKey[surfaceKey(s.sessionManagerId, s.ownerProcessId, s.id)]?.chosen?.actionId === actionId) return { refused: null, settled: true };
    for (const as of pressed) ownActs.undo(as);
    if (!gotNoReply(outcome.error)) return { refused: outcome.error.message };
    return { refused: opts?.partial ? partNotSent('its computer') : notConfirmed('Its computer') };
  }

  async function refresh(sessionManagerId: string): Promise<void> {
    const answered = meanwhile.asking();
    const outcome = await tryRequest<ListResult>('surface:list', { sessionManagerId });
    const pushed = answered();
    // A host without surfaces (an older daemon) simply has none: not an error to show.
    if (outcome.ok) replaceHost(sessionManagerId, outcome.value.surfaces ?? [], pushed);
  }

  return {
    /**
     * Every surface a process posted, oldest first. A surface's owner is the DAEMON's process id (what
     * the program sees as BEAGLE_PROCESS_ID). A desktop process has its own layout id, so a caller
     * holding one passes the daemon ids behind it too: a terminal tile's `daemonProcessId`, and each
     * live terminal running inside a console (a `/tile pwsh`, claude run from a PowerShell prompt).
     * Matching on the layout id alone drew nothing for any of those.
     */
    forProcess(processId: string | null | undefined, placement?: SurfacePlacement,
      also?: string | null | readonly (string | null | undefined)[],
      opts?: { includeAnswered?: boolean }): Surface[] {
      const owners = new Set([processId, ...(Array.isArray(also) ? also : [also])].filter((x): x is string => !!x));
      if (owners.size === 0) return [];
      // An answered review has left the strip for its project's archive (the daemon decided it).
      // `includeAnswered` keeps it, for a caller that says "sent, waiting" about it (an interview).
      return distinct(Object.values(byKey)
        .filter((s) => owners.has(s.ownerProcessId) && (!placement || s.placement === placement)
          && (opts?.includeAnswered || s.review?.state !== 'submitted')))
        .sort((a, b) => a.seq - b.seq);
    },
    get all(): Surface[] {
      return distinct(Object.values(byKey)).sort((a, b) => a.seq - b.seq);
    },
    get(sessionManagerId: string, ownerProcessId: string, id: string): Surface | undefined {
      return byKey[surfaceKey(sessionManagerId, ownerProcessId, id)];
    },

    /** The user pressed an event action or submitted a form. Resolves to the refusal text, or null. */
    async act(s: Surface, actionId: string, values?: Record<string, unknown>,
      opts?: { partial?: boolean; change?: boolean }): Promise<string | null> {
      const { refused } = opts?.partial ? await act(s, actionId, values, opts, [])
        : await questionFiles.send(fileQuestionOfSurface(s), (uploads) => act(s, actionId, values, opts, uploads));
      return refused;
    },
    /** The user pressed "Use ticked rows". Resolves to the refusal text, or null. */
    async usePick(s: Surface, rows: readonly string[]): Promise<string | null> {
      if (!s.pick) return null;
      const host = hostKeyOfRoute(s.sessionManagerId);
      if (host && hostLinks.isAway(host)) return notSentAway('its computer');
      const outcome = await tryRequest('surface:usePick', {
        sessionManagerId: s.sessionManagerId, ownerProcessId: s.ownerProcessId, id: s.id, pickId: s.pick.id, rows: [...rows]
      });
      if (outcome.ok) return null;
      return gotNoReply(outcome.error) ? notConfirmed('Its computer') : outcome.error.message;
    },
    /** The user closed it. The emitter is told (a "dismissed" event). */
    async dismiss(s: Surface): Promise<string | null> {
      ownActs.mark(surfaceAskedAs(s));
      const outcome = await tryRequest('surface:dismiss', {
        sessionManagerId: s.sessionManagerId, ownerProcessId: s.ownerProcessId, id: s.id
      });
      // Gone already (the owner closed it, or a daemon restart took it): nothing to keep.
      if (outcome.ok || refusalCode(outcome.error.payload) === 'no-surface' || settledElsewhere(outcome.error.payload))
        removed({ sessionManagerId: s.sessionManagerId, ownerProcessId: s.ownerProcessId, id: s.id });
      else ownActs.undo(surfaceAskedAs(s));
      return outcome.ok ? null : outcome.error.message;
    },
    /**
     * Surfaces whose terminal has exited (state `closed`: the daemon keeps a gone owner's pins and
     * published widgets, read-only, until someone closes them or they age out). Their terminal's strip is gone with
     * the terminal, so the rail lists them, newest first, to be dismissed.
     */
    get ended(): Surface[] {
      return distinct(Object.values(byKey).filter((s) => s.state === 'closed'))
        .sort((a, b) => b.seq - a.seq);
    },
    /** Dismisses each of `list`. Resolves to the first refusal text, or null. */
    async dismissAll(list: Surface[]): Promise<string | null> {
      const results = await Promise.all(list.map((s) => this.dismiss(s)));
      return results.find((r) => r !== null) ?? null;
    },

    /** How a surface that is a question is answered: `posts` sets it. Null for one that is no open question there. */
    useAnswerer(answer: SurfaceAnswerer): void {
      answerer = answer;
    },
    /** Whether an open question is shown as this surface: `posts` sets it. */
    useAsked(asked: (s: Surface) => boolean): void {
      isAsked = asked;
    },
    refresh,
    changed,
    removed,
    start() {
      if (unsubs.length) return;
      unsubs = [
        on<ChangedPayload>('surface:changed', changed),
        on<RemovedPayload>('surface:removed', removed),
        hostLinks.onLinked((l) => void refresh(l.sessionManagerId)),
        hostLinks.onGone((_hostKey, routeId) => forgetHost(routeId))
      ];
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      byKey = {};
    }
  };
}

export const surfaces = createSurfacesStore();
surfaces.start();
