/**
 * The Projects lens's grouping (spec v11 §6, phase 3): the same nodes the Sessions lens shows,
 * regrouped by repository → checkout. Pure: the store resolves each node's binding (its host, its
 * path and the `RepoIdentity` the daemon read for it) and this decides where it goes.
 *
 * - Key (§6.3): normalised `originUrl`, else host + `mainRoot`. One repository on two hosts is ONE
 *   project; it gets a checkout level only when it has more than one checkout.
 * - A terminal in no project is not a project (§6.6): one the daemon said is in no repository
 *   (`state: 'none'`) goes to `other` — ONE section at the bottom of the lens, folded by
 *   default. Only a PINNED folder is a project (keyed host + path, single-system, §6.4); an unpinned
 *   folder the registry recorded is not listed under Recent either. This reverses v11's "every folder
 *   is its own project", which filled the lens with a row per shell in `~` and `/tmp`.
 * - No identity yet (or a read that failed) is "Unknown repository" — never a guess. Grouped by
 *   host + path. The store asks the host for every path it can (`project.identify`), so this holds
 *   only what is in flight or could not be read.
 * - The registry (§6.4): what each host's daemon has seen. A registry project with something open is
 *   the open project (pinned if the registry says so); a pinned one with nothing open is an empty
 *   pinned project; the rest are Recent, most recently active first.
 * - Order: pinned, then alphabetical. Never by attention (the Inbox is for that).
 * - Runs (§6.6): each build/test/lint/CI run the window knows of is attributed to a project here, by
 *   the key its path resolved to, else (a run that names only its repository) by a project
 *   name only one project has; `selectRunLines` decides which of a project's runs are shown.
 * - A terminal is filed under ITS OWN project: the store binds a tile or an inline terminal by the place its
 *   daemon read for it (`processActivity.placeOf`), not its parent shell's. Such a binding may know the
 *   project and branch but not the checkout's root; it joins the checkout of that host and branch.
 * - A shell that only hosts an agent (`hostOnlyShells`) is no row of its own: its agent is listed straight
 *   under the agent's project, with its host as a chip, rather than under a row that names only the host.
 */
import type { RailNode } from './rail-nodes';
import type { RepoIdentity } from '$lib/types';
import type { RegistryProject } from '$lib/stores/project-registry.svelte';
import { selectRunLines, type RunLine } from './project-runs';

/** One node with where it is bound (§6.2): a shell by its current identity, the rest by launch. */
export interface ProjectMember {
  node: RailNode;
  hostKey: string | null;
  hostLabel: string | null;
  /** The bound path: the shell's cwd, the launch cwd, the task's or panel's repo path. */
  path: string | null;
  /** Undefined until the daemon has said: "Unknown repository". */
  repo: RepoIdentity | undefined;
  desktopName: string;
  /**
   * The project's name as the daemon gave it: set exactly when the binding came from the daemon's place for the
   * terminal, which may name no checkout root (then it joins its host and branch's checkout).
   */
  projectName?: string;
  /** The daemon found an agent CLI running in this terminal (`ProcessActivity.agent`). */
  agent?: boolean;
  /** Show its host on the row: the shell that named the host is not listed (`hostOnlyShells`). */
  showHost?: boolean;
}

/** A pin (§6.3): the host and path it was made on, and the project key it was made for. */
export interface ProjectPin {
  projectKey: string;
  name: string;
  hostKey: string | null;
  hostLabel: string | null;
  /** The profile URI that reaches the host, for "New session here". */
  uri?: string;
  path: string;
  /** Whether the root came from a verified identity: only then is New session offered. */
  verified: boolean;
}

export interface CheckoutGroup {
  key: string;
  hostKey: string | null;
  hostLabel: string | null;
  root: string;
  branch?: string;
  detached?: boolean;
  isLinkedWorktree: boolean;
  /** Set only when two checkouts would otherwise read the same (same host, same branch). */
  showPath: boolean;
  members: ProjectMember[];
}

