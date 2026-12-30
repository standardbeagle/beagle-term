/**
 * The branches of a project whose work is not merged, as each host's daemon last answered (`backlog:branches`). The daemon says what
 * is left over and holds new work up; this holds its answer, and asks for a merge or a drop. How many there are comes with the
 * backlog's own state (`BacklogHost.branches`).
 */
import { flushSync } from 'svelte';
import { hostRoutes } from './host-routes';
import { tryRequest } from './rpc';

export type BranchStanding = 'leftover' | 'proposed' | 'at-work' | 'untold';

export interface ProjectBranch {
  name: string;
  tip: string;
  standing: BranchStanding;
  /** Null: could not be read. */
  commits: number | null;
  uncommitted: number | null;
  /** The branch its commits are counted against; null: the default one. */
  target: string | null;
  changedAt: number | null;
  by: string | null;
  request: { number: number; state: string; url: string | null } | null;
  /** False: whether it has a pull request could not be read. */
  requestTold: boolean;
}

export interface ProjectBranchList { branches: ProjectBranch[]; problem: string | null }

/** Git and GitHub are asked on the way; a drop also copies the commits and asks the remote. */
const TIMEOUT_MS = 60_000;
const STANDINGS: readonly string[] = ['leftover', 'proposed', 'at-work'];

const text = (v: unknown): string | null => (typeof v === 'string' && v !== '' ? v : null);
const whole = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);

function parseBranch(raw: unknown): ProjectBranch[] {
  const r = (raw && typeof raw === 'object' ? raw : {}) as Record<string, unknown>;
  const [name, tip] = [text(r.name), text(r.tip)];
  if (!name || !tip) return [];
  const q = r.request as Record<string, unknown> | null | undefined;
  const number = whole(q?.number);
  return [{
    name, tip, commits: whole(r.commits), uncommitted: whole(r.uncommitted), target: text(r.target), changedAt: whole(r.changedAt), by: text(r.by),
    // A standing this window does not know is not one it may call merged or safe.
    standing: STANDINGS.includes(r.standing as string) ? (r.standing as BranchStanding) : 'untold',
    request: number === null ? null : { number, state: text(q?.state) ?? '', url: text(q?.url) },
    requestTold: r.requestTold === true
  }];
}

function createBranchesStore() {
  let lists = $state.raw<Record<string, ProjectBranchList>>({});
  let errors = $state.raw<Record<string, string>>({});
  /** The question that counts for a project: the answer to an older one changes nothing. */
  const asking = new Map<string, symbol>();
  const keyOf = (hostKey: string, project: string) => `${hostKey}\n${project}`;
  const ask = async (hostKey: string, type: string, params: Record<string, unknown>) =>
    hostRoutes.reaches(hostKey)
      ? tryRequest<Record<string, unknown>>(type, { sessionManagerId: hostRoutes.idOf(hostKey), ...params }, { timeoutMs: TIMEOUT_MS })
      : { ok: false as const, error: new Error('That host is not connected') };

  async function load(hostKey: string, project: string): Promise<void> {
    const key = keyOf(hostKey, project);
    const mine = Symbol();
    asking.set(key, mine);
    const r = await ask(hostKey, 'backlog:branches', { project });
    if (asking.get(key) !== mine) return;
    asking.delete(key);
    const { [key]: _before, ...rest } = errors;
    errors = r.ok ? rest : { ...rest, [key]: r.error.message };
    if (r.ok) lists = { ...lists, [key]: { branches: (Array.isArray(r.value.branches) ? r.value.branches : []).flatMap(parseBranch), problem: text(r.value.problem) } };
    flushSync();
  }

  /** Null when it was done, else why not. */
  async function act(type: string, hostKey: string, project: string, params: Record<string, unknown>): Promise<string | null> {
    const r = await ask(hostKey, type, { project, ...params });
    void load(hostKey, project);
    return r.ok ? null : r.error.message;
  }

  return {
    of: (hostKey: string, project: string): ProjectBranchList | null => lists[keyOf(hostKey, project)] ?? null,
    error: (hostKey: string, project: string): string | null => errors[keyOf(hostKey, project)] ?? null,
    load,
    /** Has an agent merge it, before all else in the project. */
    merge: (hostKey: string, project: string, b: ProjectBranch) => act('backlog:mergeBranch', hostKey, project, { branch: b.name }),
    /** Has one agent settle all that is left over. */
    settleAll: (hostKey: string, project: string) => act('backlog:settleBranches', hostKey, project, {}),
    /** Gives up what the user saw: the daemon refuses when the branch has moved on since. */
    drop: (hostKey: string, project: string, b: ProjectBranch, reason: string) => act('backlog:dropBranch', hostKey, project, { branch: b.name, tip: b.tip, reason }),
    /** Tests only. */
    reset() { lists = {}; errors = {}; asking.clear(); }
  };
}

export const branchesStore = createBranchesStore();
