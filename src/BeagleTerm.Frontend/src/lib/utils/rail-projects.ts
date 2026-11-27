/**
 * The Projects lens's grouping (spec v11 §6, phase 3): the same nodes the Sessions lens shows,
 * regrouped by repository → checkout. Pure: the store resolves each node's binding (its host, its
 * path and the `RepoIdentity` the daemon read for it) and this decides where it goes.
 *
 * - Key (§6.3): normalised `originUrl`, else host + `mainRoot`. One repository on two hosts is ONE
 *   project; it gets a checkout level only when it has more than one checkout.
 * - No identity yet (or a read that failed) is "Unknown repository" — never a guess. `state: 'none'`
 *   is "No repository". Both are grouped by host + path.
 * - Order: pinned, then alphabetical. Never by attention (the Inbox is for that).
 */
import type { RailNode } from './rail-nodes';
import type { RepoIdentity } from '$lib/types';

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
  name: string;
  /** The owner/namespace, shown only when another project has the same name (§6.3). */
  owner?: string;
  originUrl?: string;
  pinned: boolean;
  pin?: ProjectPin;
  checkouts: CheckoutGroup[];
}

/** A folder: Unknown repository or No repository, grouped by host + path. */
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
  noRepo: FolderGroup[];
}

/** A project's grouping key (§6.3). Null when the identity is not a repository. */
export function projectKeyOf(repo: RepoIdentity | undefined, hostKey: string | null): string | null {
  if (!repo || repo.state !== 'repo') return null;
  if (repo.originUrl) return `origin:${repo.originUrl.toLowerCase()}`;
  const main = repo.mainRoot ?? repo.root;
  if (!main) return null;
  return `local:${hostKey ?? 'local'}|${main}`;
}

function segments(originUrl: string): string[] {
  return originUrl.split(/[/:]/).filter(Boolean);
}

function basename(path: string): string {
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

export function buildProjects(members: readonly ProjectMember[], pins: readonly ProjectPin[] = []): ProjectsView {
  const projects = new Map<string, ProjectGroup>();
  const checkouts = new Map<string, CheckoutGroup>();
  const unknown = new Map<string, FolderGroup>();
  const noRepo = new Map<string, FolderGroup>();

  const folder = (into: Map<string, FolderGroup>, m: ProjectMember) => {
    const key = `${m.hostKey ?? 'local'}|${m.path ?? ''}`;
    let g = into.get(key);
    if (!g) {
      g = { key, hostKey: m.hostKey, hostLabel: m.hostLabel, path: m.path, members: [] };
      into.set(key, g);
    }
    g.members.push(m);
  };

  for (const m of members) {
    const repo = m.repo;
    const key = projectKeyOf(repo, m.hostKey);
    if (!repo || repo.state === 'error' || (repo.state === 'repo' && !key)) {
      folder(unknown, m);
      continue;
    }
    if (repo.state === 'none' || !key) {
      folder(noRepo, m);
      continue;
    }
    let p = projects.get(key);
    if (!p) {
      p = { key, name: projectNameOf(repo), originUrl: repo.originUrl, pinned: false, checkouts: [] };
      projects.set(key, p);
    }
    const root = repo.root ?? repo.mainRoot ?? m.path ?? '';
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
    c.members.push(m);
  }

  for (const pin of pins) {
    const p = projects.get(pin.projectKey);
    if (p) {
      p.pinned = true;
      p.pin = pin;
    } else {
      projects.set(pin.projectKey, { key: pin.projectKey, name: pin.name, pinned: true, pin, checkouts: [] });
    }
  }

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

  const ordered = [...projects.values()].sort(
    (a, b) => Number(b.pinned) - Number(a.pinned) || byName(a.name, b.name) || byName(a.owner ?? '', b.owner ?? '')
  );
  const folders = (m: Map<string, FolderGroup>) =>
    [...m.values()].sort((a, b) => byName(a.hostLabel ?? '', b.hostLabel ?? '') || byName(a.path ?? '', b.path ?? ''));

  return { projects: ordered, unknown: folders(unknown), noRepo: folders(noRepo) };
}

/** A pinned project with nothing in it: Enter starts "New session here" (§6, row contract). */
export function isEmptyPinned(p: ProjectGroup): boolean {
  return p.pinned && p.checkouts.length === 0;
}