export interface ProjectGroup {
  key: string;
  /** A git repository, or a folder in none (single-system). */
  kind: 'git' | 'folder';
  name: string;
  /** The owner/namespace, shown only when another project has the same name (§6.3). */
  owner?: string;
  originUrl?: string;
  pinned: boolean;
  pin?: ProjectPin;
  checkouts: CheckoutGroup[];
  /** Each host's registry entry for it, when its daemon has recorded it. */
  registry: RegistryProject[];
  /** Its builds, tests, lints and CI runs to show, already bounded (`selectRunLines`). */
  runs: RunLine[];
  /** How many more runs `selectRunLines` held back. */
  moreRuns: number;
}

/** A project in some host's registry with nothing open in it now. */
export interface RecentProject {
  key: string;
  kind: 'git' | 'folder';
  name: string;
  originUrl?: string;
  /** Most recent activity on any host (ISO). */
  lastActive: string;
  /** Each host's entry, most recently active first. */
  registry: RegistryProject[];
}

/** A folder whose repository is not known: Unknown repository, grouped by host + path. */
export interface FolderGroup {
  key: string;
  hostKey: string | null;
  hostLabel: string | null;
  path: string | null;
  members: ProjectMember[];
}

export interface ProjectsView {
  projects: ProjectGroup[];
  unknown: FolderGroup[];
  recent: RecentProject[];
  /** Terminals in no project (a folder in no repository, or no path): the folded "Other terminals". */
  other: ProjectMember[];
}

/**
 * A project's grouping key (§6.3). Null when the identity is not a repository. The daemon decides it
 * (`repo.projectKey`, the same key its `project.summary` and registry use), so the lens and the project
 * view group alike; this only qualifies a host-local key with the host (`windowKeyOf`). The rebuild
 * below is for an identity from a daemon that predates the field.
 */
export function projectKeyOf(repo: RepoIdentity | undefined, hostKey: string | null): string | null {
  if (!repo || repo.state !== 'repo') return null;
  if (repo.projectKey) return windowKeyOf(repo.projectKey, hostKey ?? 'local');
  if (repo.originUrl) return `origin:${repo.originUrl.toLowerCase()}`;
  const main = repo.mainRoot ?? repo.root;
  if (!main) return null;
  return `local:${hostKey ?? 'local'}|${main}`;
}

/**
 * The window's key for a host's registry key (§6.4): the daemon spells `repo:<mainRoot>` and
 * `folder:<path>`, and only the window knows the host's name to qualify them with. An origin key is
 * the same on every host.
 */
export function windowKeyOf(daemonKey: string, hostKey: string): string {
  if (daemonKey.startsWith('repo:')) return `local:${hostKey}|${daemonKey.slice(5)}`;
  if (daemonKey.startsWith('folder:')) return `folder:${hostKey}|${daemonKey.slice(7)}`;
  return daemonKey;
}

/** A folder project's key (§6.4): host + path, never merged across hosts. */
export function folderKeyOf(hostKey: string | null, path: string): string {
  return `folder:${hostKey ?? 'local'}|${path.length > 1 ? path.replace(/[\\/]+$/, '') : path}`;
}

function segments(originUrl: string): string[] {
  return originUrl.split(/[/:]/).filter(Boolean);
}

export function basename(path: string): string {
  const parts = path.split(/[\\/]/).filter(Boolean);
  return parts[parts.length - 1] ?? path;
}

/** A project's display name: the repository's last path segment, else its main root's folder. */
export function projectNameOf(repo: RepoIdentity): string {
  if (repo.originUrl) {
    const s = segments(repo.originUrl);
    if (s.length > 0) return s[s.length - 1].replace(/\.git$/i, '');
  }
  return basename(repo.mainRoot ?? repo.root ?? '');
}

function ownerOf(originUrl: string | undefined): string | undefined {
  if (!originUrl) return undefined;
  const s = segments(originUrl);
  return s.length >= 3 ? s[s.length - 2] : undefined;
}

const byName = (a: string, b: string) => a.localeCompare(b, undefined, { sensitivity: 'base' });

