/** What an Inbox entry is, and the sources `inbox-items.ts` makes the lists of. Types only. */
import type { ActivateRef, RailNode } from './rail-nodes';
import type { HostCell } from '$lib/stores/rail-cells';
import type { BackgroundWork, Subagent } from '$lib/stores/process-activity.svelte';
import type { InboxCardModel, TerminalRecord } from './terminal-descriptor';
import type { PlanAttentionItem } from './project-plan';
import type { AccountAsk } from './account-ask';

// --- The model (§2.4) ---------------------------------------------------------------------------

export type InboxRequestKind = 'credential' | 'replace' | 'held' | 'secret';
export type InboxNoticeKind = 'daemon-stopped' | 'older-server' | 'daemon-restarted' | 'replace-when-idle';

export type InboxItem =
  | { kind: 'thread'; key: string; node: RailNode }
  /** A terminal on no desktop that waits on the user: a backlog agent stopped at a question, a `bctl` start. */
  | { kind: 'unplaced'; key: string; daemonProcessId: string; ask: string | null }
  | { kind: 'request'; key: string; request: InboxRequestKind; requestId: string; hostKey: string | null; deadline?: number }
  | { kind: 'host'; key: string; hostKey: string }
  | { kind: 'return'; key: string; interruptionId: string; reason: 'daemon-restarted' | 'unverified' | 'held-elsewhere'; /** The terminal another window holds. */ daemonProcessId?: string }
  | { kind: 'notice'; key: string; notice: InboxNoticeKind; hostKey: string | null; hostKeys?: string[]; interruptionIds?: string[] }
  | { kind: 'outcome'; key: string; daemonProcessId: string; outcome: 'finished' | 'asked'; node: RailNode }
  /** A panel its program waits on; `notice` is the post it is, on a host that keeps posts. */
  | { kind: 'surface'; key: string; ownerProcessId: string; surfaceId: string; notice?: { windowKey: string; noticeId: string } }
  /** A notice an agent posted, unread or still asking, to a project's queue (`posts.svelte.ts`). */
  | { kind: 'project-notice'; key: string; noticeId: string; windowKey: string; action: boolean }
  /** What only its daemon lists: a question in a plan, an outage, a terminal on a desktop that is not open here (inbox-needs.ts). */
  | { kind: 'listed'; key: string; wait: PlanAttentionItem };

export type InboxSection = 'needs' | 'review' | 'working' | 'no-status';

/** What a card's or row's one button does. Answering is never one of them in 2a (§3.6). */
export type InboxAct =
  | { act: 'open'; ref: ActivateRef; /** An ended turn's row, which opening it reads (`turn-outcomes`). */ settles?: string }
  | { act: 'go-terminal'; ref: ActivateRef }
  /** A terminal on no desktop: put it on the one in front, with the keyboard in it. */
  | { act: 'show-terminal'; daemonProcessId: string }
  /** A review panel: bring its terminal forward (when it is on a desktop) and its card into view. */
  | { act: 'open-review'; ref: ActivateRef | null; ownerProcessId: string; surfaceId: string }
  /** An interview's questions: open them in the window's panel, wherever its terminal is. */
  | { act: 'answer-interview'; ownerProcessId: string; surfaceId: string }
  | { act: 'answer-in-chat'; ref: ActivateRef }
  | { act: 'show-dialog'; requestId: string }
  /** Put "Use this secret on this host?" back on screen. */
  | { act: 'ask-secret'; hostKey: string }
  | { act: 'reconnect'; hostKey: string }
  | { act: 'replace-now'; hostKey: string }
  | { act: 'replace-all'; hostKeys: string[] }
  /** A replace waiting for the host's terminals to go idle: take it back and keep the older server. */
  | { act: 'keep-older'; hostKey: string }
  | { act: 'retry'; interruptionId: string }
  /** A project's notice queue: the Projects lens opens it, scrolled to the notice. */
  | { act: 'open-notices'; windowKey: string; noticeId: string; /** It asks the user something: the button says Answer. */ asks?: boolean }
  | { act: 'restart'; interruptionId: string }
  /** A terminal another window holds: take it over here, naming the holder the daemon reported (the pane marker's act). */
  | { act: 'take-over'; interruptionId: string }
  /** Put a return record away (the pane marker's Dismiss). */
  | { act: 'dismiss'; interruptionId: string }
  /** Hide a terminal's current ask, in every window: its daemon decides. `ask` null: an older daemon gave it no id. */
  | { act: 'clear-ask'; daemonProcessId: string; ask: number | null }
  /** Stop (or start again) raising anything this terminal asks. */
  | { act: 'ignore'; daemonProcessId: string; ignored: boolean }
  /** Where a wait that only its daemon lists is dealt with: its plan, its notice, its terminal. */
  | { act: 'open-listed'; wait: PlanAttentionItem }
  /** Put away the record that another window holds this terminal or chat. */
  | { act: 'dismiss-held'; sessionId: string | null; ownerProcessId: string | null }
  /** Hide an ask only this window holds. */
  | { act: 'clear-local'; askKey: string }
  /** Mark a notice read. A question in it stays unanswered, in its queue and the history. */
  | { act: 'read-notice'; windowKey: string; noticeId: string };

