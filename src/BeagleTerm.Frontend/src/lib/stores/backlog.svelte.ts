/**
 * Each host's agent backlog (the daemon's `backlog.*`), mirrored per host. The daemon owns the
 * queue — what is in it, its order, when an item starts, why one waits — and this store only holds
 * what each host said, merges its pushes, and is the window's door to the user's acts on it.
 *
 * It asks `backlog:list` of every host the window is connected to (host-routes.ts), which also
 * subscribes this window to that host's `backlog:changed` / `backlog:removed` / `backlog:state`
 * (each stamped with the id the relay heard it on). A host this window has neither a link to nor a
 * session manager on, or whose connection drops, takes its rows with it: they would be a picture of
 * a queue this window can no longer see or act on. The next connect lists it again.
 *
 * Every act resolves to the daemon's refusal text, or null when it was done.
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { hostRoutes } from './host-routes';
import { planAccess } from './plan-access.svelte';
import { tryRequest } from './rpc';
import { createPushedMeanwhile } from '$lib/utils/pushed-meanwhile';
import {
  parseBacklogHostState,
  parseBacklogItem,
  parseBacklogSource,
  parseBacklogSourceKinds,
  type BacklogSourceInfo,
  type BacklogSourceKind,
  type BacklogSourceStart,
  type BacklogAgent,
  type BacklogHostState,
  type BacklogItem,
  type BacklogPriority,
  type BacklogStart,
  type ReorderTarget
} from '$lib/utils/backlog';
import { parseSharedFiles, type SharedFile } from '$lib/utils/backlog-planning';

export interface BacklogHost extends BacklogHostState {
  /** The window's host key; `local` is this computer. */
  hostKey: string;
  items: Record<string, BacklogItem>;
  daemonInstanceId: string | null;
  persistent: boolean;
  /** Its configured sources (DESIGN.md §8), and the adapters its daemon has; empty on a daemon without them. */
  sources: BacklogSourceInfo[];
  sourceKinds: BacklogSourceKind[];
}

export interface BacklogAddSourceRequest {
  hostKey: string;
  project: string;
  kind: string;
  settings: Record<string, string>;
  start?: Partial<BacklogSourceStart>;
}

export interface BacklogAddRequest {
  hostKey: string;
  /** The daemon's project key (or a name / a path inside a checkout: the daemon resolves it). */
  project?: string;
  cwd?: string;
  /** Null or absent: its host picks one at the start. */
  agent?: BacklogAgent | null;
  model?: string | null;
  effort?: string | null;
  /** No host is chosen: `hostKey` only keeps it until one takes it. */
  unassignedHost?: boolean;
  /** For a project that the host which keeps it does not have. */
  projectName?: string;
  /** Empty: what to do is in the files. */
  prompt: string;
  title?: string;
  priority?: BacklogPriority;
  /** Its plan is written next, ahead of every other. */
  planNow?: boolean;
  /** The user gets a notice when its planning ended. */
  notifyOnPlan?: boolean;
  /** What proof it is to bring, as `video=never,report=always`; absent: what its project wants. */
  proof?: string;
  /** Finished uploads on the host that gets the item, begun for `backlog:add`. */
  files?: { uploadId: string }[];
}

/** Bounds what one window holds from one host. */
export const MAX_BACKLOG_ITEMS_PER_HOST = 2000;
/** Deadline on silence for the user's acts; a list may wait on a cold daemon. */
const ACT_TIMEOUT_MS = 15_000;
const LIST_TIMEOUT_MS = 30_000;

const hostOf = (connectionKey: string | null | undefined) => connectionKey || 'local';

interface Stamped { sessionManagerId?: string; sessionId?: string }

