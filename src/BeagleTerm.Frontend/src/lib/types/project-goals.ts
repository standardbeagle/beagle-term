/**
 * The user's goals as the daemons send them (src/BeagleTerm.Capabilities/ProjectGoalContracts.cs). Each host keeps its own copy
 * and never speaks to another: the window carries what changed from one to the next.
 *
 * Times are epoch milliseconds, a day is `2027-01-15`. A field that is left out is null here, except in a record that goes
 * back to a host (`Goal`, `GoalLink`): it is sent on whole, with what a newer BeagleTerm wrote in it.
 */
type Word<T extends string> = T | (string & {});

/** Of two copies the higher revision holds, then the later change. */
export interface Goal {
  id: string;
  title: string;
  state: Word<'open' | 'done'>;
  revision: number;
  changedAt: number;
  createdAt: number;
  dueOn?: string;
  /** Kept so that a host that was away cannot bring it back. */
  deleted?: boolean;
  /** Names this version: every change gets a new one. */
  version?: string;
  /** The versions it was made from, the last first, at most 20, with a space between them. */
  past?: string;
}

/** Which goal the user put a piece of work under: one record a piece. */
export interface GoalLink {
  project: string;
  piece: string;
  /** Null: the user took it off. */
  goalId: string | null;
  revision: number;
  changedAt: number;
  /** Of a backlog item or a terminal: the branch it was seen to work on. */
  now?: string;
  nowAt?: number;
  version?: string;
  past?: string;
}

/** An agent's idea of what a piece serves. It changes nothing until the user takes it, and it stays on its host. */
export interface GoalSuggestion {
  id: string;
  project: string;
  piece: string;
  /** Null: a goal that does not exist yet, to be called `title`. */
  goalId: string | null;
  title: string;
  from: { processId: string; name: string | null; agent: string | null };
  at: number;
}

/** The goal a piece is under, as the piece itself says it. */
export interface WorkGoal { id: string; title: string; state: Word<'open' | 'done'>; dueOn: string | null }

/** `choice`: what the user chose for it, by the version of that choice. It is `seen` of a `goal.link` or `goal.unlink`. */
export interface GoalPiece { project: string; piece: string; choice: string | null }

export interface GoalWithPieces {
  goal: Goal;
  /** At most 200 of `piecesTotal`. */
  pieces: GoalPiece[];
  piecesTotal: number;
  /** When its day is over for the user. */
  dueBy: number | null;
  overdue: boolean;
}

/** `project.goals` */
export interface GoalsResult {
  at: number;
  daemonInstanceId: string;
  /** Whether this host can read its goals; `text` says why not. */
  store: Word<'ok' | 'unavailable' | 'newer'>;
  text: string | null;
  goals: GoalWithPieces[];
  suggestions: GoalSuggestion[];
}

/** `goal.records`: `next` goes back as `after`, null at the end. */
export interface GoalRecords { goals: Goal[]; links: GoalLink[]; next: string | null }

/** What `goal.history` is asked: a goal by its id, or the links of a piece by its project's key and its own id. */
export type GoalHistoryAsk = { id: string } | { project: string; piece: string };

/** What the user chose and a merge replaced, the last to lose first; at most `kept` of a goal, and of a piece's link. */
export interface GoalHistory { kept: number; versions: Goal[]; links: GoalLink[] }

/** `goal.link` and `goal.unlink`. `seen` is never left out: null says that the window shows no choice for the piece. */
export interface GoalUnlinkAsk { project: string; piece: string; seen: string | null }
export interface GoalLinkAsk extends GoalUnlinkAsk { id: string }

/** What a change wrote, as this host has it now: what the window carries to the other hosts. */
export interface GoalChange { goals: Goal[]; links: GoalLink[] }

/** `goal.merge`: a record that differs from the one sent won here, and goes back to the host it came from. */
export interface GoalMerge extends GoalChange { refused: Array<{ record: string; reason: GoalRefusalReason; text: string }> }

export type GoalRefusalReason = Word<
  | 'bad-request' | 'window-only' | 'no-identity' | 'not-found' | 'deleted' | 'changed' | 'refused-before' | 'already-linked'
  | 'full' | 'not-saved' | 'not-read' | 'one-host' | 'newer'>;

/** The data of a refusal. Of `changed`: what it is now, the `goal`, or the `link` where a piece's choice moved since it was shown. */
export interface GoalRefusal { reason: GoalRefusalReason; goal: Goal | null; link: GoalLink | null }