export type InboxOrb = 'needs' | 'working' | 'background' | 'running' | 'pending' | 'off' | 'unv' | 'fail' | 'exit' | 'done';

export interface InboxEntry {
  key: string;
  item: InboxItem;
  section: InboxSection;
  title: string;
  orb: InboxOrb;
  /** The meta line, led by the state word: ["needs you", "Claude"]. */
  phrases: string[];
  /** Where it is (§3.6 "minimum identity"): the desktop, then the host. Never dropped. */
  where: string[];
  /** A card's status sentence ("Authentication dialog open"); absent on a plain row. */
  status?: string;
  /** Epoch ms the row's age is read from; absent when nothing is known. */
  since?: number;
  /** For a card with a deadline: when the backend stops waiting. */
  deadline?: number;
  /** The visible button. Null for a status-only card (a dialog is up and in front of it). */
  act: InboxAct | null;
  /** A second, quieter button beside it ("Dismiss"); absent on most cards. */
  dismiss?: InboxAct;
  /** The corner X of a "Needs you" card: hides this ask, answers nothing. */
  clear?: InboxAct;
  /** Never raise this terminal's asks again, until turned back on. */
  ignore?: InboxAct;
  /** What Enter / a click on the body does: open, never approve (§3.6 Safety). */
  open: InboxAct | null;
  /** Threads on this host that wait on you but cannot be answered while it is down. */
  foldedNeeds?: number;
  /** Those of them that are terminals, by the daemon's id. */
  foldedTerminals?: string[];
  /** A host or replace card: the connection line it carries. */
  hostLine?: string[];
  /** An agent's background agents, under its row: what each is about, and what it waits on. */
  subagents?: Subagent[];
  /**
   * A terminal's card (docs/design/terminal-names.md): its name, its context (project · agent), what it is doing,
   * how long it has been on its task, the work it holds and its host — the shared descriptor's desktop layout. The
   * phone card is built from the same descriptor. Absent for anything that is not a terminal the daemon describes.
   */
  card?: InboxCardModel;
  /** The account question of one or more terminals, which the card answers in all of them. */
  account?: AccountAsk;
  /** The tooltip of the place: the desktop a card's terminal is on, when its line does not print it. */
  whereTitle?: string;
}

export interface InboxLists {
  needs: InboxEntry[];
  review: InboxEntry[];
  working: InboxEntry[];
  /** Agents whose state the daemon does not know: neither working nor idle, and never counted as either. */
  noStatus: InboxEntry[];
}

// --- Inputs -------------------------------------------------------------------------------------