function createBacklogStore() {
  let byHost = $state<Record<string, BacklogHost>>({});
  let unsubs: Array<() => void> = [];
  type Change = (h: BacklogHost) => BacklogHost;
  /**
   * The list and the sources asked for and not answered yet, each with what was heard of (or done to) its host since:
   * the answer can be from before those, so they are made again on top of it (model `listing-older-than-a-change`).
   * A newer question, or a dropped connection, ends the older one: its answer changes nothing.
   */
  const asking = { list: new Map<string, Change[]>(), sources: new Map<string, Change[]>() };

  /** What the hosts announced about an item while an act on it was out: that word is the newer one, whichever lands first. */
  const meanwhile = createPushedMeanwhile();
  const itemKey = (host: string, id: string) => `${host}\n${id}`;

  function hostOfStamp(p: Stamped): string | undefined {
    return hostRoutes.keyOf(p.sessionId ?? p.sessionManagerId);
  }

  /** Changes what is known of a host now, and again on top of an answer still on its way. */
  function change(host: string, part: keyof typeof asking, how: Change) {
    asking.list.get(host)?.push(how);
    if (part === 'sources') asking.sources.get(host)?.push(how);
    if (byHost[host]) byHost = { ...byHost, [host]: how(byHost[host]) };
  }

  /** Asks for `part` of a host. Null: refused, or no longer the question that counts. */
  async function ask(host: string, part: keyof typeof asking, sessionManagerId: string | undefined) {
    const since: Change[] = [];
    asking[part].set(host, since);
    const outcome = await tryRequest<Record<string, unknown>>(
      part === 'list' ? 'backlog:list' : 'backlog:listSources', { sessionManagerId }, { timeoutMs: LIST_TIMEOUT_MS });
    if (asking[part].get(host) !== since) return null;
    asking[part].delete(host);
    return outcome.ok ? { value: outcome.value, since: (h: BacklogHost) => since.reduce((x, how) => how(x), h) } : null;
  }

  function putItem(host: string, item: BacklogItem) {
    change(host, 'list', (h) =>
      !(item.id in h.items) && Object.keys(h.items).length >= MAX_BACKLOG_ITEMS_PER_HOST ? h
        : { ...h, items: { ...h.items, [item.id]: item } });
  }

  function dropItem(host: string, id: string): boolean {
    const shown = id in (byHost[host]?.items ?? {});
    change(host, 'list', (h) => {
      const { [id]: _gone, ...rest } = h.items;
      return { ...h, items: rest };
    });
    return shown;
  }

  function dropHost(host: string) {
    reachable.delete(host);
    asking.list.delete(host);
    asking.sources.delete(host);
    if (!(host in byHost)) return;
    const { [host]: _gone, ...rest } = byHost;
    byHost = rest;
    flushSync();
  }

  function changed(p: Stamped & { item?: unknown }) {
    const host = hostOfStamp(p);
    const item = parseBacklogItem(p.item);
    if (!host || !item) return;
    meanwhile.heard(itemKey(host, item.id));
    putItem(host, item);
    flushSync();
  }

  function removed(p: Stamped & { id?: unknown }) {
    const host = hostOfStamp(p);
    if (!host || typeof p.id !== 'string') return;
    meanwhile.heard(itemKey(host, p.id));
    if (dropItem(host, p.id)) flushSync();
  }

  function stateChanged(p: Stamped & Record<string, unknown>) {
    const host = hostOfStamp(p);
    if (!host) return;
    change(host, 'list', (h) => ({ ...h, ...parseBacklogHostState(p, h) }));
    flushSync();
  }

  /** The hosts this page can ask, also one whose last list failed, with the id each is asked by. */
  const reachable = new Map<string, string | undefined>();

  /** Lists (and subscribes to) a host. */
  async function refresh(sessionManagerId: string | undefined, connectionKey?: string | null): Promise<void> {
    const host = hostOf(connectionKey ?? hostRoutes.keyOf(sessionManagerId));
    // A host whose daemon predates the backlog simply has none.
    const answer = await ask(host, 'list', sessionManagerId);
    if (!answer) return;
    const v = answer.value;
    const items: Record<string, BacklogItem> = {};
    for (const raw of Array.isArray(v.items) ? v.items : []) {
      const item = parseBacklogItem(raw);
      if (item && Object.keys(items).length < MAX_BACKLOG_ITEMS_PER_HOST) items[item.id] = item;
    }
    byHost = {
      ...byHost,
      [host]: answer.since({
        hostKey: host,
        items,
        ...parseBacklogHostState(v),
        daemonInstanceId: typeof v.daemonInstanceId === 'string' ? v.daemonInstanceId : null,
        persistent: v.persistent !== false,
        sources: byHost[host]?.sources ?? [],
        sourceKinds: byHost[host]?.sourceKinds ?? []
      })
    };
    flushSync();
    // Its sources come after its items, and never hold the list up. Only the window has a use for them.
    if (host in byHost && planAccess.mayManage) void listSources(host, sessionManagerId);
  }

  function parseSources(raw: unknown): BacklogSourceInfo[] {
    return (Array.isArray(raw) ? raw : []).map(parseBacklogSource).filter((x): x is BacklogSourceInfo => x !== null).slice(0, 100);
  }

  /** The host's sources and adapters; a daemon that predates them answers nothing, and keeps none. */
  async function listSources(host: string, sessionManagerId: string | undefined): Promise<void> {
    const answer = await ask(host, 'sources', sessionManagerId);
    const h = byHost[host];
    if (!answer || !h) return;
    const { sources, kinds } = answer.value;
    byHost = { ...byHost, [host]: answer.since({ ...h, sources: parseSources(sources), sourceKinds: parseBacklogSourceKinds(kinds) }) };
    flushSync();
  }

  function sourcesChanged(p: Stamped & { sources?: unknown }) {
    const host = hostOfStamp(p);
    if (!host) return;
    const sources = parseSources(p.sources);
    change(host, 'sources', (h) => ({ ...h, sources }));
    flushSync();
  }

  function connectionState(p: { connectionKey?: string; state?: string }) {
    if (!p.connectionKey || (p.state !== 'disconnected' && p.state !== 'failed')) return;
    dropHost(p.connectionKey);
  }

  /** Sends an act to a host's daemon; resolves to the refusal text, or null. */
  async function act<T = Record<string, unknown>>(host: string, method: string, params: Record<string, unknown>): Promise<{ refused: string } | { value: T }> {
    if (!hostRoutes.reaches(host)) return { refused: 'That host is not connected' };
    const sessionManagerId = hostRoutes.idOf(host);
    const outcome = await tryRequest<T>(method, { sessionManagerId, ...params }, { timeoutMs: ACT_TIMEOUT_MS });
    return outcome.ok ? { value: outcome.value } : { refused: outcome.error.message };
  }

  /** An act whose reply is `{item}`: the item is applied at once, unless the host has said something of it since we asked. */
  async function itemAct(host: string, method: string, params: Record<string, unknown>): Promise<string | null> {
    const heardSince = meanwhile.asking();
    const r = await act<{ item?: unknown }>(host, method, params);
    const newer = heardSince();
    if ('refused' in r) return r.refused;
    const item = parseBacklogItem(r.value.item);
    if (item && !newer.has(itemKey(host, item.id))) {
      putItem(host, item);
      flushSync();
    }
    return null;
  }

  async function pauseAct(host: string, method: 'backlog:pause' | 'backlog:resume', project?: string): Promise<string | null> {
    const r = await act<{ paused?: unknown }>(host, method, project ? { project } : {});
    if ('refused' in r) return r.refused;
    const { paused } = r.value;
    if (paused && typeof paused === 'object') {
      change(host, 'list', (h) => ({ ...h, paused: parseBacklogHostState({ paused }, h).paused }));
      flushSync();
    }
    return null;
  }

  return {
    /** Every listed host, this computer first. */
    get hosts(): BacklogHost[] {
      return Object.values(byHost).sort((a, b) => (a.hostKey === 'local' ? -1 : b.hostKey === 'local' ? 1 : a.hostKey.localeCompare(b.hostKey)));
    },
    host(hostKey: string): BacklogHost | undefined {
      return byHost[hostOf(hostKey)];
    },
    /** Every item on a host, unordered. */
    itemsOn(hostKey: string): BacklogItem[] {
      return Object.values(byHost[hostOf(hostKey)]?.items ?? {});
    },
    get count(): number {
      return Object.values(byHost).reduce((n, h) => n + Object.keys(h.items).length, 0);
    },
    /** Whether this window can reach the host's daemon. */
    canReach(hostKey: string | null | undefined): boolean {
      return hostRoutes.reaches(hostOf(hostKey));
    },
    async add(req: BacklogAddRequest): Promise<string | null> {
      const { hostKey, ...params } = req;
      const clean = Object.fromEntries(Object.entries(params).filter(([, v]) => v !== undefined && v !== null && v !== ''));
      const refused = await itemAct(hostOf(hostKey), 'backlog:add', clean);
      // This computer's daemon keeps which host was added to; the item's own daemon keeps the rest. A daemon from before
      // this has no such method, and the add stands either way. Another device's choice is not this window's.
      if (!refused && planAccess.mayManage && !req.unassignedHost) void act('local', 'backlog:choseHost', { host: hostOf(hostKey) });
      return refused;
    },
    async remove(hostKey: string, id: string): Promise<string | null> {
      const host = hostOf(hostKey);
      const r = await act(host, 'backlog:remove', { id });
      if ('refused' in r) return r.refused;
      if (dropItem(host, id)) flushSync();
      return null;
    },
    reorder(hostKey: string, id: string, target: ReorderTarget): Promise<string | null> {
      return itemAct(hostOf(hostKey), 'backlog:reorder', { id, ...target });
    },
    setPriority(hostKey: string, id: string, priority: BacklogPriority): Promise<string | null> {
      return itemAct(hostOf(hostKey), 'backlog:update', { id, priority });
    },
    update(hostKey: string, id: string, fields: { priority?: BacklogPriority; title?: string; prompt?: string } & Partial<BacklogStart>): Promise<string | null> {
      return itemAct(hostOf(hostKey), 'backlog:update', { id, ...fields });
    },
    retry(hostKey: string, id: string): Promise<string | null> {
      return itemAct(hostOf(hostKey), 'backlog:retry', { id });
    },
    /** Has an ended one go on in the conversation and the folder it had. */
    reopen(hostKey: string, id: string): Promise<string | null> {
      return itemAct(hostOf(hostKey), 'backlog:reopen', { id });
    },
    /** Has its plan written now, ahead of every other. */
    planNow(hostKey: string, id: string): Promise<string | null> {
      return itemAct(hostOf(hostKey), 'backlog:planNow', { id });
    },
    /** Starts it next. `revision`: the plan the user saw; the host refuses another one. */
    startNow(hostKey: string, id: string, revision: number): Promise<string | null> {
      return itemAct(hostOf(hostKey), 'backlog:start', { id, revision });
    },
    /** Puts a ready item back to entered, where it waits, or lets it go on. */
    hold(hostKey: string, id: string, held: boolean): Promise<string | null> {
      return itemAct(hostOf(hostKey), 'backlog:hold', { id, held });
    },
    /** Says what became of a finished item's work: on main, or given up. Either way it holds its files no longer. */
    settle(hostKey: string, id: string, landed: boolean): Promise<string | null> {
      return itemAct(hostOf(hostKey), 'backlog:finish', { id, landed });
    },
    /** Reads or changes how a host plans; with a project, also the files whose changes are merged without a clash. */
    async planSettings(hostKey: string, change: { onItsOwn?: boolean; project?: string; shared?: SharedFile[] } = {}): Promise<{ refused: string } | { shared: SharedFile[] | null }> {
      const host = hostOf(hostKey);
      const r = await act<{ plans?: unknown }>(host, 'backlog:planSettings', change);
      if ('refused' in r) return r;
      const h = byHost[host];
      if (h && r.value.plans) {
        byHost = { ...byHost, [host]: { ...h, ...parseBacklogHostState({ plans: r.value.plans }, h) } };
        flushSync();
      }
      return { shared: parseSharedFiles(r.value.plans) };
    },
    /**
     * "Clear finished": forgets the host's ended items (one project's when `project` is given). The host keeps those whose
     * work is not on main yet, and says of each other one that it is gone (`removed`).
     */
    async clearEnded(hostKey: string, project?: string): Promise<string | null> {
      const r = await act(hostOf(hostKey), 'backlog:clear', project ? { project } : {});
      return 'refused' in r ? r.refused : null;
    },
    /** Pauses the host's whole backlog, or one project's when `project` is given. */
    pause(hostKey: string, project?: string): Promise<string | null> {
      return pauseAct(hostOf(hostKey), 'backlog:pause', project);
    },
    resume(hostKey: string, project?: string): Promise<string | null> {
      return pauseAct(hostOf(hostKey), 'backlog:resume', project);
    },
    /** The most agents the host runs at once, kept there. Fewer than now ends none. */
    async limit(hostKey: string, most: number): Promise<string | null> {
      const host = hostOf(hostKey);
      const r = await act<{ maxRunning?: unknown }>(host, 'backlog:limit', { most });
      if ('refused' in r) return r.refused;
      const { maxRunning } = r.value;
      change(host, 'list', (h) => ({ ...h, maxRunning: parseBacklogHostState({ maxRunning }, h).maxRunning, limitOpen: false }));
      flushSync();
      return null;
    },
    /** Adds a source on a host: the daemon resolves the project and judges the settings. */
    async addSource(req: BacklogAddSourceRequest): Promise<string | null> {
      const host = hostOf(req.hostKey);
      const r = await act<{ source?: unknown }>(host, 'backlog:addSource', { project: req.project, kind: req.kind, settings: req.settings, ...req.start });
      if ('refused' in r) return r.refused;
      const added = parseBacklogSource(r.value.source);
      if (added) {
        change(host, 'sources', (h) => (h.sources.some((x) => x.id === added.id) ? h : { ...h, sources: [...h.sources, added] }));
        flushSync();
      }
      return null;
    },
    /** Changes what a source's items start, for those it imports from now on. */
    async updateSource(hostKey: string, id: string, start: BacklogSourceStart): Promise<string | null> {
      const host = hostOf(hostKey);
      const r = await act<{ source?: unknown }>(host, 'backlog:updateSource', { id, ...start });
      if ('refused' in r) return r.refused;
      const now = parseBacklogSource(r.value.source);
      if (now) {
        change(host, 'sources', (h) => ({ ...h, sources: h.sources.map((x) => (x.id === id ? now : x)) }));
        flushSync();
      }
      return null;
    },
    async removeSource(hostKey: string, id: string): Promise<string | null> {
      const host = hostOf(hostKey);
      const r = await act(host, 'backlog:removeSource', { id });
      if ('refused' in r) return r.refused;
      change(host, 'sources', (h) => ({ ...h, sources: h.sources.filter((x) => x.id !== id) }));
      flushSync();
      return null;
    },
    refresh,
    /** The user's "Read again": every host is listed anew. */
    async refreshAll(): Promise<void> {
      await Promise.all([...reachable].map(([host, id]) => refresh(id, host)));
    },
    changed,
    sourcesChanged,
    removed,
    stateChanged,
    start() {
      if (unsubs.length) return;
      unsubs = [
        on<Stamped & { item?: unknown }>('backlog:changed', changed),
        on<Stamped & { id?: unknown }>('backlog:removed', removed),
        on<Stamped & Record<string, unknown>>('backlog:state', stateChanged),
        on<Stamped & { sources?: unknown }>('backlog:sources', sourcesChanged),
        hostRoutes.onLinked((l) => {
          reachable.set(hostOf(l.connectionKey), l.sessionManagerId);
          void refresh(l.sessionManagerId, l.connectionKey);
        }),
        on<{ connectionKey?: string; state?: string }>('connection:stateChanged', connectionState),
        hostRoutes.onGone(dropHost)
      ];
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      byHost = {};
      asking.list.clear();
      asking.sources.clear();
    }
  };
}

export const backlogStore = createBacklogStore();
backlogStore.start();