export function buildProjects(
  members: readonly ProjectMember[],
  pins: readonly ProjectPin[] = [],
  registry: readonly RegistryProject[] = [],
  runs: readonly RunLine[] = [],
  now = Date.now()
): ProjectsView {
  const projects = new Map<string, ProjectGroup>();
  const checkouts = new Map<string, CheckoutGroup>();
  const unknown = new Map<string, FolderGroup>();
  const other: ProjectMember[] = [];
  // A folder is a project only when it is pinned: by this window, or by its host's registry.
  const pinnedKeys = new Set([...pins.map((p) => p.projectKey), ...registry.filter((e) => e.pinned).map((e) => e.key)]);

  const folder = (into: Map<string, FolderGroup>, m: ProjectMember) => {
    const key = `${m.hostKey ?? 'local'}|${m.path ?? ''}`;
    let g = into.get(key);
    if (!g) {
      g = { key, hostKey: m.hostKey, hostLabel: m.hostLabel, path: m.path, members: [] };
      into.set(key, g);
    }
    g.members.push(m);
  };

  const hidden = hostOnlyShells(members);
  const deferred: Array<{ m: ProjectMember; p: ProjectGroup; repo: RepoIdentity; key: string }> = [];
  const checkoutFor = (p: ProjectGroup, key: string, m: ProjectMember, repo: RepoIdentity, root: string) => {
    const cKey = `${key}#${m.hostKey ?? 'local'}|${root}`;
    let c = checkouts.get(cKey);
    if (!c) {
      c = {
        key: cKey,
        hostKey: m.hostKey,
        hostLabel: m.hostLabel,
        root,
        branch: repo.branch,
        detached: repo.detached,
        isLinkedWorktree: !!repo.isLinkedWorktree,
        showPath: false,
        members: []
      };
      checkouts.set(cKey, c);
      p.checkouts.push(c);
    }
    return c;
  };

  for (const raw of members) {
    if (hidden.shells.has(raw)) continue;
    const m = hidden.children.has(raw) ? { ...raw, showHost: true } : raw;
    const repo = m.repo;
    const key = projectKeyOf(repo, m.hostKey);
    if (!repo || repo.state === 'error' || (repo.state === 'repo' && !key)) {
      folder(unknown, m);
      continue;
    }
    if (repo.state === 'none' || !key) {
      const fKey = m.path ? folderKeyOf(m.hostKey, m.path) : null;
      if (!m.path || !fKey || !pinnedKeys.has(fKey)) {
        // A raw terminal: in no repository and no pinned folder (§6.6).
        other.push(m);
        continue;
      }
      // A pinned folder in no repository is a project on its own host (§6.4).
      let fp = projects.get(fKey);
      if (!fp) {
        fp = { key: fKey, kind: 'folder', name: basename(m.path) || m.path, pinned: false, checkouts: [], registry: [], runs: [], moreRuns: 0 };
        projects.set(fKey, fp);
      }
      const fcKey = `${fKey}#`;
      let fc = checkouts.get(fcKey);
      if (!fc) {
        fc = { key: fcKey, hostKey: m.hostKey, hostLabel: m.hostLabel, root: m.path, isLinkedWorktree: false, showPath: false, members: [] };
        checkouts.set(fcKey, fc);
        fp.checkouts.push(fc);
      }
      fc.members.push(m);
      continue;
    }
    let p = projects.get(key);
    if (!p) {
      p = { key, kind: 'git', name: m.projectName || projectNameOf(repo), originUrl: repo.originUrl, pinned: false, checkouts: [], registry: [], runs: [], moreRuns: 0 };
      projects.set(key, p);
    } else if (!p.name && m.projectName) p.name = m.projectName;
    // Only the project and branch are known (the daemon's place names no path): placed once every rooted checkout is.
    if (!repo.root && m.projectName !== undefined) {
      deferred.push({ m, p, repo, key });
      continue;
    }
    checkoutFor(p, key, m, repo, repo.root ?? repo.mainRoot ?? m.path ?? '').members.push(m);
  }
  // A rootless binding joins the checkout of its host and branch; with none, it is a checkout of its own.
  for (const { m, p, repo, key } of deferred) {
    const same = p.checkouts.find((c) => (c.hostKey ?? 'local') === (m.hostKey ?? 'local') && c.branch === repo.branch && !!c.detached === !!repo.detached);
    (same ?? checkoutFor(p, key, m, repo, repo.mainRoot ?? m.path ?? '')).members.push(m);
  }

  for (const pin of pins) {
    const p = projects.get(pin.projectKey);
    if (p) {
      p.pinned = true;
      p.pin = pin;
    } else {
      projects.set(pin.projectKey, {
        key: pin.projectKey, kind: pin.projectKey.startsWith('folder:') ? 'folder' : 'git', name: pin.name,
        pinned: true, pin, checkouts: [], registry: [], runs: [], moreRuns: 0
      });
    }
  }

  // The registry: an open project learns it is recorded (and pinned); a pinned one with nothing
  // open is an empty pinned project; anything else is Recent — except an unpinned folder, which is
  // where a raw terminal once was, not a project (§6.6).
  const recent = new Map<string, RecentProject>();
  for (const entry of registry) {
    const open = projects.get(entry.key);
    if (open) {
      open.registry.push(entry);
      if (entry.pinned) {
        open.pinned = true;
        open.pin ??= pinOf(entry);
      }
      continue;
    }
    if (entry.pinned) {
      projects.set(entry.key, {
        key: entry.key, kind: entry.kind, name: entry.name, originUrl: entry.originUrl ?? undefined,
        pinned: true, pin: pinOf(entry), checkouts: [], registry: [entry], runs: [], moreRuns: 0
      });
      continue;
    }
    if (entry.kind === 'folder') continue;
    const r = recent.get(entry.key);
    if (r) {
      r.registry.push(entry);
      if (entry.lastActive > r.lastActive) r.lastActive = entry.lastActive;
    } else {
      recent.set(entry.key, {
        key: entry.key, kind: entry.kind, name: entry.name, originUrl: entry.originUrl ?? undefined,
        lastActive: entry.lastActive, registry: [entry]
      });
    }
  }
  for (const p of projects.values()) if (p.registry.length > 1 && p.pin && p.registry.some((e) => e.pinned)) {
    // Several hosts recorded it: the pin's New session goes where it was most recently active.
    const best = [...p.registry].filter((e) => e.pinned).sort((a, b) => b.lastActive.localeCompare(a.lastActive))[0];
    if (best && !pins.some((x) => x.projectKey === p.key)) p.pin = pinOf(best);
  }
  for (const r of recent.values()) r.registry.sort((a, b) => b.lastActive.localeCompare(a.lastActive));

  // Same name, different repository: the owner tells them apart (§6.3).
  const names = new Map<string, number>();
  for (const p of projects.values()) names.set(p.name.toLowerCase(), (names.get(p.name.toLowerCase()) ?? 0) + 1);
  for (const p of projects.values()) {
    if ((names.get(p.name.toLowerCase()) ?? 0) > 1) p.owner = ownerOf(p.originUrl) ?? p.checkouts[0]?.hostLabel ?? undefined;
  }

  // Same host and branch, two checkouts: each shows its path.
  for (const p of projects.values()) {
    const seen = new Map<string, CheckoutGroup[]>();
    for (const c of p.checkouts) {
      const k = `${c.hostKey ?? 'local'}|${c.branch ?? ''}`;
      seen.set(k, [...(seen.get(k) ?? []), c]);
    }
    for (const group of seen.values()) if (group.length > 1) for (const c of group) c.showPath = true;
    p.checkouts.sort((a, b) => byName(a.hostLabel ?? '', b.hostLabel ?? '') || byName(a.branch ?? '', b.branch ?? '') || byName(a.root, b.root));
  }

  attachRuns(projects, runs, now);

  const ordered = [...projects.values()].sort(
    (a, b) => Number(b.pinned) - Number(a.pinned) || byName(a.name, b.name) || byName(a.owner ?? '', b.owner ?? '')
  );
  const folders = (m: Map<string, FolderGroup>) =>
    [...m.values()].sort((a, b) => byName(a.hostLabel ?? '', b.hostLabel ?? '') || byName(a.path ?? '', b.path ?? ''));

  const recents = [...recent.values()].sort((a, b) => b.lastActive.localeCompare(a.lastActive) || byName(a.name, b.name));
  other.sort((a, b) => byName(a.desktopName, b.desktopName) || byName(a.node.title ?? '', b.node.title ?? ''));
  return { projects: ordered, unknown: folders(unknown), recent: recents, other };
}

