/**
 * Pure readers for GitConflictWidget.
 *
 * Two producers write a conflict panel's `data`, and they disagree on casing:
 *
 *  - the PowerShell object (`Get-GitMergeState`, `BeagleGitConflict`): PascalCase all the way
 *    down — `ConflictedFiles: [{ Path, State }]`, `Rebase: { CurrentStep, TotalSteps, Done, Todo }`
 *    with entries `{ Action, Hash, Subject }`;
 *  - the `git:mergeState` RPC (restore refill, the nested view in the status panel, and the
 *    widget's own refresh after every action): camelCase through `JsonRpcProtocol`.
 *
 * The widget read the top level in both casings but the rebase block only in camelCase, so a
 * panel spawned by `Get-GitMergeState` during a rebase never showed its progress or plan.
 */

export interface RebaseEntry {
  action: string;
  hash: string;
  subject: string;
}

export interface RebaseView {
  isInteractive: boolean;
  currentStep: number;
  totalSteps: number;
  done: RebaseEntry[];
  todo: RebaseEntry[];
}

export interface MergeStateView {
  isMerging: boolean;
  isRebasing: boolean;
  isCherryPicking: boolean;
  isReverting: boolean;
  mergeHead: string;
  message: string;
  conflictedFiles: string[];
  rebase: RebaseView | null;
}

type Bag = Record<string, unknown>;

/** camelCase first: after a refresh it is the newer of the two. */
function pick(src: Bag, pascal: string): unknown {
  const camel = pascal[0].toLowerCase() + pascal.slice(1);
  return src[camel] ?? src[pascal];
}

function asBag(v: unknown): Bag | null {
  return v && typeof v === 'object' && !Array.isArray(v) ? (v as Bag) : null;
}

function str(v: unknown): string {
  return typeof v === 'string' ? v : '';
}

function num(v: unknown): number {
  return typeof v === 'number' && Number.isFinite(v) ? v : 0;
}

function rebaseEntries(v: unknown): RebaseEntry[] {
  if (!Array.isArray(v)) return [];
  const out: RebaseEntry[] = [];
  for (const raw of v) {
    const e = asBag(raw);
    if (!e) continue;
    out.push({ action: str(pick(e, 'Action')), hash: str(pick(e, 'Hash')), subject: str(pick(e, 'Subject')) });
  }
  return out;
}

export function extractRebase(v: unknown): RebaseView | null {
  const r = asBag(v);
  if (!r) return null;
  return {
    isInteractive: pick(r, 'IsInteractive') === true,
    currentStep: num(pick(r, 'CurrentStep')),
    totalSteps: num(pick(r, 'TotalSteps')),
    done: rebaseEntries(pick(r, 'Done')),
    todo: rebaseEntries(pick(r, 'Todo')),
  };
}

export function extractMergeState(data: Bag): MergeStateView {
  const files = pick(data, 'ConflictedFiles');
  return {
    isMerging: pick(data, 'IsMerging') === true,
    isRebasing: pick(data, 'IsRebasing') === true,
    isCherryPicking: pick(data, 'IsCherryPicking') === true,
    isReverting: pick(data, 'IsReverting') === true,
    mergeHead: str(pick(data, 'MergeHead')),
    message: str(pick(data, 'Message')),
    conflictedFiles: Array.isArray(files)
      ? files
          .map((f) => (typeof f === 'string' ? f : str(asBag(f) && pick(asBag(f)!, 'Path'))))
          .filter(Boolean)
      : [],
    rebase: extractRebase(pick(data, 'Rebase')),
  };
}
