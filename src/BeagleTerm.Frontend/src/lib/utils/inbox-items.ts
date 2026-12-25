/**
 * The Inbox's items (spec v11 §2.4, §3.1, §3.2), projected from what the rail already knows. Pure:
 * the store (`inbox.svelte.ts`) hands it the open desktops' nodes, the questions the backend is
 * asking, the hosts and the interruptions no node claimed, and gets back three ordered sections.
 *
 * Phase 2a is read-only: a row cannot be snoozed (2b-ii), so "eligible" is "blocked". To review
 * holds interruptions, notices, and ended turns (`turn-outcomes.svelte.ts`): an agent terminal
 * that finished, or finished on a question, while nobody was reading it. Opening one settles it.
 *
 * One fact, one row:
 *   - a node an interruption overrides is that node's row, never a second "lost" row beside it;
 *   - one host, one card: a question the host is asking beats its outage and carries the
 *     connection line; threads on an unreachable host fold under its card ("1 question waiting");
 *   - a shell and the command turn running in it are one thread: the turn is listed, the shell
 *     is not, unless the shell itself is what asks (a prompt read at its cursor).
 */
import { inboxFlowWords } from './replace-flow';
import type { ActivateRef, AgentProvider, LeafStatus, RailNode } from './rail-nodes';
import { IN_BACKGROUND_WORD, isBlockedNode, LEAF_ORB, lostReason, STATUS_WORD } from './rail-nodes';
import type { HostCell } from '$lib/stores/rail-cells';
import type { BackgroundWork, Subagent } from '$lib/stores/process-activity.svelte';
import { hostLabelOf, hostPhrases } from './connection-summary';
import { hostTitleOf } from './host-name';
import { inboxCardModel, terminalDescriptor, type InboxCardModel, type TerminalRecord } from './terminal-descriptor';
import { hostWorthShowing } from './card-identity';
import { waitsForAnswerTo } from './ask-text';

// --- The model (§2.4) ---------------------------------------------------------------------------

export type InboxRequestKind = 'credential' | 'replace' | 'held' | 'secret';
export type InboxNoticeKind = 'daemon-stopped' | 'older-server' | 'daemon-restarted' | 'replace-when-idle';

export type InboxItem =
  | { kind: 'thread'; key: string; node: RailNode }
  /** A terminal on no desktop that waits on the user: a backlog agent stopped at a question, a `bctl` start. */
  | { kind: 'unplaced'; key: string; daemonProcessId: string; ask: string | null }
  | { kind: 'request'; key: string; request: InboxRequestKind; requestId: string; hostKey: string | null; deadline?: number }
  | { kind: 'host'; key: string; hostKey: string }
  | { kind: 'return'; key: string; interruptionId: string; reason: 'daemon-restarted' | 'unverified' | 'held-elsewhere' }
  | { kind: 'notice'; key: string; notice: InboxNoticeKind; hostKey: string | null; hostKeys?: string[]; interruptionIds?: string[] }
  | { kind: 'outcome'; key: string; daemonProcessId: string; outcome: 'finished' | 'asked'; node: RailNode }
  /** A panel its program waits on; `notice` is the post it is, on a host that keeps posts. */
  | { kind: 'surface'; key: string; ownerProcessId: string; surfaceId: string; notice?: { windowKey: string; noticeId: string } }
  /** A notice an agent posted, unread or still asking, to a project's queue (`posts.svelte.ts`). */
  | { kind: 'project-notice'; key: string; noticeId: string; windowKey: string; action: boolean };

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
  | { act: 'open-notices'; windowKey: string; noticeId: string }
  | { act: 'restart'; interruptionId: string }
  /** A terminal another window holds: take it over here, naming the holder the daemon reported (the pane marker's act). */
  | { act: 'take-over'; interruptionId: string }
  /** Put a return record away (the pane marker's Dismiss). */
  | { act: 'dismiss'; interruptionId: string }
  /** Hide a terminal's current ask, in every window: its daemon decides. `ask` null: an older daemon gave it no id. */
  | { act: 'clear-ask'; daemonProcessId: string; ask: number | null }
  /** Stop (or start again) raising anything this terminal asks. */
  | { act: 'ignore'; daemonProcessId: string; ignored: boolean }
  /** Put away the record that another window holds this terminal or chat. */
  | { act: 'dismiss-held'; sessionId: string | null; ownerProcessId: string | null }
  /** Hide an ask only this window holds. */
  | { act: 'clear-local'; askKey: string }
  /** Mark a notice read. A question in it stays unanswered, in its queue and the history. */
  | { act: 'read-notice'; windowKey: string; noticeId: string }
  /** Mark an ended turn read: the question it ended on stays in its terminal, unanswered. */
  | { act: 'read-outcome'; daemonProcessId: string };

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
  /** The post it is, on a host that keeps posts: what "Clear" marks read. */
  notice?: { windowKey: string; noticeId: string };
}

/** A notice in a project's queue that is unread or still asks something, as the Inbox lists it. */
export interface InboxProjectNotice {
  id: string;
  windowKey: string;
  projectName: string;
  /** `action` asks the user to do something: listed under Needs you, and counted. */
  kind: 'update' | 'answer' | 'action';
  /** Where the poster's demand files it (`postSection`); null: not in the Inbox (ambient). Absent: from kind. */
  section?: 'needs' | 'review' | null;
  /** The terminal that posted it, by its daemon id. */
  processId?: string | null;
  title: string;
  /** How bad its poster says it is; an `error` is drawn as a failure, never with the done tick. */
  severity?: 'info' | 'warning' | 'error';
  /** Who posted it: the terminal's name, else the agent's. */
  from: string | null;
  since: number;
}

