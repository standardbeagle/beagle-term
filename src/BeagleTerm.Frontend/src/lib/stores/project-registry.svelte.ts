/**
 * The projects each host's daemon has seen (spec §6.4): its `projects.db`, mirrored per host. The
 * daemon decides what is a project, how it is keyed, what is kept and when one leaves; this store
 * only holds each host's list and merges hosts by the window's key.
 *
 * On every `sm:connected` it asks `project:list`, which also subscribes this window to
 * `project:changed` / `project:removed` from that host. It is also the window's door to a host's
 * `project.identify` (the repository a path is in) and to pin / forget, which are the user's.
 *
 * Keys. The daemon spells its key `origin:<url>`, `repo:<mainRoot>` or `folder:<path>`; only the
 * window knows the host's name, so the last two are qualified here — `local:<host>|<mainRoot>` (the
 * Projects lens's existing key for a repository with no origin) and `folder:<host>|<path>`. An
 * origin key is the same on every host: that is what merges one repository's hosts.
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { onSessionManagerGone } from './session-manager-gone';
import { tryRequest } from './rpc';
import { given } from './given.svelte';
import { hostDidNotAnswer, mintGivenId } from './given-list.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import type { RepoIdentity } from '$lib/types';
import { windowKeyOf } from '$lib/utils/rail-projects';

export interface RegistryCheckout {
  root: string;
  mainRoot?: string | null;
  branch?: string | null;
  detached?: boolean;
  isLinkedWorktree?: boolean;
  lastActive: string;
}

export interface RegistryProject {
  /** The window's key (see the module comment). */
  key: string;
  /** The daemon's own key, which pin / forget name. */
  daemonKey: string;
  /** The host whose daemon holds it; `local` is this computer. */
  hostKey: string;
  kind: 'git' | 'folder';
  name: string;
  originUrl?: string | null;
  mainRoot?: string | null;
  folder?: string | null;
  checkouts: RegistryCheckout[];
  firstSeen: string;
  lastActive: string;
  pinned: boolean;
}

export interface IdentifiedPath {
  path: string;
  repo: RepoIdentity;
}

/** Bounds what one window holds from one host (the daemon keeps 500). */
export const MAX_PROJECTS_PER_HOST = 1000;

const hostOf = (connectionKey: string | null | undefined) => connectionKey || 'local';

export { windowKeyOf } from '$lib/utils/rail-projects';

/** A wire record made safe to hold, or null. */
export function parseRegistryProject(raw: unknown, hostKey: string): RegistryProject | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.key !== 'string' || typeof r.name !== 'string') return null;
  const str = (v: unknown) => (typeof v === 'string' ? v : null);
  const checkouts = Array.isArray(r.checkouts)
    ? (r.checkouts as unknown[]).flatMap((c): RegistryCheckout[] => {
        if (!c || typeof c !== 'object') return [];
        const x = c as Record<string, unknown>;
        if (typeof x.root !== 'string') return [];
        return [{
          root: x.root,
          mainRoot: str(x.mainRoot),
          branch: str(x.branch),
          detached: x.detached === true,
          isLinkedWorktree: x.isLinkedWorktree === true,
          lastActive: str(x.lastActive) ?? ''
        }];
      })
    : [];
  return {
    key: windowKeyOf(r.key, hostKey),
    daemonKey: r.key,
    hostKey,
    kind: r.kind === 'folder' ? 'folder' : 'git',
    name: r.name,
    originUrl: str(r.originUrl),
    mainRoot: str(r.mainRoot),
    folder: str(r.folder),
    checkouts,
    firstSeen: str(r.firstSeen) ?? '',
    lastActive: str(r.lastActive) ?? '',
    pinned: r.pinned === true
  };
}

interface Stamped { sessionId?: string; sessionManagerId?: string }

