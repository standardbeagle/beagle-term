/**
 * An agent chat's place (docs/design/agent-chat-improvements.md §6.3) as the daemon that runs the agent reads it:
 * the agent's working directory, the repository there, its branch, and a git summary. The daemon decides all of it
 * (`ChatPlaces`); this module only validates what arrived and words it for the chip.
 *
 * `git` absent or null is UNKNOWN — the host has the summary off (`BEAGLE_CHAT_GIT=off`), the read ran over its
 * budget, or it has not been read yet — and is shown as "–", never as clean.
 */
import type { RepoIdentity } from '$lib/types/terminal';

export interface ChatGitSummary {
  dirty: number;
  untracked: number;
  /** Commits ahead of the upstream; null when there is no upstream (or HEAD is detached). */
  ahead: number | null;
  behind: number | null;
}

export interface ChatPlace {
  cwd: string;
  /** The working tree's root; absent outside a repository. */
  root?: string;
  /** The project's name (a linked worktree names its main repository's project). */
  project?: string;
  projectKey?: string;
  /** A short folder label, only when there is no project. */
  folder?: string;
  branch?: string;
  isLinkedWorktree: boolean;
  detached: boolean;
  git: ChatGitSummary | null;
}

const str = (v: unknown): string | undefined => (typeof v === 'string' && v.length > 0 ? v : undefined);
const count = (v: unknown): number | null =>
  typeof v === 'number' && Number.isFinite(v) && v >= 0 ? Math.floor(v) : null;

/** A wire `place` read defensively: anything malformed is no place at all. */
export function parseChatPlace(raw: unknown): ChatPlace | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const cwd = str(r.cwd);
  if (!cwd) return null;
  let git: ChatGitSummary | null = null;
  if (r.git && typeof r.git === 'object') {
    const g = r.git as Record<string, unknown>;
    const dirty = count(g.dirty);
    const untracked = count(g.untracked);
    if (dirty !== null && untracked !== null) git = { dirty, untracked, ahead: count(g.ahead), behind: count(g.behind) };
  }
  return {
    cwd,
    root: str(r.root),
    project: str(r.project),
    projectKey: str(r.projectKey),
    folder: str(r.folder),
    branch: str(r.branch),
    isLinkedWorktree: r.isLinkedWorktree === true,
    detached: r.detached === true,
    git
  };
}

/** The last segment of a path, either separator. */
function baseName(path: string): string {
  const trimmed = path.replace(/[\\/]+$/, '');
  const cut = Math.max(trimmed.lastIndexOf('/'), trimmed.lastIndexOf('\\'));
  return (cut >= 0 ? trimmed.slice(cut + 1) : trimmed) || path;
}

export interface ChatPlaceView {
  /** "project" in a repository, else the folder label. */
  name: string;
  /** The branch, "detached" for a detached HEAD, else null (outside a repository). */
  branch: string | null;
  /** Whether a git summary applies at all: only inside a repository. */
  inRepo: boolean;
  /** The summary's marks, in order — "●3", "+2", "↑2", "↓1"; empty when clean or unknown. */
  marks: string[];
  /** "–" when the summary is unknown, "✓" when known and clean, else null (the marks say it). */
  state: '–' | '✓' | null;
  /** Inline text: "project · branch ●3 ↑2 ↓1" or the folder. */
  text: string;
  /** A longer description for a tooltip and screen readers. */
  title: string;
}

/** How the chip words a place. Pure: the daemon decided every fact it shows. */
export function formatChatPlace(place: ChatPlace): ChatPlaceView {
  const inRepo = !!place.root;
  const name = place.project ?? place.folder ?? baseName(place.cwd);
  const branch = inRepo ? (place.branch ?? (place.detached ? 'detached' : null)) : null;
  const marks: string[] = [];
  let state: ChatPlaceView['state'] = null;
  if (inRepo) {
    const g = place.git;
    if (!g) state = '–';
    else {
      if (g.dirty > 0) marks.push(`●${g.dirty}`);
      if (g.untracked > 0) marks.push(`+${g.untracked}`);
      if (g.ahead) marks.push(`↑${g.ahead}`);
      if (g.behind) marks.push(`↓${g.behind}`);
      if (marks.length === 0) state = '✓';
    }
  }
  const head = branch ? `${name} · ${branch}` : name;
  const tail = state ?? marks.join(' ');
  const text = tail ? `${head} ${tail}` : head;

  const parts = [place.cwd];
  if (inRepo) {
    if (place.isLinkedWorktree) parts.push('linked worktree');
    if (place.detached) parts.push('detached HEAD');
    const g = place.git;
    if (!g) parts.push('git state unknown');
    else {
      parts.push(`${g.dirty} changed, ${g.untracked} untracked`);
      if (g.ahead === null && g.behind === null) parts.push('no upstream');
      else parts.push(`${g.ahead ?? 0} ahead, ${g.behind ?? 0} behind`);
    }
  }
  return { name, branch, inRepo, marks, state, text, title: parts.join(' — ') };
}

/**
 * The place as the repository identity the rail, the dock and pane titles already read (`processWhere`): what the
 * daemon said about the agent's directory, so nothing has to ask about it again. Undefined outside a repository.
 */
export function placeRepoIdentity(place: ChatPlace): RepoIdentity | undefined {
  if (!place.root) return undefined;
  return {
    state: 'repo',
    root: place.root,
    ...(place.branch ? { branch: place.branch } : {}),
    isLinkedWorktree: place.isLinkedWorktree,
    detached: place.detached,
    ...(place.projectKey ? { projectKey: place.projectKey } : {})
  } as RepoIdentity;
}
