/**
 * The Projects lens's store (spec v11 §6, phase 3): binds each rail node to a host, a path and the
 * repository identity the daemon read (B1), and regroups them with `buildProjects`. Holds the pins.
 *
 * Membership (§6.2):
 * - a shell — its session manager's CURRENT identity (moves after a command completes);
 * - a PTY tile or an inline terminal — the project its DAEMON says it is in (`processActivity.placeOf`, read from
 *   where the terminal is now: `claude` typed in a shell in one folder, working in another repository, is in that
 *   repository). Only without that word: a tile by its launch cwd (`startCwd`), an inline terminal by its owner
 *   shell's identity. Filing an agent under its parent shell's directory listed it under the wrong project
 *   while its own row named the right one;
 * - an agent — its launch cwd (B2, `agentLaunchOf`), never moves;
 * - a task — `task.target.repoPath`; a widget panel — its bound `repoPath`.
 *
 * A process whose host cannot be reached right now (it is down, the page was reloaded while it was)
 * has nothing live to say where it is, and stays where it was last seen: its row's `lastPlace`
 * (`process-places.svelte.ts` records it). A terminal is never "Unknown repository" for want of a
 * connection — only for want of ever having been told.
 *
 * Only a shell's identity is delivered directly. A launch path is resolved against the identities
 * the daemon has delivered for ANY session on that host (the longest root containing the path),
 * remembered so a shell that has since `cd`'d away still vouches for where it was. Nothing it has
 * not been told is guessed.
 *
 * And a launch path nobody has described is ASKED about (§6.4): the host's daemon reads it
 * (`project:identify`, batched per host). Before this a restored tile (its `startRepo` lives only in
 * the page that spawned it), an agent, a task or a panel in a repository no shell on that host had
 * visited stayed "Unknown repository" for good, because the frontend never asked. Every launch path
 * is asked again after `IDENTIFY_TTL_MS` (the branch moves, and the answer is what keeps the host's
 * registry's last-active current); a failed read after `IDENTIFY_RETRY_MS`. "Unknown repository"
 * is now only an answer in flight, a read that failed, or a host no session reaches.
 *
 * A terminal in no project is not a project (§6.6): `buildProjects` puts it in `other`, shown as one
 * "Other terminals" section folded by default; whether the user unfolded it is a UI preference held
 * here. And the window's builds, tests and CI runs are attributed here by the same rules — a check
 * run's path resolves through `launchIdentity` exactly as a tile's does — and shown under their
 * project as info lines.
 */
import { backlogStore } from './backlog.svelte';
import { desktopStore } from './desktop.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { taskStore } from './tasks.svelte';
import { widgetPanelStore } from './widget-panels.svelte';
import { agentLaunchOf } from './agent-attachment';
import { processActivity } from './process-activity.svelte';
import { railGraph } from './rail.svelte';
import { withEffectRoot } from '$lib/utils/effect-root.svelte';
import { on, send } from './messages';
import { loadUiPrefs } from './ui-prefs';
import { notificationStore } from './notifications.svelte';
import { isUnconfirmed } from './given-list.svelte';
import { projectRegistry } from './project-registry.svelte';
import { runLineSources } from './run-line-sources.svelte';
// Core's own sources of info lines: the check runs, and finished program-status records (OSC 7501).
// Others register from their own code.
import '$lib/utils/check-run-lines';
import '$lib/utils/program-status-run-lines';
import { buildProjects, folderKeyOf, projectKeyOf, windowKeyOf, projectNameOf, type ProjectMember, type ProjectPin, type ProjectsView } from '$lib/utils/rail-projects';
import type { RunLine } from '$lib/utils/project-runs';
import type { RailNode } from '$lib/utils/rail-nodes';
import type { RepoIdentity } from '$lib/types';
import type { DesktopProcess } from '$lib/types/desktop';

export const PREF_KEY_PROJECT_PINS = 'rail.projectPins';
/** Whether the user unfolded "Other terminals" (folded by default). */
export const PREF_KEY_OTHER_TERMINALS_OPEN = 'rail.otherTerminalsOpen';