function createProjectRegistry() {
  /** host → daemon key → project. */
  let byHost = $state<Record<string, Record<string, RegistryProject>>>({});
  /** Which host each session manager is on, learned when it was listed. */
  const hostOfManager = new Map<string, string>();
  let unsubs: Array<() => void> = [];

  function hostOfStamp(p: Stamped): string | undefined {
    const id = p.sessionManagerId ?? p.sessionId;
    if (!id) return undefined;
    return hostOfManager.get(id) ?? (sessionManagerStore.getSessionManager(id) ? hostOf(sessionManagerStore.getSessionManager(id)?.connectionKey) : undefined);
  }

  function put(host: string, p: RegistryProject) {
    const prior = byHost[host] ?? {};
    if (!(p.daemonKey in prior) && Object.keys(prior).length >= MAX_PROJECTS_PER_HOST) return;
    byHost = { ...byHost, [host]: { ...prior, [p.daemonKey]: p } };
  }

  function changed(p: Stamped & { project?: unknown }) {
    const host = hostOfStamp(p);
    if (!host) return;
    const project = parseRegistryProject(p.project, host);
    if (!project) return;
    put(host, project);
    flushSync();
  }

  function removed(p: Stamped & { key?: string }) {
    const host = hostOfStamp(p);
    if (!host || typeof p.key !== 'string' || !byHost[host]?.[p.key]) return;
    const { [p.key]: _gone, ...rest } = byHost[host];
    byHost = { ...byHost, [host]: rest };
    flushSync();
  }

  /** A connected session manager on the host, to address its daemon through. */
  function managerOn(host: string): string | undefined {
    const ms = sessionManagerStore.managersOn(host);
    return (ms.find((m) => m.state === 'connected') ?? ms[0])?.id;
  }

  async function refresh(sessionManagerId: string, connectionKey?: string | null): Promise<void> {
    const host = hostOf(connectionKey ?? sessionManagerStore.getSessionManager(sessionManagerId)?.connectionKey);
    hostOfManager.set(sessionManagerId, host);
    const outcome = await tryRequest<{ projects?: unknown[] }>('project:list', { sessionManagerId });
    // A host whose daemon predates the registry simply has none.
    if (!outcome.ok) return;
    const next: Record<string, RegistryProject> = {};
    for (const raw of outcome.value.projects ?? []) {
      const p = parseRegistryProject(raw, host);
      if (p && Object.keys(next).length < MAX_PROJECTS_PER_HOST) next[p.daemonKey] = p;
    }
    byHost = { ...byHost, [host]: next };
    flushSync();
  }

  function forgetManager(id: string) {
    hostOfManager.delete(id);
  }

  return {
    /** Every host's projects. */
    get all(): RegistryProject[] {
      return Object.values(byHost).flatMap((h) => Object.values(h));
    },
    get hosts(): string[] {
      return Object.keys(byHost);
    },
    /** Whether some session manager can reach the host's daemon. */
    canReach(hostKey: string | null | undefined): boolean {
      return !!managerOn(hostOf(hostKey));
    },
    /**
     * The repository each path on a host is in, read by that host's daemon. Undefined when no
     * session manager reaches the host or the request failed (the caller retries later).
     */
    async identify(hostKey: string | null | undefined, paths: string[]): Promise<IdentifiedPath[] | undefined> {
      const sessionManagerId = managerOn(hostOf(hostKey));
      if (!sessionManagerId || paths.length === 0) return undefined;
      const outcome = await tryRequest<{ identities?: Array<{ path?: unknown; repo?: unknown }> }>(
        'project:identify', { sessionManagerId, paths }, { timeoutMs: 15_000 });
      if (!outcome.ok) return undefined;
      return (outcome.value.identities ?? []).flatMap((i) =>
        typeof i.path === 'string' && i.repo && typeof i.repo === 'object' && typeof (i.repo as RepoIdentity).state === 'string'
          ? [{ path: i.path, repo: i.repo as RepoIdentity }]
          : []);
    },
    /** Pins (or unpins) the project a path on a host is in. Resolves to the refusal text, or null. */
    async pinPath(hostKey: string | null | undefined, path: string, pinned = true): Promise<string | null> {
      const sessionManagerId = managerOn(hostOf(hostKey));
      if (!sessionManagerId) return 'That host is not connected';
      const outcome = await tryRequest<{ project?: unknown }>('project:pin', { sessionManagerId, path, pinned });
      if (!outcome.ok) return outcome.error.message;
      const host = hostOf(hostKey);
      const p = parseRegistryProject(outcome.value.project, host);
      if (p) {
        put(host, p);
        flushSync();
      }
      return null;
    },
    /** Pins (or unpins) a project on its host; kept on this computer, and set when the host is back, while that is away. */
    async setPinned(project: RegistryProject, pinned: boolean): Promise<string | null> {
      const sessionManagerId = managerOn(project.hostKey);
      const outcome = sessionManagerId
        ? await tryRequest<{ project?: unknown }>('project:pin', { sessionManagerId, key: project.daemonKey, pinned })
        : null;
      if (!outcome || (!outcome.ok && hostDidNotAnswer(outcome.error))) {
        if (project.hostKey === hostOf(null)) return outcome?.error.message ?? 'That host is not connected';
        const shown = (to: boolean) => {
          const now = byHost[project.hostKey]?.[project.daemonKey];
          if (now) put(project.hostKey, { ...now, pinned: to });
        };
        const refused = await given.give(
          { id: mintGivenId(), host: project.hostKey, kind: 'setting.project-pin', to: project.daemonKey, title: project.name,
            data: { seen: [String(project.pinned)], value: String(pinned) } },
          () => shown(project.pinned));
        if (!refused) shown(pinned);
        return refused;
      }
      if (!outcome.ok) return outcome.error.message;
      const p = parseRegistryProject(outcome.value.project, project.hostKey);
      if (p) {
        put(project.hostKey, p);
        flushSync();
      }
      return null;
    },
    /** The user's Forget: the host drops it from its history. */
    async forget(project: RegistryProject): Promise<string | null> {
      const sessionManagerId = managerOn(project.hostKey);
      if (!sessionManagerId) return 'That host is not connected';
      const outcome = await tryRequest('project:forget', { sessionManagerId, key: project.daemonKey });
      if (!outcome.ok) return outcome.error.message;
      removed({ sessionManagerId, key: project.daemonKey });
      return null;
    },
    refresh,
    changed,
    removed,
    start() {
      if (unsubs.length) return;
      unsubs = [
        on<Stamped & { project?: unknown }>('project:changed', changed),
        on<Stamped & { key?: string }>('project:removed', removed),
        on<{ sessionManagerId?: string; connectionKey?: string | null }>('sm:connected', (p) => {
          if (p.sessionManagerId) void refresh(p.sessionManagerId, p.connectionKey);
        }),
        onSessionManagerGone(forgetManager)
      ];
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      byHost = {};
      hostOfManager.clear();
    }
  };
}

export const projectRegistry = createProjectRegistry();
projectRegistry.start();
