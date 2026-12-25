/**
 * The project view's wire shapes: each host daemon's `project.summary` (BeagleTerm.Capabilities/
 * ProjectSummaryContracts.cs), relayed per host by the backend's `project:summary` as
 * `{hosts: ProjectSummaryHost[]}`. Times are epoch milliseconds, durations milliseconds.
 *
 * The daemon decides everything here (which projects, their state, the check trends, the flaky
 * suspects, a turn's links); the page merges hosts and draws. The mobile client reads the same shapes.
 */

import type { ActivityWhy } from '$lib/utils/activity-why';

/** The daemon's activity vocabulary; the page maps it onto the shared ring states (activity-state.ts). */
export type DaemonProjectState = 'needs-input' | 'working' | 'idle' | 'unknown';

export interface ProjectTiming {
  activeSinceMs: number | null;
  workingMs: number;
  needsInputMs: number;
  idleMs: number;
  lastNeedsInputAtMs: number | null;
  needsInputSinceMs: number | null;
}

export interface ProjectCounts {
  terminals: number;
  agents: number;
  agentsWorking: number;
  agentsNeedsInput: number;
  agentsIdle: number;
  agentsUnknown: number;
  unreadNotices: number;
  operationsRunning: number;
  operationsDone: number;
  operationsFailed: number;
  operationsCancelled: number;
  checksRunning: number;
  /** Operations that ran and exited non-zero: a verdict (findings), not a failure. `operationsFailed` is the machinery's faults only. */
  operationsWithFindings: number;
}

export interface ProjectResources {
  measured: boolean;
  cpuPercent: number | null;
  rssBytes: number | null;
  ports: number[];
}

/** One choice of an agent's own menu: `label` is the program's exact words, `title`/`effect` ours for the ones we know. */
export interface PromptChoice {
  index: number;
  label: string;
  note: string | null;
  title: string | null;
  effect: string | null;
}

/** The question on a terminal's screen with every choice it offers (daemon `PromptReader`); answered by `project:answerPrompt`. */
export interface ProjectPrompt {
  id: string;
  question: string;
  detail: string[];
  choices: PromptChoice[];
}

export interface ProjectTerminal {
  processId: string;
  name: string;
  agent: string | null;
  state: DaemonProjectState;
  branch: string | null;
  root: string | null;
  startedAtMs: number;
  stateSinceMs: number | null;
  cpuPercent: number | null;
  rssBytes: number | null;
  procs: number;
  ports: number[];
  workingMs: number;
  needsInputMs: number;
  idleMs: number;
  lastNeedsInputAtMs: number | null;
  /** The daemon's why-line: what it waits on (activity-why.ts formats it). Absent from an older daemon. */
  why?: ActivityWhy;
  /** Only when the daemon read the whole question with certainty; without it, the terminal is the place to answer. */
  prompt?: ProjectPrompt;
}

export type CheckState = 'running' | 'passed' | 'failed' | 'cancelled' | 'cut-off';

export interface ProjectCheckRun {
  id: string;
  kind: string;
  tool: string;
  state: CheckState;
  startedAtMs: number;
  durationMs: number | null;
  passed: number;
  failed: number;
  skipped: number;
  errors: number;
  warnings: number;
  processId: string | null;
}

export interface ProjectCheckTrend {
  kind: string;
  tool: string;
  runs: number;
  passedRuns: number;
  failedRuns: number;
  medianDurationMs: number | null;
  direction: 'improving' | 'worsening' | 'steady' | 'unknown';
  /** Oldest first. */
  outcomes: CheckState[];
  durationsMs: Array<number | null>;
}

export interface ProjectFlakyTest {
  name: string;
  tool: string;
  failures: number;
  runs: number;
  lastFailedAtMs: number;
}

export interface ProjectChecks {
  recent: ProjectCheckRun[];
  trends: ProjectCheckTrend[];
  flaky: ProjectFlakyTest[];
}

export interface ProjectCommit {
  sha: string;
  subject: string;
  atMs: number;
}

export interface ProjectFeature {
  root: string;
  branch: string | null;
  isLinkedWorktree: boolean;
  agents: number;
  terminals: number;
  lastCommit: ProjectCommit | null;
}

export type TurnOutcome = 'running' | 'finished' | 'superseded' | 'gone';

export interface ProjectTurn {
  id: string;
  processId: string;
  agent: string | null;
  promptAtMs: number;
  /** Null when the daemon withheld it (not the user's window) or nothing was reported. */
  prompt: string | null;
  endedAtMs: number | null;
  outcome: TurnOutcome;
  files: string[];
  filesTotal: number;
  checkIds: string[];
  operationIds: string[];
  live: boolean;
}

export interface ProjectSummary {
  /** The daemon's own key. */
  key: string;
  name: string;
  kind: 'git' | 'folder';
  state: DaemonProjectState;
  timing: ProjectTiming;
  counts: ProjectCounts;
  resources: ProjectResources;
  terminals: ProjectTerminal[];
  checks: ProjectChecks;
  features: ProjectFeature[];
  turns: ProjectTurn[];
}

export interface ProjectSummaryResponse {
  at: number;
  daemonInstanceId: string;
  projects: ProjectSummary[];
  promptsShown: boolean;
  detail: boolean;
}

/** One host's part of a `project:summary` reply. */
export interface ProjectSummaryHost {
  hostKey: string;
  label: string;
  kind: string;
  summary: ProjectSummaryResponse | null;
  error: string | null;
  unsupported?: boolean;
}

/** One project as the window shows it: every host's part of it merged under the window's key. */
export interface ProjectView {
  /** The window's key (windowKeyOf): origin keys merge across hosts, repo/folder keys stay per host. */
  key: string;
  name: string;
  kind: 'git' | 'folder';
  state: DaemonProjectState;
  /** Each host's own summary of it, in host order; the detail panel asks one host for its detail. */
  parts: Array<{ hostKey: string; hostLabel: string; summary: ProjectSummary }>;
  timing: ProjectTiming;
  counts: ProjectCounts;
  resources: ProjectResources;
  terminals: Array<ProjectTerminal & { hostKey: string; hostLabel: string }>;
  /** Two hosts can each have run the same check, so these say whose they are. */
  checks: {
    recent: Array<ProjectCheckRun & { hostKey: string; hostLabel: string }>;
    trends: Array<ProjectCheckTrend & { hostKey: string; hostLabel: string }>;
    flaky: Array<ProjectFlakyTest & { hostKey: string; hostLabel: string }>;
  };
  features: Array<ProjectFeature & { hostKey: string; hostLabel: string }>;
  turns: Array<ProjectTurn & { hostKey: string; hostLabel: string }>;
  /** Its hosts that did not send the text of the prompts. */
  promptsHeldBy: Array<{ hostKey: string; hostLabel: string }>;
}
