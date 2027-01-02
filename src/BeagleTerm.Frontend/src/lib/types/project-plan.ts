/**
 * The planning screens' data as the daemons send it (src/BeagleTerm.Capabilities: ProjectOverviewContracts.cs,
 * ProjectWorkContracts.cs, WorkPieceContracts.cs, NeedsYouContracts.cs, MachineOutlookContracts.cs,
 * AccountOutlookContracts.cs; `backlog.plan` is written by BacklogRpcHandler.PlanWire). Parsed by
 * utils/project-plan-parse.ts, so a field that was left out is null here and a list is never missing.
 *
 * Times are epoch milliseconds. Null is "not known" and never zero.
 *
 * A word the page does not know (a newer daemon's) is kept as text: `(string & {})` lets the known ones complete.
 */
import type { GoalSuggestion, WorkGoal } from './project-goals';

type Word<T extends string> = T | (string & {});

/** One host's answer to a read, as `project:summary` gives them: a result, or why there is none. */
export interface PlanHost<T> {
  hostKey: string;
  label: string;
  kind: string;
  result: T | null;
  error: string | null;
  /** Its daemon is older than the question. */
  unsupported: boolean;
  /** It is not connected now, so it was not asked. */
  away?: boolean;
}

// ---- a piece of work --------------------------------------------------------------------------------------

export type StepId = 'task' | 'branch' | 'pull-request' | 'checks' | 'merge';
export type StageState = Word<
  | 'waits-for-user' | 'working' | 'idle' | 'queued' | 'checks-running' | 'checks-failed' | 'changes-requested'
  | 'conflicts' | 'in-merge-queue' | 'stalled' | 'passed' | 'draft' | 'open' | 'resting'>;

export interface WorkStage {
  at: Word<StepId>;
  state: StageState;
  done: string[];
  /** Of `stalled`: since when every read found its checks or the merge queue the same. */
  since: number | null;
  /** No agent is on it, nothing runs for it, and it has not changed for a day. */
  unattended: boolean;
}

export interface WorkFinish {
  state: Word<'estimated' | 'longer-than-usual' | 'no-basis'>;
  startedAt: number | null;
  /** How many merged pull requests the estimate rests on. */
  longer: number;
  halfBy: number | null;
  mostBy: number | null;
}

/** What proves that a part belongs to its piece. */
export type LinkProof = Word<'itself' | 'branch' | 'terminal' | 'pull-request' | 'backlog' | 'seen' | 'user'>;

export interface PieceTerminal { processId: string; name: string; agent: string | null; state: string; startedAt: number; by: LinkProof }
export interface PieceEarlierAgent {
  processId: string; name: string; agent: string; now: Word<'ended' | 'quit' | 'left'>;
  firstSeenAt: number; lastSeenAt: number; by: LinkProof;
}
/** `processId`: the terminal it runs in, which is one part with it. */
export interface PieceBacklogItem { id: string; title: string; state: string; priority: string; by: LinkProof; processId: string | null }
export interface PieceIssue { number: number; title: string; url: string | null; by: LinkProof }
export interface PieceTask { id: string; title: string | null; status: string | null; by: LinkProof }

/** The user's word on whether `part` (`pr:`, `item:`, `terminal:` or `task:` and an id) belongs to `piece`. Kept on one host. */
export interface WorkCorrection { part: string; piece: string; belongs: boolean; at: number; version: string }
/** What `piece:correct` did. */
export interface WorkCorrectionChange { set: WorkCorrection | null; removed: WorkCorrection[] }

export interface WorkPiece {
  id: string;
  title: string;
  titleFrom: Word<'pull-request' | 'task' | 'backlog' | 'branch' | 'terminal'>;
  branch: string | null;
  mergedBefore: { number: number; title: string; mergedAt: number; by: LinkProof } | null;
  folders: string[];
  pullRequests: Array<{ number: number; by: LinkProof }>;
  terminals: PieceTerminal[];
  earlier: PieceEarlierAgent[];
  earlierTotal: number;
  backlog: PieceBacklogItem[];
  issues: PieceIssue[];
  issuesMore: boolean;
  tasks: PieceTask[];
  finish: WorkFinish | null;
  stage: WorkStage | null;
  /** Null: it has not begun, or its daemon does not say it. */
  late: WorkLate | null;
  /** The goal the user put it under. */
  goal: WorkGoal | null;
  /** The user's last choice of a goal for it, by its version; there too where they chose none. Null: nobody chose. */
  goalChoice: string | null;
  /** What the user corrected about its parts, on what they took away too. */
  corrections: WorkCorrection[];
  /** The goals agents suggested for it, which the user has not answered. */
  suggestions: GoalSuggestion[];
}

