/** `backlog.graph`: every task of a host with its state and what it waits for. The session server decides all of it; a window only draws it. */
type Word<T extends string> = T | (string & {});

export type TaskState = Word<'waits' | 'ready' | 'running' | 'needs-you' | 'landing' | 'finished'>;
export type TaskKind = Word<'fix' | 'feature' | 'refactoring' | 'docs' | 'test' | 'other'>;

/** What its agent has on a machine now: a build or a test run. */
export interface TaskRun { machine: string; state: Word<'running' | 'waiting'>; label: string; waitingOn: string | null; startsAt: number | null; endsAt: number | null }

/** Files that were changed and not planned, and planned but not changed. The lists are cut; the totals are not. */
export interface PlanDifference { unplanned: string[]; unplannedTotal: number; untouched: string[]; untouchedTotal: number }

export interface GraphTask {
  id: string;
  project: string;
  projectName: string;
  title: string;
  kind: TaskKind;
  state: TaskState;
  /** Of a finished one: whether its work is on main. */
  solved: boolean | null;
  /** Why it is not further. */
  reason: string | null;
  /** How many tasks wait for it, through others too. */
  holds: number;
  agent: string | null;
  model: string | null;
  priority: string;
  /** Where its agent works or will; null while no computer is chosen. */
  host: string | null;
  run: TaskRun | null;
  /** The kind of machine its plan asks for. */
  needsKind: string | null;
  createdAt: number;
  startedAt: number | null;
  endedAt: number | null;
  difference: PlanDifference | null;
}

/** `to` waits for `from`: for its result, or because both change the same files. Not `open`: the result is there, and only the order is left. */
export interface GraphWait { from: string; to: string; kind: Word<'result' | 'files'>; open: boolean; files: number | null }

/** The chain that holds up the most, its first task first. `project` null: of all projects of the host. */
export interface GraphChain { project: string | null; holds: number; ids: string[] }

export interface TaskGraphResult { at: number; tasks: GraphTask[]; waits: GraphWait[]; chains: GraphChain[] }