/** The longest reply line a review row carries; the rest is in the terminal. */
const OUTCOME_SAID_MAX = 140;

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
  /** The questions this terminal still waits on, listed or put away, by what it says it waits for (`waitedForAs`). */
  questionsOf?(activityId: string): readonly string[];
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

/** A command turn shorter than this, unwatched, creates nothing (§3.1). Working is listed from it. */
export const MIN_TURN_MS = 5_000;

// --- Wording ------------------------------------------------------------------------------------

const PROVIDER_NAME: Record<AgentProvider, string> = { claude: 'Claude', acp: 'Agent', copilot: 'Copilot' };

/**
 * A thread's orb is its leaf's orb (`LEAF_ORB`), so a row reads the same in the Inbox, the rail
 * and on its desktop's tile. Only a quiet leaf has none, and a quiet thread is never listed.
 */
function orbOf(status: LeafStatus): InboxOrb {
  return (LEAF_ORB[status] as InboxOrb | null) ?? 'working';
}

/**
 * The phrases a thread's meta line leads with: its state, then what it is. A card that already
 * names the asker ("Claude is waiting on you") does not name it again ("· Claude"), and a lost
 * thread says why in the rail's words ("lost · daemon restarted").
 */
function threadPhrases(n: RailNode): string[] {
  if (n.status === 'needs') {
    if (n.interruption === 'held-elsewhere' || n.facts.interruption === 'held-elsewhere') {
      return ['held in another window', ...detailOf(n)];
    }
    if (n.kind === 'agent') return [`${PROVIDER_NAME[n.provider]} is waiting on you`];
    if (n.kind === 'task') return ['worker is waiting on you', 'task'];
    return ['terminal waits for input'];
  }
  if (n.status === 'lost') {
    const why = lostReason(n);
    return ['lost', ...(why ? [why] : []), ...detailOf(n)];
  }
  if (n.status === 'unverified') return ["can't verify — may still be running", ...detailOf(n)];
  return [STATUS_WORD[n.status] || 'working', ...detailOf(n)];
}

/**
 * A terminal program that is running but that the daemon cannot call busy. Its classifier asserts
 * `working` only for agent CLIs it has a rule for; a dev server, `htop` or a build in a PTY is
 * `unknown` however long it runs, so its node is `quiet` and Working never listed it. It is running
 * work all the same, until it exits; a shell sitting at its prompt (`idle`) is not.
 */
function isRunningPty(n: RailNode): boolean {
  if (n.status !== 'quiet' || n.facts.activity === 'idle') return false;
  return (n.kind === 'terminal' && n.pty) || (n.kind === 'process' && n.tile);
}

/** "2 subagents, 7 shells, 1 monitor" — what a row adds about work running behind the turn. */
export function backgroundPhrase(b: BackgroundWork | undefined): string | null {
  if (!b) return null;
  const parts: string[] = [];
  const say = (count: number, one: string) => { if (count > 0) parts.push(`${count} ${one}${count === 1 ? '' : 's'}`); };
  say(b.agents > 0 ? b.agents : b.subagents?.length ?? 0, 'subagent');
  say(b.shells, 'shell');
  say(b.monitors, 'monitor');
  say(b.other ?? 0, parts.length ? 'other task' : 'background task');
  return parts.length ? parts.join(', ') : null;
}

function activityIdOf(n: RailNode): string | null {
  return n.kind === 'process' || n.kind === 'terminal' ? n.activityId : null;
}

function detailOf(n: RailNode): string[] {
  if (n.kind === 'agent') return [PROVIDER_NAME[n.provider]];
  if (n.kind === 'task') return [n.worker === 'live' ? 'task · worker' : 'task'];
  return [];
}

function isHeldElsewhere(n: RailNode): boolean {
  return n.interruption === 'held-elsewhere' || n.facts.interruption === 'held-elsewhere';
}

/** What clears a waiting thread's card, by who owns the ask: its terminal's daemon, or this window. */
function threadClear(n: RailNode, src: InboxSources): Pick<InboxEntry, 'clear' | 'ignore'> {
  if (isHeldElsewhere(n)) {
    const sessionId = n.kind === 'agent' ? n.threadKey.slice(n.provider.length + 1) : n.kind === 'task' ? n.workerActivityId ?? null : activityIdOf(n);
    return { clear: { act: 'dismiss-held', sessionId, ownerProcessId: n.kind === 'process' ? n.processId : null } };
  }
  if (n.kind === 'agent') return n.askKey ? { clear: { act: 'clear-local', askKey: n.askKey } } : {};
  const id = n.kind === 'task' ? n.workerActivityId : activityIdOf(n);
  return id ? terminalClear(id, src.askOf?.(id) ?? null) : {};
}

function terminalClear(daemonProcessId: string, ask: number | null): Pick<InboxEntry, 'clear' | 'ignore'> {
  return { clear: { act: 'clear-ask', daemonProcessId, ask }, ignore: { act: 'ignore', daemonProcessId, ignored: true } };
}

/** The act a thread's card offers (§3.6): a question is answered in its chat, a terminal at its prompt. */
function threadAct(n: RailNode): InboxAct {
  if (n.status === 'needs' && isHeldElsewhere(n)) {
    return { act: 'open', ref: n.activate };
  }
  if (n.status === 'needs' && (n.kind === 'process' || n.kind === 'terminal')) return { act: 'go-terminal', ref: n.activate };
  if (n.status === 'needs' && n.kind === 'agent') return { act: 'open', ref: n.activate };
  return { act: 'open', ref: n.activate };
}