/** How long a launch path's identity is trusted before the host is asked again. */
export const IDENTIFY_TTL_MS = 10 * 60_000;
/** How long after a failed (or unanswered) read the host is asked again. */
export const IDENTIFY_RETRY_MS = 60_000;

/**
 * The repository a path is in: of those known, the one with the deepest root around it; else what the host `said` of exactly this
 * path (a repository, none, or a failure). A root it said that is not around the path means the path leads through a link: then a
 * repository around the link is not the one it leads to.
 */
export function identityOf(path: string, known: readonly { root: string; repo: RepoIdentity }[], said: RepoIdentity | undefined): RepoIdentity | undefined {
  if (said?.state === 'repo' && said.root && !within(path, normalizePath(said.root))) return said;
  let best: { root: string; repo: RepoIdentity } | undefined;
  for (const k of known) if (within(path, k.root) && (!best || k.root.length > best.root.length)) best = k;
  return best?.repo ?? said;
}
/** The most paths one `project:identify` carries (the daemon's bound). */
const IDENTIFY_BATCH = 64;

/** `host|path`, with the host's absence spelled `local`. */
const hostPath = (host: string | null | undefined, path: string) => `${host || 'local'}|${path}`;

function normalizePath(p: string): string {
  return p.length > 1 ? p.replace(/[\\/]+$/, '') : p;
}

function within(path: string, root: string): boolean {
  if (path === root) return true;
  const sep = root.includes('\\') && !root.includes('/') ? '\\' : '/';
  return path.startsWith(root.endsWith(sep) ? root : root + sep);
}

/** The repository a process's recorded place gives for `path`: only for the directory it was read for. */
function lastRepoAt(proc: DesktopProcess | undefined, path: string | null | undefined): RepoIdentity | undefined {
  const last = proc?.lastPlace;
  if (!last?.repo || !path || !last.cwd) return undefined;
  return normalizePath(last.cwd) === normalizePath(path) ? last.repo : undefined;
}