export interface InboxDesktop {
  id: string;
  name: string;
}

export interface InboxCredential {
  requestId: string;
  prompt: string;
  connectionKey?: string | null;
  hostLabel?: string | null;
}

export interface InboxReplace {
  requestId: string;
  connectionKey: string;
  hostLabel?: string;
  localVersion: string;
  remoteVersion: string;
  deadline?: number;
}

/** An interruption no open desktop's node claimed: the Inbox's standalone return record. */
export interface InboxUnowned {
  id: string;
  reason: 'daemon-restarted' | 'unverified' | 'held-elsewhere';
  what?: string;
  at?: number;
  /**
   * `held-elsewhere`: the terminal's daemon process id, which the card is named from (`describe`, the shared
   * descriptor), the host it runs on, the client holding it (Take over names it) and where this page shows it.
   */
  sessionId?: string;
  hostKey?: string | null;
  holderClientId?: string;
  ref?: ActivateRef | null;
  /** The desktop this page shows it on, and the pane's own label there: the name when the daemon has said none. */
  desktopName?: string | null;
  label?: string | null;
}

/** A daemon-wide stop (`daemon-stopped`): one notice per host, never a row per session. */
export interface InboxDaemonStop {
  id: string;
  hostKey: string | null;
  hostLabel: string | null;
  at?: number;
}

/** A host whose session server is replaced once its terminals are idle (the daemon's until-idle plan, or this page's wait). */
export interface InboxPendingReplace {
  hostKey: string;
  /** What the daemon says is still keeping it — null when it has not said (an older daemon, or not yet told). */
  working: number | null;
  needsInput: number | null;
  /** The Drain → Replace → Continue phase (absent: drain). */
  phase?: 'drain' | 'replace' | 'continue';
  /** New terminals held for the update on the host. */
  held?: number;
}

export interface InboxHost {
  key: string;
  label: string | null;
  cell: HostCell;
  /** An open desktop runs something on it: an outage there is the user's business. */
  inUse: boolean;
}

/** An agent terminal's ended turn (`TurnOutcome`), as the Inbox reads it. */
export interface InboxOutcome {
  daemonProcessId: string;
  desktopId: string;
  kind: 'finished' | 'asked';
  about: string | null;
  said: string | null;
  at: number;
}

/** A terminal shown nowhere that waits on the user, as the Inbox lists it. */
export interface InboxUnplaced {
  daemonProcessId: string;
  /** What the dock's Unplaced section calls it; the daemon's card name wins once it is known. */
  title: string;
  hostKey: string;
  hostLabel: string | null;
  /** What it asks, in the daemon's words. */
  ask: string | null;
  since?: number;
  /** The daemon's id for that ask, for a clear to name; null from an older daemon. */
  askId?: number | null;
}

/** A review panel, as the Inbox lists it: what asks, who asks, since when, and where it is. */
export interface InboxReview {
  ownerProcessId: string;
  surfaceId: string;
  title: string;
  /** The terminal or agent that asked ("claude", "pwsh"). */
  asker: string | null;
  /** The project it is filed under, by name. */
  project: string | null;
  /** The desktop its terminal is on, when one is open here. */
  desktopName: string | null;
  /** Its terminal, to bring forward; null when no open desktop shows it. */
  ref: ActivateRef | null;
  since: number;
  /** An interview (`beagle-interview/1`): answered in the panel, so its button is Answer. */
  interview?: boolean;
  /** The post it is, on a host that keeps posts: what its X puts away, on every device. */
  notice?: { windowKey: string; noticeId: string };
}