/** Whether a piece is late, as the daemon judges it. It alone never makes a piece the user's. */
export interface WorkLate {
  state: Word<'late' | 'in-time' | 'no-basis'>;
  /** `date`: of the milestone of an issue it closes. `usual`: the time in which 8 in 10 merged pull requests were done. */
  by: Word<'date' | 'usual'> | null;
  /** It is late from here on. */
  limitAt: number | null;
  /** By `usual`: how many merged pull requests that rests on. */
  samples: number | null;
  /** By `date`: whose date it is. */
  milestone: string | null;
  /** By `date`: the goal whose day it is, where it is a goal's and not a milestone's. */
  goal: string | null;
  missing: Word<'too-few-merged' | 'merged-not-read' | 'start-unknown' | 'start-not-read'> | null;
  /** How long at least an agent on it waited for the user. Part of the time it has been open, and not taken off. */
  waitedMs: number | null;
  /** It closes more issues than were read: one of the others may have an earlier date. */
  ofThoseRead: boolean;
}

// ---- what waits ---------------------------------------------------------------------------------------------

export type AttentionKind = Word<
  | 'question' | 'decision' | 'permission' | 'waiting' | 'outage'
  | 'notice' | 'checks-failed' | 'changes-requested' | 'conflicts' | 'not-merged' | 'quiet'>;

export interface AttentionItem {
  kind: AttentionKind;
  title: string;
  since: number;
  /** The host's own key of the project; null for the host's own, and for a terminal in no project. */
  key: string | null;
  project: string | null;
  /** Read off a screen by a model: show it as a guess. */
  guess: boolean;
  noticeId: string | null;
  surfaceId: string | null;
  /** The backlog item whose plan asks; it is answered there. */
  itemId: string | null;
  number: number | null;
  url: string | null;
  readAt: number | null;
  owner: { processId: string; name: string; agent: string | null } | null;
}

export interface Attention {
  at: number;
  /** The daemon that says so. */
  daemonInstanceId: string;
  needsYouTotal: number;
  forAgentsTotal: number;
  /** More pull requests are open than were read, so there may be more for agents. */
  forAgentsAtLeast: boolean;
  /** Live terminals whose folder did not answer: which project they are in is not known. */
  terminalsNotPlaced: number;
  /** Projects on GitHub that were never read, or whose last read failed. */
  projectsNotRead: number;
  needsYou: AttentionItem[];
  forAgents: AttentionItem[];
}

// ---- project.overview -----------------------------------------------------------------------------------------

/** What a source came to, in its own words of state; a null state: not read yet. */
export interface SourceRead {
  state: string | null;
  text: string | null;
  readAt: number | null;
  /** When a source that is paused is read again; null where that is not said. */
  resumesAt: number | null;
}

export interface OverviewCounts {
  needsYou: number;
  forAgents: number;
  running: number;
  queued: number;
  unattended: number;
  /** Null: none of its pieces could be judged, or the daemon does not say it. */
  late: number | null;
  /** Null: the source was never read, which is not zero. */
  pullRequests: number | null;
  drafts: number | null;
  issues: number | null;
  tasks: number | null;
  /** The counts above, by name, and `piecesTotal`, that are only the least there is. */
  atLeast: string[];
}

export interface ProjectOverview {
  key: string;
  name: string;
  url: string | null;
  github: SourceRead;
  tasks: SourceRead;
  counts: OverviewCounts;
  piecesTotal: number;
  next: { pieceId: string; title: string; finish: WorkFinish } | null;
  /** At most 12 of `piecesTotal`. */
  pieces: WorkPiece[];
}