/** Kind rank within Needs you (§3.2): approval/question, terminal input, credential, decision. */
function needsRank(e: InboxEntry): number {
  const it = e.item;
  if (it.kind === 'thread') {
    if (it.node.kind === 'agent' || it.node.kind === 'task') return 0;
    if (it.node.facts.interruption === 'held-elsewhere' || it.node.interruption === 'held-elsewhere') return 3;
    return 1;
  }
  if (it.kind === 'unplaced' || it.kind === 'surface' || it.kind === 'outcome') return 0;
  if (it.kind === 'request') return it.request === 'credential' ? 2 : 3;
  if (it.kind === 'host') return 2;
  return 4;
}

/** Where a notice is listed: its poster's demand, else its kind. */
const sectionOf = (n: InboxProjectNotice): 'needs' | 'review' | null =>
  n.section === undefined ? (n.kind === 'action' ? 'needs' : 'review') : n.section;

// --- The projection -----------------------------------------------------------------------------

export function buildInbox(src: InboxSources): InboxLists {
  const needs: InboxEntry[] = [];
  const review: InboxEntry[] = [];
  const working: InboxEntry[] = [];
  const noStatus: InboxEntry[] = [];
  /** Ended turns with a row of their own below: the terminal is not listed a second time. */
  const ended = new Set((src.outcomes ?? []).map((o) => o.daemonProcessId));

  const hostByKey = new Map(src.hosts.map((h) => [h.key, h]));
  // `local` is a key, never a label (docs/design/terminal-names.md, Decision 3): a label that says it names this computer.
  const labelOf = (key: string | null | undefined, label?: string | null): string | null => {
    const said = key ? hostLabelOf(key, label ?? hostByKey.get(key)?.label ?? null) : label ?? null;
    return said === 'local' ? hostLabelOf('local') : said;
  };

  // Hosts with a card of their own this pass: a question beats an outage (one host, one card).
  const hostsWithQuestion = new Set<string>();
  for (const c of src.credentials) if (c.connectionKey) hostsWithQuestion.add(c.connectionKey);
  for (const r of src.replaces) if (r.connectionKey) hostsWithQuestion.add(r.connectionKey);

  /** Waiting threads on a down host, counted under its card instead of listed. */
  const folded = new Map<string, number>();

  const subagentsOf = (activityId: string | null): { subagents?: Subagent[] } => {
    const list = activityId ? src.backgroundOf?.(activityId)?.subagents : undefined;
    return list?.length ? { subagents: list } : {};
  };

  const backgroundOfNode = (n: RailNode): string[] => {
    const id = activityIdOf(n);
    const said = id ? backgroundPhrase(src.backgroundOf?.(id)) : null;
    return said ? [said] : [];
  };

  /**
   * A terminal row's card and its place. The card names the host (by its one label, local included, since a card
   * that names hosts must name every one); the desktop is printed only when it says something the card does not —
   * a desktop named after its host or its project would read as the same word twice — and is always the tooltip.
   */
  /** Each card's host key: whether it names its host is decided once every card is known (hostWorthShowing). */
  const cardHosts = new Map<InboxCardModel, string>();
  const cardOf = (n: RailNode, desktopName: string, stateWord: string, since: number | undefined):
    { card?: InboxCardModel; title?: string; where?: string[]; whereTitle?: string } => {
    const id = activityIdOf(n);
    const facts = id ? src.describe?.(id) : undefined;
    if (!id || !facts) return {};
    const key = n.hostKey ?? 'local';
    const host = labelOf(key, n.hostLabel) ?? key;
    const d = terminalDescriptor({
      ...facts,
      host,
      hostTitle: hostTitleOf(key, n.hostLabel ?? hostByKey.get(key)?.label ?? null),
      stateLabel: stateWord,
      stateSince: since ?? null,
      background: src.backgroundOf?.(id) ?? null
    }, src.now);
    const card = inboxCardModel(d);
    cardHosts.set(card, key);
    const same = (a: string | null | undefined) => !!a && a.toLowerCase() === desktopName.toLowerCase();
    const printDesktop = !!desktopName && !same(host) && !same(d.project) && !same(card.headline);
    return { card, title: card.headline, where: printDesktop ? [desktopName] : [], whereTitle: desktopName };
  };

  /** A terminal that waits only for the answer to its own question: the question's row stands for both, and put away it puts both away. */
  const waitsOnListed = (id: string | null): boolean => {
    if (!id) return false;
    const why = src.whyWaits?.(id);
    return (src.reviews ?? []).some((r) => r.ownerProcessId === id && waitsForAnswerTo(why, r.title))
      || (src.questionsOf?.(id) ?? []).some((q) => waitsForAnswerTo(why, q));
  };
  /** Terminals with a question listed below: one that ended its turn on a question too asked the same thing twice. */
  const askers = new Set<string>([
    ...(src.reviews ?? []).map((r) => r.ownerProcessId),
    ...(src.projectNotices ?? []).flatMap((n) => (sectionOf(n) === 'needs' && n.processId ? [n.processId] : []))
  ]);

  for (const d of src.desktops) {
    const nodes = src.nodesOf(d.id);

    for (const n of nodes) {
      if (n.kind === 'panel') continue;
      if (n.status === 'needs' && !isHeldElsewhere(n) && waitsOnListed(activityIdOf(n))) continue;
      if (n.status === 'disconnected') {
        if (isBlockedNode(n) && n.hostKey) folded.set(n.hostKey, (folded.get(n.hostKey) ?? 0) + 1);
        continue;
      }
      const host = n.hostKey && n.hostKey !== 'local' ? labelOf(n.hostKey, n.hostLabel) : null;
      const where = [d.name, ...(host ? [host] : [])];
      const activityId = activityIdOf(n);
      const unknown = n.status === 'quiet' && activityId ? src.noStatusOf?.(activityId) ?? null : null;
      const firstPhrase = unknown ?? threadPhrases(n)[0] ?? STATUS_WORD[n.status];
      const base = {
        key: `thread:${n.key}`,
        item: { kind: 'thread' as const, key: n.key, node: n },
        title: n.title,
        orb: orbOf(n.status),
        where,
        open: { act: 'open', ref: n.activate } as InboxAct,
        ...cardOf(n, d.name, firstPhrase, n.status === 'needs' ? n.blockedSince ?? n.startedAt : n.startedAt)
      };

      if (n.status === 'needs') {
        needs.push({
          ...base,
          section: 'needs',
          phrases: threadPhrases(n),
          since: n.blockedSince ?? n.startedAt,
          act: threadAct(n),
          ...threadClear(n, src)
        });
      } else if (n.status === 'lost' || n.status === 'unverified') {
        const key = base.key;
        review.push({
          ...base,
          section: 'review',
          phrases: threadPhrases(n),
          since: src.returnedAt(key, src.now),
          act: { act: 'open', ref: n.activate }
        });
      } else if (unknown) {
        // One that just started has had no time to say anything: not news for its first seconds.
        if (ended.has(activityId!) || (n.startedAt !== undefined && src.now - n.startedAt < MIN_TURN_MS)) continue;
        noStatus.push({
          ...base,
          section: 'no-status',
          orb: 'pending',
          phrases: [unknown, ...detailOf(n), ...backgroundOfNode(n)],
          since: n.startedAt,
          act: null,
          ...subagentsOf(activityId)
        });
      } else if (n.status === 'working' || isRunningPty(n)) {
        // A shell is working because a turn runs in it, and the turn is its own row.
        if (n.kind === 'process' && !n.tile) continue;
        if (n.kind === 'terminal' && (!n.pty || n.status !== 'working') && n.startedAt !== undefined && src.now - n.startedAt < MIN_TURN_MS) continue;
        // Its turn is over and it waits on work it started: said as such, with the background orb (the arc,
        // dimmed and slow), never the live turn's — the user can tell "waiting on its own work" from "busy".
        const waiting = n.status === 'working' && !!activityId && !!src.inBackground?.(activityId);
        if (waiting) {
          const what = backgroundPhrase(src.backgroundOf?.(activityId));
          working.push({
            ...base,
            section: 'working',
            orb: 'background',
            phrases: [IN_BACKGROUND_WORD, ...(what ? [`waiting on ${what}`] : []), ...detailOf(n)],
            since: n.startedAt,
            act: null,
            ...subagentsOf(activityId)
          });
          continue;
        }
        working.push({
          ...base,
          section: 'working',
          ...(n.status === 'working' ? {} : { orb: 'running' as const }),
          phrases: [...(n.status === 'working' ? threadPhrases(n) : ['running', ...detailOf(n)]), ...backgroundOfNode(n)],
          since: n.startedAt,
          act: null,
          ...subagentsOf(activityId)
        });
      }
    }
  }

  // --- Ended turns: an agent that finished, or finished on a question, unread -------------------

  const desktopById = new Map(src.desktops.map((d) => [d.id, d]));
  for (const o of src.outcomes ?? []) {
    if (o.kind === 'asked' && (src.isIgnored?.(o.daemonProcessId) || askers.has(o.daemonProcessId))) continue;
    const d = desktopById.get(o.desktopId);
    if (!d) continue;
    const node = src.nodesOf(d.id).find(
      (n) => (n.kind === 'process' || n.kind === 'terminal') && n.activityId === o.daemonProcessId);
    // Gone from its desktop, or already back to work / asking (listed above as itself).
    if (!node || node.status === 'needs' || node.status === 'working' || node.status === 'disconnected') continue;
    const key = `outcome:${o.daemonProcessId}`;
    const host = node.hostKey && node.hostKey !== 'local' ? labelOf(node.hostKey, node.hostLabel) : null;
    const said = o.said && o.said.length > OUTCOME_SAID_MAX ? `${o.said.slice(0, OUTCOME_SAID_MAX - 1)}…` : o.said;
    const open: InboxAct = { act: 'open', ref: node.activate, settles: o.daemonProcessId };
    // Finished, but a dev server or a watch it started is still going: said, so "finished" is not read as "nothing runs".
    const still = backgroundPhrase(src.backgroundOf?.(o.daemonProcessId));
    const described = cardOf(node, d.name, o.kind === 'asked' ? 'asked' : 'finished', o.at);
    const named = described.title ?? node.title;
    // Ended on a question: the user's move, so it is listed and counted with the rest that is.
    const asked = o.kind === 'asked';
    (asked ? needs : review).push({
      key,
      item: { kind: 'outcome', key, daemonProcessId: o.daemonProcessId, outcome: o.kind, node },
      section: asked ? 'needs' : 'review',
      ...described,
      title: o.about ? `${named} (${o.about})` : named,
      orb: asked ? 'needs' : 'done',
      phrases: [asked ? 'asked' : 'finished', ...(said ? [said] : []), ...(still ? [`${still} still running`] : [])],
      where: described.where ?? [d.name, ...(host ? [host] : [])],
      since: o.at,
      act: open,
      open,
      ...(asked ? { clear: { act: 'read-outcome', daemonProcessId: o.daemonProcessId } as InboxAct } : {}),
      ...subagentsOf(o.daemonProcessId)
    });
  }

  // --- Review panels: a surface its program is waiting on the user to answer --------------------

  for (const u of src.unplaced ?? []) if (!waitsOnListed(u.daemonProcessId)) needs.push(unplacedEntry(u));

  for (const r of src.reviews ?? []) {
    const key = `surface:${r.ownerProcessId}:${r.surfaceId}`;
    const open: InboxAct = { act: 'open-review', ref: r.ref, ownerProcessId: r.ownerProcessId, surfaceId: r.surfaceId };
    needs.push({
      key,
      item: { kind: 'surface', key, ownerProcessId: r.ownerProcessId, surfaceId: r.surfaceId, ...(r.notice ? { notice: r.notice } : {}) },
      // Something asks the user and nothing else moves until they answer. It was listed under To review, where
      // nothing counts it and Ctrl+Alt+J does not go.
      section: 'needs',
      title: r.title,
      orb: 'needs',
      phrases: ['waiting for your answer', ...(r.asker ? [r.asker] : [])],
      where: [...(r.desktopName ? [r.desktopName] : []), ...(r.project ? [r.project] : [])],
      since: r.since,
      act: r.interview ? { act: 'answer-interview', ownerProcessId: r.ownerProcessId, surfaceId: r.surfaceId } : open,
      open,
      ...(r.notice ? { clear: { act: 'read-notice', ...r.notice } as InboxAct } : {})
    });
  }

  // --- Project notices: unread, or still asking something --------------------------------

  for (const n of src.projectNotices ?? []) {
    const section = sectionOf(n);
    // Ambient: only in its queue and the history, never asks for the Inbox.
    if (section === null) continue;
    const key = `project-notice:${n.id}`;
    const open: InboxAct = { act: 'open-notices', windowKey: n.windowKey, noticeId: n.id };
    (section === 'needs' ? needs : review).push({
      key,
      item: { kind: 'project-notice', key, noticeId: n.id, windowKey: n.windowKey, action: section === 'needs' },
      section,
      title: n.title,
      orb: section === 'needs' ? 'needs' : n.severity === 'error' ? 'fail' : 'done',
      phrases: [section === 'needs' ? 'needs you' : n.severity === 'error' ? 'failed' : n.kind === 'answer' ? 'answer' : 'update', ...(n.from ? [n.from] : [])],
      where: [n.projectName],
      since: n.since,
      act: open,
      open,
      clear: { act: 'read-notice', windowKey: n.windowKey, noticeId: n.id }
    });
  }

  // --- Requests (§3.6): each has a dialog, which is the only place it is answered -----------------

  src.credentials.forEach((c, i) => {
    const host = labelOf(c.connectionKey ?? null, c.hostLabel);
    const head = i === 0;
    const key = `auth:${c.requestId}`;
    if (src.isCleared?.(key)) return;
    needs.push({
      clear: { act: 'clear-local', askKey: key },
      key: `auth:${c.requestId}`,
      item: { kind: 'request', key: `auth:${c.requestId}`, request: 'credential', requestId: c.requestId, hostKey: c.connectionKey ?? null },
      section: 'needs',
      title: host ? `${host} needs a password` : 'A host is asking for a password',
      orb: 'needs',
      // The title already says it is a password; the meta line carries the host's own prompt.
      phrases: c.prompt ? [c.prompt] : ['password'],
      where: host ? [host] : [],
      status: head && src.credentialDialogOpen ? 'Authentication dialog open' : 'Waiting behind another password dialog',
      act: null,
      open: null,
      hostLine: c.connectionKey ? hostLineOf(c.connectionKey) : undefined,
      foldedNeeds: c.connectionKey ? takeFolded(c.connectionKey) : undefined
    });
  });

  for (const r of src.replaces) {
    const host = labelOf(r.connectionKey, r.hostLabel) ?? 'A host';
    const behindCredential = src.credentials.length > 0;
    const key = `replace:${r.requestId}`;
    if (src.isCleared?.(key)) continue;
    needs.push({
      clear: { act: 'clear-local', askKey: key },
      key: `replace:${r.requestId}`,
      item: { kind: 'request', key: `replace:${r.requestId}`, request: 'replace', requestId: r.requestId, hostKey: r.connectionKey, deadline: r.deadline },
      section: 'needs',
      title: `${host}: replace the session server?`,
      orb: 'needs',
      phrases: [`running v${r.remoteVersion}`, `this app is v${r.localVersion}`],
      where: [host],
      status: behindCredential
        ? 'Dialog open · waiting behind the password dialog'
        : src.replaceDialogOpen ? 'Dialog open' : undefined,
      deadline: r.deadline,
      act: src.replaceDialogOpen || behindCredential ? null : { act: 'show-dialog', requestId: r.requestId },
      open: src.replaceDialogOpen || behindCredential ? null : { act: 'show-dialog', requestId: r.requestId },
      hostLine: hostLineOf(r.connectionKey),
      foldedNeeds: takeFolded(r.connectionKey)
    });
  }

  // A secret question that left the screen unanswered: one card per question. A "no" is an answer, so it asks for nothing.
  const secretAsks = new Map<string, InboxSecret[]>();
  for (const s of src.secrets ?? []) if (!s.denied) secretAsks.set(s.ask, [...(secretAsks.get(s.ask) ?? []), s]);
  for (const [askId, secrets] of secretAsks) {
    const names = secrets.map((s) => s.name).sort();
    const hostKey = secrets[0].connectionKey;
    const key = `secret:${askId}`;
    if (src.isCleared?.(key)) continue;
    const host = labelOf(hostKey) ?? hostKey;
    const onScreen = src.secretDialogs?.includes(hostKey) ?? false;
    const ask: InboxAct | null = onScreen ? null : { act: 'ask-secret', hostKey };
    needs.push({
      clear: { act: 'clear-local', askKey: key },
      key,
      item: { kind: 'request', key, request: 'secret', requestId: key, hostKey },
      section: 'needs',
      // The host is the second line's: after a long name it was cut off here. That line is short too, so a long host fits beside a wide font.
      title: names.length === 1 ? `Use ${names[0]}?` : `Use ${names.length} secrets?`,
      orb: 'needs',
      phrases: [`${host} is waiting`, ...(names.length > 1 ? [names.join(', ')] : [])],
      where: [], // the line above names the host
      status: onScreen ? 'Dialog open' : undefined,
      since: Math.min(...secrets.map((s) => s.since)),
      act: ask,
      open: ask
    });
  }

  // --- Hosts (§3.1): an incident on a host an open desktop uses ---------------------------------

  for (const h of src.hosts) {
    if (!h.inUse || h.key === 'local' || hostsWithQuestion.has(h.key)) continue;
    const label = labelOf(h.key, h.label) ?? h.key;
    const s = h.cell.state;
    if (s === 'connected') continue;
    const phrases = hostPhrases(label, { ...h.cell });
    const entry: InboxEntry = {
      key: `host:${h.key}`,
      item: { kind: 'host', key: `host:${h.key}`, hostKey: h.key },
      section: s === 'connecting' || s === 'reconnecting' ? 'working' : 'review',
      title: phrases[0] ?? label,
      orb: !h.cell.away && (s === 'connecting' || s === 'reconnecting') ? 'working' : 'off',
      phrases: phrases.slice(1),
      where: [label],
      act: s === 'disconnected' || s === 'failed' || h.cell.away ? { act: 'reconnect', hostKey: h.key } : null,
      open: s === 'disconnected' || s === 'failed' || h.cell.away ? { act: 'reconnect', hostKey: h.key } : null,
      foldedNeeds: takeFolded(h.key)
    };
    if (entry.section === 'review') entry.since = src.returnedAt(entry.key, src.now);
    (entry.section === 'review' ? review : working).push(entry);
  }

  // Threads waiting on a host with no card of its own (it is up as far as the rail knows, but the
  // node says disconnected): they still must not vanish, so they get the host's card.
  for (const [key, count] of folded) {
    if (count <= 0) continue;
    const label = labelOf(key) ?? key;
    review.push({
      key: `host:${key}`,
      item: { kind: 'host', key: `host:${key}`, hostKey: key },
      section: 'review',
      title: `${label} unreachable`,
      orb: 'off',
      phrases: ['sessions kept'],
      where: [label],
      since: src.returnedAt(`host:${key}`, src.now),
      act: { act: 'reconnect', hostKey: key },
      open: { act: 'reconnect', hostKey: key },
      foldedNeeds: count
    });
  }

  // --- Returns and notices (§3.1): what no node claimed ----------------------------------------

  // A daemon restart (an upgrade restarts every host's at once) leaves one casualty per pane, and
  // none of those rows has anything to do — Restart is the pane's act. Two or more are ONE row
  // naming what was lost, like Replace all: a row per pane made one event a page of them. An
  // unverified return keeps its own row, because each has its own Retry.
  const restarted = src.unowned.filter((u) => u.reason === 'daemon-restarted');
  if (restarted.length > 1) {
    const key = 'return:daemon-restarted:*';
    const whats = [...new Set(restarted.map((u) => u.what ?? 'session'))].sort(cmp);
    const latest = restarted.reduce<number | undefined>((m, u) => (u.at !== undefined && (m === undefined || u.at > m) ? u.at : m), undefined);
    review.push({
      key,
      item: { kind: 'notice', key, notice: 'daemon-restarted', hostKey: null, interruptionIds: restarted.map((u) => u.id).sort(cmp) },
      section: 'review',
      title: `${restarted.length} sessions lost`,
      orb: 'fail',
      phrases: ['lost', 'daemon restarted', whats.join(', ')],
      where: [],
      since: src.returnedAt(key, latest ?? src.now),
      act: null,
      open: null
    });
  }

  for (const u of src.unowned) {
    if (restarted.length > 1 && u.reason === 'daemon-restarted') continue;
    const key = `return:${u.id}`;
    const what = u.what ?? 'session';
    if (u.reason === 'held-elsewhere') {
      needs.push(heldElsewhereEntry(u, key, what));
      continue;
    }
    review.push({
      key,
      item: { kind: 'return', key, interruptionId: u.id, reason: u.reason },
      section: 'review',
      title: capitalise(what),
      // The same orb and words as a lost or unverifiable leaf (LEAF_ORB, threadPhrases).
      orb: u.reason === 'unverified' ? 'unv' : 'fail',
      phrases: u.reason === 'unverified' ? ["can't verify — may still be running"] : ['lost', 'daemon restarted'],
      where: [],
      since: src.returnedAt(key, u.at ?? src.now),
      act: u.reason === 'unverified' ? { act: 'retry', interruptionId: u.id } : null,
      open: null
    });
  }

  // One notice per stopped host; two or more hosts are ONE row naming them (an install stops
  // every daemon it owns at once, and nothing on these rows is the user's to do).
  const stops = new Map<string, InboxDaemonStop>();
  for (const s of src.daemonStops) {
    const dedupe = s.hostKey ?? '';
    if (!stops.has(dedupe)) stops.set(dedupe, s);
  }
  if (stops.size === 1) {
    const s = [...stops.values()][0];
    const hostKey = s.hostKey ?? null;
    const label = labelOf(hostKey, s.hostLabel) ?? 'this PC';
    const key = `notice:daemon-stopped:${hostKey ?? 'unknown'}`;
    review.push({
      key,
      item: { kind: 'notice', key, notice: 'daemon-stopped', hostKey },
      section: 'review',
      title: `The session server on ${label} was stopped`,
      orb: 'off',
      phrases: ['stopped'],
      where: [label],
      since: src.returnedAt(key, s.at ?? src.now),
      act: null,
      open: null
    });
  } else if (stops.size > 1) {
    const all = [...stops.values()];
    const labels = all.map((s) => labelOf(s.hostKey ?? null, s.hostLabel) ?? 'this PC').sort(cmp);
    const latest = all.reduce<number | undefined>((m, s) => (s.at !== undefined && (m === undefined || s.at > m) ? s.at : m), undefined);
    const key = 'notice:daemon-stopped:*';
    review.push({
      key,
      item: { kind: 'notice', key, notice: 'daemon-stopped', hostKey: null,
        hostKeys: all.map((s) => s.hostKey).filter((k): k is string => !!k).sort(cmp) },
      section: 'review',
      title: `The session servers on ${all.length} hosts were stopped`,
      orb: 'off',
      phrases: ['stopped', labels.join(', ')],
      where: [],
      since: src.returnedAt(key, latest ?? src.now),
      act: null,
      open: null
    });
  }

  // Hosts that kept an older server after an upgrade. One host is one row named by the host —
  // the title IS the host, so the meta line does not repeat it. Two or more are ONE row with
  // Replace all: an upgrade lands on every host at once, and a row per host made the user
  // answer the same question once per machine.
  // Replaces that wait for their host's terminals to go idle: one row each, with Keep older server. They can wait for
  // hours, so they are listed rather than left to a header the user may not look at.
  const waitingOn = new Set<string>();
  for (const p of src.pendingReplaces ?? []) {
    waitingOn.add(p.hostKey);
    const label = labelOf(p.hostKey, hostByKey.get(p.hostKey)?.label ?? null) ?? p.hostKey;
    const key = `notice:replace-when-idle:${p.hostKey}`;
    const phase = p.phase ?? 'drain';
    const words = inboxFlowWords({ phase, held: p.held ?? 0, working: p.working ?? 0, needsInput: p.needsInput ?? 0 }, label);
    if (!words) continue;
    review.push({
      key,
      item: { kind: 'notice', key, notice: 'replace-when-idle', hostKey: p.hostKey },
      section: 'review',
      title: words.title,
      orb: 'unv',
      phrases: words.phrases,
      where: [],
      since: src.returnedAt(key, src.now),
      // Keep older server takes a DRAIN back (held terminals then start on the current server); past it, nothing is left to take back.
      act: phase === 'drain' ? { act: 'keep-older', hostKey: p.hostKey } : null,
      open: null
    });
  }

  const older = src.hosts.filter((h) => h.cell.olderServer && !hostsWithQuestion.has(h.key) && !waitingOn.has(h.key));
  if (older.length === 1) {
    const h = older[0];
    const label = labelOf(h.key, h.label) ?? h.key;
    const key = `notice:older-server:${h.key}`;
    review.push({
      key,
      item: { kind: 'notice', key, notice: 'older-server', hostKey: h.key },
      section: 'review',
      title: label,
      // Not 'exit': the hollow square means an exited process, and this host's server is up and
      // serving. The ring + ? is the rail's "check this, nothing is broken" (warn tone).
      orb: 'unv',
      phrases: ['kept its older server'],
      where: [],
      since: src.returnedAt(key, src.now),
      act: { act: 'replace-now', hostKey: h.key },
      open: { act: 'replace-now', hostKey: h.key }
    });
  } else if (older.length > 1) {
    const hostKeys = older.map((h) => h.key).sort(cmp);
    const labels = older.map((h) => labelOf(h.key, h.label) ?? h.key).sort(cmp);
    // One key for the group, whatever hosts are in it: the row keeps its place as hosts join or
    // leave, instead of being re-filed as a new item each time.
    const key = 'notice:older-server:*';
    review.push({
      key,
      item: { kind: 'notice', key, notice: 'older-server', hostKey: null, hostKeys },
      section: 'review',
      title: `${older.length} hosts kept older servers`,
      orb: 'unv',
      phrases: [labels.join(', ')],
      where: [],
      since: src.returnedAt(key, src.now),
      act: { act: 'replace-all', hostKeys },
      open: { act: 'replace-all', hostKeys }
    });
  }

  /** A waiting terminal no desktop shows. It had no row anywhere but the dock, so nobody heard its question. */
  function unplacedEntry(u: InboxUnplaced): InboxEntry {
    const key = `unplaced:${u.daemonProcessId}`;
    const act: InboxAct = { act: 'show-terminal', daemonProcessId: u.daemonProcessId };
    const host = labelOf(u.hostKey, u.hostLabel) ?? u.hostKey;
    const base = {
      key,
      item: { kind: 'unplaced' as const, key, daemonProcessId: u.daemonProcessId, ask: u.ask },
      section: 'needs' as const,
      orb: 'needs' as const,
      phrases: ['waiting on you', 'not on a desktop'],
      since: u.since,
      act,
      open: act,
      ...terminalClear(u.daemonProcessId, u.askId ?? null)
    };
    const facts = src.describe?.(u.daemonProcessId);
    if (!facts) return { ...base, title: u.title, where: u.hostKey !== 'local' ? [host] : [] };
    const card = inboxCardModel(terminalDescriptor({
      ...facts,
      host,
      hostTitle: hostTitleOf(u.hostKey, u.hostLabel),
      stateLabel: 'waiting on you',
      stateSince: u.since ?? null,
      background: src.backgroundOf?.(u.daemonProcessId) ?? null
    }, src.now));
    cardHosts.set(card, u.hostKey);
    return { ...base, title: card.headline, card, where: [] };
  }

  /**
   * A terminal another window holds: named as every terminal card is (the shared descriptor, from what the daemon
   * says about THAT terminal), with Take over here (when the holder is known), Open (when this page shows it) and
   * Dismiss. It used to be titled by its kind alone ("Session") with no act, and nothing took it down.
   */
  function heldElsewhereEntry(u: InboxUnowned, key: string, what: string): InboxEntry {
    const ref = u.ref ?? null;
    const open: InboxAct | null = ref ? { act: 'open', ref } : null;
    const act: InboxAct | null = u.holderClientId ? { act: 'take-over', interruptionId: u.id } : open;
    const base = {
      key,
      item: { kind: 'return', key, interruptionId: u.id, reason: u.reason } as InboxItem,
      section: 'needs' as const,
      orb: 'needs' as const,
      phrases: ['held in another window'],
      since: u.at,
      act,
      open,
      clear: { act: 'dismiss', interruptionId: u.id } as InboxAct
    };
    const facts = u.sessionId ? src.describe?.(u.sessionId) : undefined;
    const hostKey = u.hostKey ?? 'local';
    const host = labelOf(hostKey, hostByKey.get(hostKey)?.label ?? null) ?? hostKey;
    if (facts) {
      const card = inboxCardModel(terminalDescriptor({
        ...facts,
        host,
        hostTitle: hostTitleOf(hostKey, hostByKey.get(hostKey)?.label ?? null),
        stateLabel: 'Held in another window',
        stateSince: u.at ?? null
      }, src.now));
      cardHosts.set(card, hostKey);
      const desk = u.desktopName ?? '';
      const same = (a: string | null | undefined) => !!a && a.toLowerCase() === desk.toLowerCase();
      const printDesktop = !!desk && !same(host) && !same(card.headline);
      return { ...base, title: card.headline, card, where: printDesktop ? [desk] : [], ...(desk ? { whereTitle: desk } : {}) };
    }
    // Not described yet (an older daemon, or before its first activity frame): the pane's own label, else its kind,
    // and always where it is.
    const where = [u.desktopName, hostKey !== 'local' ? host : null].filter((x): x is string => !!x);
    return { ...base, title: u.label?.trim() || capitalise(what), where };
  }

  // --- A card names its host only when that tells the user something (docs/design/terminal-names.md) ---
  // The cards span hosts, and this one is not the window's own; then once, as its alias.
  const shows = hostWorthShowing(cardHosts.values());
  for (const [card, key] of cardHosts) if (!shows(key)) card.host = null;

  // --- Order (§3.2): keys are immutable, the list changes by insert and remove only -------------

  needs.sort((a, b) => needsRank(a) - needsRank(b) || (a.since ?? Infinity) - (b.since ?? Infinity) || cmp(a.key, b.key));
  review.sort((a, b) => (b.since ?? 0) - (a.since ?? 0) || cmp(a.key, b.key));
  const oldestFirst = (a: InboxEntry, b: InboxEntry) => (a.since ?? Infinity) - (b.since ?? Infinity) || cmp(a.key, b.key);
  working.sort(oldestFirst);
  noStatus.sort(oldestFirst);

  return { needs, review, working, noStatus };

  function hostLineOf(key: string): string[] | undefined {
    const h = hostByKey.get(key);
    if (!h || h.cell.state === 'connected') return undefined;
    return hostPhrases(labelOf(key, h.label) ?? key, { ...h.cell });
  }

  function takeFolded(key: string): number | undefined {
    const n = folded.get(key);
    if (!n) return undefined;
    folded.set(key, 0);
    return n;
  }
}