/**
 * The shells that are no row of their own in the Projects lens: a shell (a PowerShell tab, not a tile) whose
 * live inline terminals are all agents the daemon detected, and that is itself quiet or busy only with them —
 * no failure, no question, no interruption, not exited or cut off. Such a row named only its host, and filed the
 * agent under the shell's own directory; the agent is listed under its own project instead, carrying the host
 * (`children`). A shell running anything else, or with something to say, keeps its row.
 */
export function hostOnlyShells(members: readonly ProjectMember[]): { shells: Set<ProjectMember>; children: Set<ProjectMember> } {
  const agents = new Map<string, ProjectMember[]>();
  const busy = new Set<string>();
  for (const m of members) {
    if (m.node.kind !== 'terminal') continue;
    const owner = m.node.ownerProcessId;
    if (m.agent) agents.set(owner, [...(agents.get(owner) ?? []), m]);
    else busy.add(owner);
  }
  const shells = new Set<ProjectMember>();
  const children = new Set<ProjectMember>();
  for (const m of members) {
    const n = m.node;
    if (n.kind !== 'process' || n.tile || busy.has(n.processId)) continue;
    const hosted = agents.get(n.processId);
    if (!hosted || n.interruption || n.lastFailure || (n.status !== 'quiet' && n.status !== 'working')) continue;
    shells.add(m);
    for (const c of hosted) children.add(c);
  }
  return { shells, children };
}