export interface OverviewResult {
  at: number;
  daemonInstanceId: string;
  /** Of all its projects, those being read now: above 0, a later ask knows more. */
  reading: number;
  projectsTotal: number;
  /** Why the pieces are shown without their goals; null when these could be read. */
  goalsText: string | null;
  attention: Attention;
  projects: ProjectOverview[];
}

// ---- project.work ----------------------------------------------------------------------------------------------

export interface PullRequestChecks {
  state: Word<'none' | 'failed' | 'running' | 'cancelled' | 'passed'>;
  passed: number; failed: number; cancelled: number; skipped: number; running: number;
  failedNames: string[]; runningNames: string[];
}

export interface PullRequest {
  number: number;
  title: string;
  url: string | null;
  author: string | null;
  draft: boolean;
  createdAt: number;
  updatedAt: number;
  branch: string;
  headCommit: string;
  fromFork: boolean;
  mergeable: Word<'yes' | 'conflicts' | 'unknown'>;
  review: Word<'approved' | 'changes-requested' | 'required'> | null;
  labels: string[];
  checks: PullRequestChecks;
  mergeQueue: { position: number; state: string; since: number; estimatedMs: number | null } | null;
  closes: Array<{ number: number; title: string; url: string | null }>;
  closesTotal: number;
  firstCommitAt: number | null;
  /** Its labels and the names of its checks were not read: that they are empty here says nothing. */
  brief: boolean;
  /** When it was read, where that is earlier than the rest of the list; null where it is not, or its daemon does not say it. */
  readAt: number | null;
}

export interface Issue {
  number: number; title: string; url: string | null; author: string | null; createdAt: number; updatedAt: number;
  labels: string[]; assignees: string[]; milestone: string | null; dueAt: number | null;
}

export interface MergedPullRequest {
  number: number; title: string; branch: string; firstCommitAt: number | null; createdAt: number; mergedAt: number; fromFork: boolean;
}

export interface GitHubWork {
  state: Word<'ok' | 'not-github' | 'not-installed' | 'not-signed-in' | 'not-found' | 'rate-limited' | 'error'>;
  text: string | null;
  host: string | null;
  repo: string | null;
  url: string | null;
  readAt: number | null;
  checkedAt: number | null;
  resumesAt: number | null;
  partial: boolean;
  pullRequestsTotal: number;
  issuesTotal: number;
  defaultBranch: string | null;
  pullRequests: PullRequest[];
  issues: Issue[];
  merged: MergedPullRequest[];
}

export interface TrackedTask {
  id: string; workspace: string; title: string; status: Word<'doing' | 'blocked' | 'todo' | 'backlog'>;
  priority: Word<'critical' | 'high' | 'medium' | 'low'> | null; size: string | null; parentId: string | null;
  /** Null when the tracker gave no time that could be read. */
  createdAt: number | null; updatedAt: number | null; url: string | null; tags: string[];
}

export interface TrackedTasks {
  state: Word<'ok' | 'no-workspace' | 'not-installed' | 'not-connected' | 'not-signed-in' | 'reading' | 'error'>;
  text: string | null;
  readAt: number | null;
  total: number;
  more: boolean;
  workspaces: string[];
  counts: Record<string, number>;
  tasks: TrackedTask[];
}

export interface WorkResult {
  at: number;
  daemonInstanceId: string;
  key: string;
  name: string;
  github: GitHubWork;
  tasks: TrackedTasks;
  piecesTotal: number;
  pieces: WorkPiece[];
  /** Why the pieces are shown without their goals; null when these could be read. */
  goalsText: string | null;
  /** How long the last merged pull requests took, first commit to merge; null where too few were read. */
  usual: { samples: number; halfMs: number; mostMs: number } | null;
  /** Live terminals of the host whose folder did not answer: one of them may be at work here. */
  terminalsNotPlaced: number;
}

// ---- machines.outlook -------------------------------------------------------------------------------------------

export interface MachineRun {
  id: string;
  state: Word<'running' | 'held' | 'waiting'>;
  label: string;
  kind: string | null;
  project: string | null;
  terminal: { host: string | null; processId: string | null; name: string | null } | null;
  cores: number | null;
  memMb: number | null;
  queuedAt: number | null;
  startedAt: number | null;
  expectedStartAt: number | null;
  /** Null once it has run longer than it did before: its end is not known. */
  expectedEndAt: number | null;
  expectedSeconds: number | null;
  basisRuns: number | null;
  place: number | null;
  priority: number | null;
  waitingOn: string | null;
  holdsPlace: boolean;
  holdsPlaceUntil: number | null;
}