function capitalise(s: string): string {
  return s ? s[0].toUpperCase() + s.slice(1) : s;
}

function cmp(a: string, b: string): number {
  return a < b ? -1 : a > b ? 1 : 0;
}

// --- Predicates (§2.4) --------------------------------------------------------------------------

export function isBlocked(item: InboxItem): boolean {
  switch (item.kind) {
    case 'thread':
      return isBlockedNode(item.node);
    case 'request':
    case 'unplaced':
    case 'surface':
      return true;
    case 'return':
      return item.reason === 'held-elsewhere';
    case 'project-notice':
      return item.action;
    case 'outcome':
      return item.outcome === 'asked';
    default:
      return false;
  }
}

/**
 * Counts toward the pulse, the Inbox count, Ctrl+Alt+J and attention. Snooze arrives in 2b-ii;
 * until then every blocked item is eligible.
 */
export function isEligible(entry: InboxEntry): boolean {
  return entry.section === 'needs' && isBlocked(entry.item);
}

/** The eligible items in Inbox order. */
export function eligibleOf(lists: InboxLists): InboxEntry[] {
  return lists.needs.filter(isEligible);
}

/**
 * The next eligible item after the cursor, in Inbox order, wrapping (§2.4: replaces the old
 * terminal-only walk Ctrl+Alt+J used to take). A cursor no longer listed starts from the top; with one item
 * that is the cursor, it is returned again, since there is nowhere else to go and the user asked.
 */
export function nextEligible(lists: InboxLists, cursorKey: string | null): InboxEntry | undefined {
  const all = eligibleOf(lists);
  if (all.length === 0) return undefined;
  const at = cursorKey ? all.findIndex((e) => e.key === cursorKey) : -1;
  return all[(at + 1) % all.length];
}