/** A notice in a project's queue that is unread or still asks something, as the Inbox lists it. */
export interface InboxProjectNotice {
  /** It asks the user something (`asksUser`). */
  asks?: boolean;
  id: string;
  windowKey: string;
  projectName: string;
  /** `action` asks the user to do something: listed under Needs you, and counted. */
  kind: 'update' | 'answer' | 'action';
  /** Where the poster's demand files it (`postSection`); null: not in the Inbox (ambient). Absent: from kind. */
  section?: 'needs' | 'review' | null;
  /** It waits to be done elsewhere (`errandWaits`): it cannot be cleared. */
  stands?: boolean;
  title: string;
  /** How bad its poster says it is; an `error` is drawn as a failure, never with the done tick. */
  severity?: 'info' | 'warning' | 'error';
  /** Who posted it: the terminal's name, else the agent's. */
  from: string | null;
  since: number;
}

export interface InboxSecret {
  connectionKey: string;
  name: string;
  denied: boolean;
  since: number;
  /** The question it was last part of. */
  ask: string;
}

export interface InboxSources {
  /** Open desktops, in the user's order. */
  desktops: readonly InboxDesktop[];
  nodesOf(desktopId: string): readonly RailNode[];
  /** Terminals on no desktop that wait on the user (`unplaced.svelte.ts`): no desktop has a row for them. */
  unplaced?: readonly InboxUnplaced[];
  /** The ask a terminal waits on, by its daemon id; null when its daemon gave none. */
  askOf?(activityId: string): number | null;
  /** Why a terminal waits, in its daemon's words, by its daemon id: what tells its own question's wait from another. */
  whyWaits?(activityId: string): string | undefined;
  /** The user ignores this terminal's asks (its daemon says so): a question it ended on is not raised either. */
  isIgnored?(activityId: string): boolean;
  /** An ask only this window holds was cleared here. */
  isCleared?(askKey: string): boolean;
  credentials: readonly InboxCredential[];
  /** The head credential has its modal dialog up (it always does while one is queued). */
  credentialDialogOpen: boolean;
  replaces: readonly InboxReplace[];
  /** The replace-server dialog is up (§3.6: not put off with Decide later). */
  replaceDialogOpen: boolean;
  /** Secrets a connected host waits for because the user has not answered whether it may have them. */
  secrets?: readonly InboxSecret[];
  /** Hosts whose secret question is on screen. */
  secretDialogs?: readonly string[];
  hosts: readonly InboxHost[];
  unowned: readonly InboxUnowned[];
  daemonStops: readonly InboxDaemonStop[];
  /** Replaces waiting for their host's terminals to go idle. */
  pendingReplaces?: readonly InboxPendingReplace[];
  /** Ended agent turns nobody has opened yet (`turn-outcomes.svelte.ts`). */
  outcomes?: readonly InboxOutcome[];
  /** Review panels waiting on the user (`reviews.svelte.ts`), with where each one's terminal is. */
  reviews?: readonly InboxReview[];
  /** The projects' notices that are unread or still ask something (`posts.svelte.ts`). */
  projectNotices?: readonly InboxProjectNotice[];
  /** What an agent terminal still has running behind its turn, by daemon id. */
  backgroundOf?(activityId: string): BackgroundWork | undefined;
  /**
   * The daemon holds this terminal working only for its background work (`phase: 'background'`): its
   * turn is over, and the work it started will wake it. Listed under Working as such, never as finished.
   */
  inBackground?(activityId: string): boolean;
  /** The daemon's word for a terminal whose agent's state it does not know ({@link noStatusWord}); null otherwise. */
  noStatusOf?(activityId: string): string | null;
  /**
   * What the daemon says about a terminal, by daemon id: its resolved name, command line, agent, project, its own
   * words and when its turn began. Absent → the row is named as before (the rail's title).
   */
  describe?(activityId: string): DescribedTerminal | undefined;
  /** When a review row first appeared: its order key, set once (§3.2). */
  returnedAt(key: string, fallback: number): number;
  now: number;
}

/** The daemon's facts about a terminal, as `describe` gives them: everything a card needs but its host and state. */
export type DescribedTerminal = Omit<TerminalRecord, 'host' | 'hostTitle' | 'stateLabel' | 'stateSince' | 'background' | 'inBackground'>;