export interface Machine {
  name: string;
  state: Word<'ok' | 'away' | 'unknown'>;
  text: string | null;
  asOf: number | null;
  cores: number | null;
  memMb: number | null;
  freeCores: number | null;
  freeMemMb: number | null;
  /** At most 200 of `runsTotal`. */
  runs: MachineRun[];
  runsTotal: number;
  maintenance: Array<{ from: number; until: number; what: string | null }>;
  /** The computer it is a side of: a Linux and the Windows beside it have the same. */
  host: string | null;
  os: Word<'linux' | 'windows'> | null;
}

export interface MachinesResult {
  at: number;
  daemonInstanceId: string;
  /** Whether something there decides what runs when; false for a computer on its own. */
  schedules: boolean;
  machines: Machine[];
  text: string | null;
}

// ---- accounts.outlook -------------------------------------------------------------------------------------------

export interface AccountLimit {
  name: string;
  leftPct: number;
  refillsAt: number | null;
  /** A limit on one model's share, which does not stop the account. Null: not known. */
  oneModel: boolean | null;
}

export interface Account {
  id: string;
  provider: string;
  name: string;
  /** Whose address it signs in with; null: it has none, or its daemon does not say. */
  whose: string | null;
  /** The same on every host for the same account; null: nothing lasting tells it, or its daemon does not say. */
  identity: string | null;
  state: Word<'ok' | 'old' | 'unknown'>;
  asOf: number | null;
  leftPct: number | null;
  refillsAt: number | null;
  emptyFrom: number | null;
  emptyUntil: number | null;
  /** Which of `limits` runs out in that time. It need not be the one that `leftPct` and `refillsAt` are of. */
  emptyLimit: string | null;
  limits: AccountLimit[];
}

export interface AccountsResult {
  at: number;
  daemonInstanceId: string;
  /** False: nothing on that host can read limits. An answer, not a fault. */
  available: boolean;
  accounts: Account[];
  text: string | null;
}

// ---- backlog.plan and backlog.reorder ----------------------------------------------------------------------------

/** Half of the measured runs say by `halfBy`, eight in ten by `mostBy`. */
export interface LikelyRange { halfBy: number | null; mostBy: number | null }

export interface PlannedItem {
  id: string;
  project: string;
  projectName: string;
  title: string;
  agent: string;
  priority: Word<'urgent' | 'high' | 'normal' | 'low'>;
  state: string;
  startedAt: number | null;
  /** Its place in the line, 1 first; null once it has started, and while it is paused. */
  place: number | null;
  starts: LikelyRange | null;
  ends: LikelyRange | null;
  unknown: Word<'paused' | 'no-basis' | 'longer-than-measured' | 'no-place'> | null;
  /** In the answer to a previewed move: what it does to this item. */
  effect: Word<'earlier' | 'later'> | null;
  was: { place: number | null; starts: LikelyRange | null; ends: LikelyRange | null } | null;
}

export interface BacklogUsual {
  project: string; agent: string; scope: Word<'project' | 'host'>; runs: number; halfSeconds: number; mostSeconds: number;
  waitedHalfSeconds: number | null;
}

export interface BacklogPlan {
  at: number;
  /** The line as this answer saw it. A move carries it back, and is refused once the line is another. */
  order: string;
  items: PlannedItem[];
  affectedElsewhere: number;
  usual: BacklogUsual[];
  runs: number;
  maxRunning: number;
  paused: { global: boolean; projects: string[] };
  assumptions: string[];
  host: string;
}

/** Where to put an item: in front of another one (it takes that one's priority), or at an end of its own priority. */
export type BacklogMove =
  | { id: string; beforeId: string }
  | { id: string; position: 'top' | 'bottom'; priority?: string };

/** What puts a moved item back where it was, as the daemon gave it: sent back whole. */
export interface BacklogUndo { id: string; priority: string; rank: number; from: { priority: string; rank: number } }