/**
 * Hands each run to its project (§6.6): by the project key its path resolved to; else, for a run that
 * names only its repository (one on another machine), to the one git project of that name —
 * two projects of one name get neither, never a guess. A run whose project is not listed is not shown.
 */
function attachRuns(projects: Map<string, ProjectGroup>, runs: readonly RunLine[], now: number): void {
  if (runs.length === 0) return;
  const byName = new Map<string, ProjectGroup | null>();
  for (const p of projects.values()) {
    if (p.kind !== 'git') continue;
    const n = p.name.toLowerCase();
    byName.set(n, byName.has(n) ? null : p);
  }
  const per = new Map<ProjectGroup, RunLine[]>();
  for (const run of runs) {
    const p = run.projectKey ? projects.get(run.projectKey)
      : run.repoName ? byName.get(run.repoName.toLowerCase()) ?? undefined : undefined;
    if (!p) continue;
    per.set(p, [...(per.get(p) ?? []), run]);
  }
  for (const [p, list] of per) {
    const { lines, more } = selectRunLines(list, now);
    p.runs = lines;
    p.moreRuns = more;
  }
}

/** A registry entry's pin: its most recently active checkout on its host. */
export function pinOf(entry: RegistryProject): ProjectPin {
  const latest = [...entry.checkouts].sort((a, b) => b.lastActive.localeCompare(a.lastActive))[0];
  return {
    projectKey: entry.key,
    name: entry.name,
    hostKey: entry.hostKey === 'local' ? null : entry.hostKey,
    hostLabel: null,
    path: latest?.root ?? entry.folder ?? entry.mainRoot ?? '',
    verified: true
  };
}

/** A pinned project with nothing in it: Enter starts "New session here" (§6, row contract). */
export function isEmptyPinned(p: ProjectGroup): boolean {
  return p.pinned && p.checkouts.length === 0;
}
