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
  /** The commit being moved, and where the commits are moved to. Empty when the host did not say. */
  currentCommit: string;
  currentSubject: string;
  ontoCommit: string;
  ontoSubject: string;
  /** The branch at `ontoCommit`, when exactly one is there. */
  ontoName: string;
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

/** Newer git writes a plan line as `pick <hash> # <subject>`; the `# ` is not part of the subject. */
function rebaseEntries(v: unknown): RebaseEntry[] {
  if (!Array.isArray(v)) return [];
  const out: RebaseEntry[] = [];
  for (const raw of v) {
    const e = asBag(raw);
    if (!e) continue;
    out.push({ action: str(pick(e, 'Action')), hash: str(pick(e, 'Hash')), subject: str(pick(e, 'Subject')).replace(/^# /, '') });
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
    currentCommit: str(pick(r, 'CurrentCommit')),
    currentSubject: str(pick(r, 'CurrentSubject')),
    ontoCommit: str(pick(r, 'OntoCommit')),
    ontoSubject: str(pick(r, 'OntoSubject')),
    ontoName: str(pick(r, 'OntoName')),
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

/** One side of a conflict, in words. */
export interface ConflictSide {
  /** Reads after "From" and "Use": "main", "your commit". */
  name: string;
  /** Which commit that is; empty when the conflict markers' own label is all there is. */
  detail: string;
}

function commitText(hash: string, subject: string): string {
  return [hash.slice(0, 7), subject && `"${subject}"`].filter(Boolean).join(' ');
}

/**
 * What git's "ours" and "theirs" are in the operation at hand. In a rebase git replays your commits
 * on top of the other branch, so "ours" is that branch and "theirs" is YOUR commit: the opposite of
 * a merge, and of what the words say. The sides are named by where they come from instead.
 */
export function conflictSides(state: MergeStateView): { ours: ConflictSide; theirs: ConflictSide } {
  const side = (name: string, detail = ''): ConflictSide => ({ name, detail });
  // A merge first: a rebase that keeps merge commits can stop inside one.
  if (state.isMerging) return { ours: side('your branch'), theirs: side('the merged branch') };
  if (state.isRebasing) {
    const r = state.rebase;
    const onto = r ? commitText(r.ontoCommit, r.ontoSubject) : '';
    return {
      ours: side(
        r?.ontoName || 'the new base',
        // From the second commit on, this side also holds the ones already moved.
        r && r.currentStep > 1 ? [onto, 'your commits moved so far'].filter(Boolean).join(' + ') : onto,
      ),
      theirs: side('your commit', r ? commitText(r.currentCommit, r.currentSubject) : ''),
    };
  }
  if (state.isCherryPicking) return { ours: side('your branch'), theirs: side('the picked commit') };
  if (state.isReverting) return { ours: side('your branch'), theirs: side('the revert') };
  return { ours: side('current'), theirs: side('incoming') };
}

/** Whether git is in the middle of something the conflict view can continue or abort. */
export function operationInProgress(state: MergeStateView): boolean {
  return state.isMerging || state.isRebasing || state.isCherryPicking;
}