function createProjectsStore() {
  /** host|root → identity, from every delivery seen. Plain: written by the derivation that reads it. */
  const known = new Map<string, { host: string; root: string; repo: RepoIdentity }>();

  let pins = $state<ProjectPin[]>([]);
  /** Project, checkout and folder rows the user folded. Open by default: the lens is for reading. */
  let folded = $state<Set<string>>(new Set());
  let pinsLoaded = false;
  let loading: Promise<void> | null = null;

  /** host|path → what the host said about exactly that path, and when. Plain, like `known`. */
  const identified = new Map<string, { repo: RepoIdentity; at: number }>();
  /** host|path → when a request for it was sent and not yet answered. */
  const asking = new Map<string, number>();
  /** Paths the derivation wants read, by host; flushed in a microtask. Plain. */
  const wanted = new Map<string, Set<string>>();
  let flushQueued = false;
  /** Bumped when an answer lands, so the derivation that wanted it runs again. */
  let answers = $state(0);

  function want(host: string | null | undefined, path: string | null | undefined) {
    if (!path) return;
    const h = host || 'local';
    const k = hostPath(h, normalizePath(path));
    const now = Date.now();
    const sent = asking.get(k);
    if (sent !== undefined && now - sent < IDENTIFY_RETRY_MS) return;
    const got = identified.get(k);
    if (got && now - got.at < (got.repo.state === 'error' ? IDENTIFY_RETRY_MS : IDENTIFY_TTL_MS)) return;
    let set = wanted.get(h);
    if (!set) wanted.set(h, (set = new Set()));
    set.add(normalizePath(path));
    if (!flushQueued) {
      flushQueued = true;
      queueMicrotask(flushWanted);
    }
  }

  function flushWanted() {
    flushQueued = false;
    const batches = [...wanted.entries()];
    wanted.clear();
    for (const [host, paths] of batches) {
      // No session on that host yet: asked again when one connects (the derivation reruns then).
      if (!projectRegistry.canReach(host)) continue;
      const all = [...paths];
      for (let i = 0; i < all.length; i += IDENTIFY_BATCH) void ask(host, all.slice(i, i + IDENTIFY_BATCH));
    }
  }

  async function ask(host: string, paths: string[]) {
    const now = Date.now();
    for (const p of paths) asking.set(hostPath(host, p), now);
    const answered = await projectRegistry.identify(host, paths);
    const at = Date.now();
    for (const p of paths) asking.delete(hostPath(host, p));
    if (answered) {
      for (const a of answered) {
        identified.set(hostPath(host, normalizePath(a.path)), { repo: a.repo, at });
        learn(host, a.repo);
      }
    } else {
      // Unanswered (an older daemon, a dropped host): a failure to retry, never "no repository".
      for (const p of paths) identified.set(hostPath(host, p), { repo: { state: 'error' }, at });
    }
    answers++;
  }

  function learn(host: string | null | undefined, repo: RepoIdentity | undefined) {
    if (!repo || repo.state !== 'repo' || !repo.root) return;
    const root = normalizePath(repo.root);
    known.set(hostPath(host, root), { host: host || 'local', root, repo });
  }

  function resolvePath(host: string | null | undefined, path: string | null | undefined): RepoIdentity | undefined {
    if (!path) return undefined;
    const p = normalizePath(path);
    const h = host || 'local';
    return identityOf(p, [...known.values()].filter((k) => k.host === h), identified.get(hostPath(h, p))?.repo);
  }

  /** A launch-bound node's identity: resolved now if anything vouches for it, and asked of its host. */
  function launchIdentity(host: string | null | undefined, path: string | null | undefined, delivered?: RepoIdentity): RepoIdentity | undefined {
    want(host, path);
    return delivered ?? resolvePath(host, path);
  }

  /**
   * Where the daemon says a terminal is (`processActivity.placeOf`): the project it read from where the terminal IS
   * (its foreground program's directory), with its branch. The daemon names no path for a repository, so the
   * checkout is the identity some delivery on that host gave for the same project and branch, else the project
   * and branch alone (`buildProjects` joins it to that host and branch's checkout). A folder project's key is its
   * path. Undefined when the daemon has said nothing, or that the terminal is in no project.
   */
  function daemonPlaced(host: string | null | undefined, activityId: string | null | undefined): { path: string | null; repo: RepoIdentity; name: string } | undefined {
    // Filed where the tree last put it while a new project holds (terminal-places `filed`): rows never jump.
    const placed = processActivity.placeOf(activityId);
    const project = placed?.filed !== undefined ? placed.filed : placed?.project;
    if (!project?.key) return undefined;
    const { key, name } = project;
    if (key.startsWith('folder:')) return { path: key.slice(7), repo: { state: 'none' }, name };
    const h = host || 'local';
    const branch = project.branch ?? undefined;
    for (const k of known.values()) {
      if (k.host === h && k.repo.projectKey === key && k.repo.branch === branch) return { path: k.root, repo: k.repo, name };
    }
    const repo: RepoIdentity = {
      state: 'repo',
      projectKey: key,
      ...(branch ? { branch } : {}),
      ...(key.startsWith('origin:') ? { originUrl: key.slice(7) } : {}),
      ...(key.startsWith('repo:') ? { mainRoot: key.slice(5) } : {})
    };
    return { path: repo.mainRoot ?? null, repo, name };
  }

  function membersOf(): ProjectMember[] {
    void answers;
    const graph = railGraph();
    // Learn from every live manager first, so launch paths resolve in this same pass.
    for (const sm of sessionManagerStore.sessionManagers.values()) learn(sm.connectionKey, sm.repo);
    // And from every terminal the daemon placed at its spawn: a tile in a repository no shell has
    // visited is otherwise "Unknown repository", and so is every other terminal under that root.
    for (const d of desktopStore.desktops) {
      const procs = new Map(d.processes.map((p) => [p.id, p]));
      for (const node of graph.nodesOf(d.id)) {
        if (node.kind !== 'process') continue;
        const proc = procs.get(node.processId);
        if (node.tile) learn(node.hostKey, proc?.startRepo);
        // And from where each terminal was last seen working, as its row recorded it: with its
        // host down, nothing live vouches for that repository's root.
        learn(node.hostKey, proc?.lastPlace?.repo);
      }
    }

    const out: ProjectMember[] = [];
    for (const d of desktopStore.desktops) {
      const procs = new Map(d.processes.map((p) => [p.id, p]));
      // A shell is where its live session says. With none — its host is down, or the page has
      // not reconnected it yet — it is where it was last seen (`lastPlace`, from its row), never
      // "Unknown repository" for want of a connection.
      const shellBinding = (processId: string | null | undefined, host: string | null) => {
        const proc = processId ? procs.get(processId) : undefined;
        const sm = proc?.sessionManagerId ? sessionManagerStore.getSessionManager(proc.sessionManagerId) : undefined;
        if (sm?.cwd) return { host: sm.connectionKey ?? null, path: sm.cwd, repo: sm.repo ?? lastRepoAt(proc, sm.cwd) };
        const last = proc?.lastPlace;
        if (last?.cwd || last?.repo) return { host: sm?.connectionKey ?? host, path: last.cwd ?? last.repo?.root ?? null, repo: last.repo };
        return sm ? { host: sm.connectionKey ?? null, path: null, repo: sm.repo } : undefined;
      };
      const add = (node: RailNode, host: string | null, path: string | null, repo: RepoIdentity | undefined, extra?: Partial<ProjectMember>) =>
        out.push({ node, hostKey: host, hostLabel: node.hostLabel ?? null, path, repo, desktopName: d.name, ...extra });

      for (const node of graph.nodesOf(d.id)) {
        switch (node.kind) {
          case 'process': {
            const proc = procs.get(node.processId);
            const own = node.tile ? daemonPlaced(node.hostKey, node.activityId) : undefined;
            if (own) add(node, node.hostKey, own.path, own.repo, { projectName: own.name });
            else if (node.tile) {
              const path = proc?.startCwd ?? proc?.source?.cwd ?? proc?.lastPlace?.cwd ?? null;
              add(node, node.hostKey, path, launchIdentity(node.hostKey, path, proc?.startRepo ?? lastRepoAt(proc, path)));
            } else {
              const b = shellBinding(node.processId, node.hostKey);
              add(node, b?.host ?? node.hostKey, b?.path ?? null, b?.repo);
            }
            break;
          }
          case 'terminal': {
            const b = shellBinding(node.ownerProcessId, node.hostKey);
            const host = b?.host ?? node.hostKey;
            const own = daemonPlaced(host, node.activityId);
            if (own) add(node, host, own.path, own.repo, { projectName: own.name });
            else add(node, host, b?.path ?? null, b?.repo);
            break;
          }
          case 'agent': {
            const sessionId = node.threadKey.slice(node.threadKey.indexOf(':') + 1);
            const launch = agentLaunchOf(sessionId);
            const host = launch?.hostKey ?? node.hostKey;
            const path = launch?.launchCwd ?? null;
            add(node, host, path, launchIdentity(host, path));
            break;
          }
          case 'task': {
            const task = taskStore.tasksFor(d.id).find((t) => t.id === node.taskId);
            const path = task?.target.repoPath ?? null;
            add(node, node.hostKey, path, launchIdentity(node.hostKey, path));
            break;
          }
          case 'panel':
            add(node, node.hostKey, node.repoPath, launchIdentity(node.hostKey, node.repoPath));
            break;
        }
      }

      // Widget panels are Projects-only (§2.5): a binding to a repository, shown as a panel row.
      for (const panel of widgetPanelStore.panelsFor(d.id)) {
        const sm = sessionManagerStore.getSessionManager(panel.target.sessionManagerId);
        const host = sm?.connectionKey ?? shellBinding(panel.ownerProcessId, null)?.host ?? null;
        const node = {
          kind: 'panel',
          key: `panel:${panel.id}`,
          desktopId: d.id,
          hostKey: host,
          hostLabel: null,
          title: panel.kind.replace(/([a-z])([A-Z])/g, '$1 $2').toLowerCase(),
          detail: 'panel',
          status: 'quiet',
          facts: {},
          project: { repoPath: panel.target.repoPath },
          activate: { to: 'process', desktopId: d.id, processId: panel.ownerProcessId ?? '' },
          panelId: panel.id,
          repoPath: panel.target.repoPath
        } as RailNode;
        add(node, host, panel.target.repoPath, launchIdentity(host, panel.target.repoPath));
      }
    }
    return out;
  }

  /**
   * The runs every registered source lists (§6.6). A source asks for a path's project key through
   * `launchIdentity`, so a run's path is placed — and asked of its host — exactly as a tile's is.
   */
  const runContext = {
    projectKeyOf(hostKey: string | null, path: string): string | null | undefined {
      const repo = launchIdentity(hostKey, path);
      if (repo?.state === 'repo') return projectKeyOf(repo, hostKey);
      if (repo?.state === 'none') return folderKeyOf(hostKey, path);
      return repo ? null : undefined;
    }
  };
  function runsOf(): RunLine[] {
    void answers;
    return runLineSources.all.flatMap((source) => source.lines(runContext).map((line) => ({ ...line, source: source.id })));
  }

  const waiting = $derived(new Set(backlogStore.hosts.flatMap((h) => Object.values(h.items)
    .filter((i) => i.state === 'entered' || i.state === 'ready' || i.state === 'queued').map((i) => windowKeyOf(i.project, h.hostKey)))));
  const view = $derived.by<ProjectsView>(() => buildProjects(membersOf(), pins, projectRegistry.all, runsOf(), Date.now(), waiting));

  /** "Other terminals" unfolded: false until the user opens it; remembered as a UI preference. */
  let otherOpen = $state(false);
  let otherTouched = false;
  let otherLoaded = false;
  let otherLoading: Promise<void> | null = null;

  function persist() {
    if (pinsLoaded) send('ui:pref:set', { key: PREF_KEY_PROJECT_PINS, value: JSON.stringify(pins) });
  }

  /**
   * Pins are a flag on the host's registry entry now (§6.4). A pin kept in this window's
   * preferences (made before, or made while the host could not be reached) is handed to its host
   * by path, and dropped here once the host holds it.
   */
  const migrating = new Set<string>();
  function migratePins() {
    for (const pin of pins) {
      if (migrating.has(pin.projectKey) || !pin.path || !projectRegistry.canReach(pin.hostKey)) continue;
      migrating.add(pin.projectKey);
      void projectRegistry.pinPath(pin.hostKey, pin.path, true).then((refused) => {
        migrating.delete(pin.projectKey);
        if (refused) return;
        const next = pins.filter((p) => p.projectKey !== pin.projectKey);
        if (next.length === pins.length) return;
        pins = next;
        persist();
      });
    }
  }
  let migrationHooked = false;

  return {
    get view(): ProjectsView {
      return view;
    },
    get pins(): readonly ProjectPin[] {
      return pins;
    },
    /** Loads the pins once per page. Pins made before the load answers are kept and merged. */
    load(signal: AbortSignal): Promise<void> {
      loading ??= loadUiPrefs([PREF_KEY_PROJECT_PINS], (_k, value) => {
        let stored: ProjectPin[] = [];
        try {
          const parsed = value ? JSON.parse(value) : [];
          if (Array.isArray(parsed)) stored = parsed.filter((p) => p && typeof p.projectKey === 'string' && typeof p.path === 'string');
        } catch {
          stored = [];
        }
        const mine = new Set(pins.map((p) => p.projectKey));
        pins = [...pins, ...stored.filter((p) => !mine.has(p.projectKey))];
      }, { signal, label: 'projects' }).then((complete) => {
        pinsLoaded = complete;
        if (complete && pins.length > 0) persist();
        if (!complete) loading = null;
        if (complete) {
          migratePins();
          if (!migrationHooked) {
            migrationHooked = true;
            on('sm:connected', () => queueMicrotask(migratePins));
          }
        }
      });
      return loading;
    },
    get otherOpen(): boolean {
      return otherOpen;
    },
    /** Loads whether "Other terminals" was left open, once per page. A choice made before it answers wins. */
    loadOtherOpen(signal: AbortSignal): Promise<void> {
      otherLoading ??= loadUiPrefs([PREF_KEY_OTHER_TERMINALS_OPEN], (_k, value) => {
        if (!otherTouched) otherOpen = value === 'true';
      }, { signal, label: 'projects' }).then((complete) => {
        otherLoaded = complete;
        if (!complete) otherLoading = null;
        if (complete && otherTouched) send('ui:pref:set', { key: PREF_KEY_OTHER_TERMINALS_OPEN, value: String(otherOpen) });
      });
      return otherLoading;
    },
    setOtherOpen(value: boolean): void {
      otherTouched = true;
      if (otherOpen === value) return;
      otherOpen = value;
      if (otherLoaded) send('ui:pref:set', { key: PREF_KEY_OTHER_TERMINALS_OPEN, value: String(value) });
    },
    /** "Pin project": a repository the user wants listed even with nothing running in it. */
    pinRepo(repo: RepoIdentity, hostKey: string | null, hostLabel: string | null, uri?: string): boolean {
      const projectKey = projectKeyOf(repo, hostKey);
      if (!projectKey || pins.some((p) => p.projectKey === projectKey)) return false;
      pins = [...pins, {
        projectKey, name: projectNameOf(repo), hostKey, hostLabel,
        ...(uri ? { uri } : {}), path: repo.root ?? repo.mainRoot ?? '', verified: true
      }];
      persist();
      // Shown at once from here; the host's registry takes it over when it answers.
      if (pinsLoaded) migratePins();
      return true;
    },
    /** "Pin project" / "Pin the current folder": the host's registry pins the project the path is in. */
    pinPath(hostKey: string | null, path: string): Promise<string | null> {
      return projectRegistry.pinPath(hostKey, path, true);
    },
    unpin(projectKey: string): void {
      // The registry's pin on every host that holds one, and any pin this window still keeps.
      for (const entry of projectRegistry.all)
        if (entry.key === projectKey && entry.pinned)
          void projectRegistry.setPinned(entry, false).then((refused) => {
            if (refused) notificationStore.showToast(isUnconfirmed(refused) ? 'Unpin not confirmed' : 'Project not unpinned', refused, 'warning');
          });
      const next = pins.filter((p) => p.projectKey !== projectKey);
      if (next.length === pins.length) return;
      pins = next;
      persist();
    },
    /**
     * For a launch path (an agent's, a tile's): what its host has said about it, if anything — and
     * the host is asked when nothing has. The same rule every launch-bound rail node goes through.
     */
    identityOf(hostKey: string | null, path: string): RepoIdentity | undefined {
      void answers;
      return launchIdentity(hostKey, path);
    },
    isFolded(key: string): boolean {
      return folded.has(key);
    },
    setFolded(key: string, value: boolean): void {
      if (folded.has(key) === value) return;
      const next = new Set(folded);
      if (value) next.add(key);
      else next.delete(key);
      folded = next;
    },
    /** Test seam. */
    reset() {
      known.clear();
      identified.clear();
      asking.clear();
      wanted.clear();
      migrating.clear();
      folded = new Set();
      otherOpen = false;
      otherTouched = false;
      otherLoaded = false;
      otherLoading = null;
      pins = [];
      pinsLoaded = false;
      loading = null;
    }
  };
}

let store: ReturnType<typeof createProjectsStore> | null = null;

/** The app's Projects store, created on first use (after the rail graph it reads). */
export function projectsStore(): ReturnType<typeof createProjectsStore> {
  if (!store) {
    railGraph();
    store = withEffectRoot(createProjectsStore).value;
  }
  return store;
}
