/**
 * What the daemon thinks an ordinary terminal is doing — `needs-input` / `working` / `idle` — as
 * pushed in `process:activity`. The daemon owns the answer (it holds the screen, and outlives this
 * window); this store only remembers the latest one per process so a card can render it.
 *
 * Absence means "unknown", never "idle": an older daemon sends nothing, and a program the
 * classifier does not recognise is not reported at all.
 */
import { flushSync, untrack } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';
import { clearedAsks } from './cleared-asks.svelte';
import { on } from './messages';
import { tryRequest } from './rpc';
import { hostLinks } from './host-links.svelte';
import { processMessages } from './process-messages.svelte';
import { readUserVars, sameUserVars } from '$lib/terminal/user-vars';
import { readBadges, sameBadges, type ActivityBadge } from '$lib/terminal/activity-badges';
import { readProgramStatus, sameProgramStatus, type ProgramStatusRecord } from '$lib/terminal/program-status';
import type { PlaceDelivery } from '$lib/types/session-models';
import type { Quiet } from '$lib/utils/activity-state';
import { terminalPlaces, type TerminalPlace } from './terminal-places.svelte';
import { activityFlow } from './activity-flow.svelte';
import { readPrompt } from '$lib/utils/prompt-answer';
import type { ProjectPrompt } from '$lib/types/project-summary';
import { readWhy, sameWhy, type ActivityWhy } from '$lib/utils/activity-why';
import { readAttention, sameAttention, shownState, shownWhy, type AskAttention } from '$lib/utils/ask-attention';

export type DaemonActivity = 'needs-input' | 'working' | 'idle' | 'unknown';

/** The daemon's `inferred` (StateSummary): a model's guess from the screen. */
export interface InferredStatus {
  state: 'needs-input' | 'working' | 'idle' | 'done';
  title: string;
  /** Epoch ms of the screen it was read from. */
  at: number;
  model: string;
}

const INFERRED_STATES = new Set(['needs-input', 'working', 'idle', 'done']);

/** The wire's `inferred`, re-checked: a known state and a bounded, non-empty title; anything else is none. */
export function readInferred(raw: unknown): InferredStatus | undefined {
  if (!raw || typeof raw !== 'object') return undefined;
  const r = raw as Record<string, unknown>;
  if (typeof r.state !== 'string' || !INFERRED_STATES.has(r.state)) return undefined;
  if (typeof r.title !== 'string' || !r.title.trim()) return undefined;
  return {
    state: r.state as InferredStatus['state'],
    title: r.title.trim().slice(0, 120),
    at: typeof r.at === 'number' ? r.at : 0,
    model: typeof r.model === 'string' ? r.model.slice(0, 64) : ''
  };
}

export interface ProcessActivity {
  state: DaemonActivity;
  /**
   * `background`: the daemon says the agent's turn is over but work it started still runs and will wake
   * it (`ActivityClassifier.HoldForBackground`). The state stays `working` — nothing is owed by the user —
   * and this says why, so a row can draw the slow background orb instead of spinning like a live turn.
   */
  phase?: 'background';
  /** The screen line that justified it (the question being asked), shown so a wrong guess is visible. */
  evidence?: string;
  /** As of the frame that carried it: frames are sent on change, so this is never "how long has it been quiet". */
  lastOutputAt?: string;
  /**
   * Gone quiet while working, as the daemon decided it (`ActivityQuiet.cs`): its last sign of life and what it checked
   * before saying so. The one source of "no output for a while" for a terminal; absent when it is not quiet.
   */
  quiet?: Quiet;
  /**
   * Is it stuck, and on what — the daemon's one decision (`ActivityWhy.cs`): level, headline, detail, the time its
   * age is measured from and the threshold past which that age means it may be stuck. The window formats it only.
   */
  why?: ActivityWhy;
  /** What the user did about its asks; `state` and `why` above already follow it (`ask-attention.ts`). */
  attention?: AskAttention;
  /** The account question it stands at, with its choices (`account-ask.ts`): the daemon sends no other question here. */
  prompt?: ProjectPrompt;
  /** The program's own one-line status (`OSC 1337;BeagleStatus=`, or `process.reportActivity {status}`). */
  status?: string;
  /** 0-100 when the program reports determinate progress. */
  progress?: number;
  /** normal | error | indeterminate | paused — absent when no progress is shown. */
  progressState?: string;
  /** The window title the program set (OSC 0/2) — for Claude Code, what the session is about. */
  title?: string;
  /**
   * The agent CLI the daemon found running in this terminal (`claude`, `codex`, `gemini`, …), by its
   * own rule (AgentProcessDetector); absent for anything else. The dock card's mark names it.
   */
  agent?: string;
  /** What an agent CLI still has running behind its turn, as its footer counts it. */
  background?: BackgroundWork;
  /** Its last turn ended and nobody has read it yet — the daemon keeps it (`turn-outcomes.svelte.ts`). */
  outcome?: ActivityOutcome;
  /**
   * The user variables the program set (OSC 1337 SetUserVar), as the daemon keeps them: bounded,
   * sanitized text to show, never act on (user-vars.ts).
   */
  userVars?: Record<string, string>;
  /**
   * The program's own status badges (`key=value`, at most four), as the daemon keeps them: display text,
   * pressable when they carry an action (activity-badges.ts). Never an attention state.
   */
  badges?: ActivityBadge[];
  /**
   * The program's own status records (OSC 7501 and the aliases the daemon maps onto it), root first, as the daemon
   * keeps them: display text, re-checked here (program-status.ts). The state above already reflects them.
   */
  programStatus?: ProgramStatusRecord[];
  /**
   * A cheap model's guess at what the terminal is doing, read from its screen by the daemon's optional state
   * summarizer — sent only while the program has said nothing newer of itself, so its own word always wins.
   * Display text marked as a guess; never the state above, never acted on.
   */
  inferred?: InferredStatus;
  /**
   * The project the process is in, as the daemon names it (a listing row or a push; a push into no project
   * clears it). Prefer `placeOf`, which a listing refreshes for a known process too. The
   * daemon's word, read wherever the page has no directory of its own for the process: a terminal
   * docked from an inline block, or the block itself.
   */
  project?: { key: string; name: string };
  /** Epoch ms its current turn began (the daemon's `turnStartedAt`): what "time on task" is measured from. */
  turnStartedAt?: number;
  /**
   * Epoch ms this state began: the daemon's `stateSince`, absent when it does not know or is too old to say; for a
   * question the window itself holds here, when that question was raised.
   */
  stateSince?: number;
}

/**
 * What the daemon calls a terminal (`TerminalNaming`, docs/design/terminal-names.md): the name every surface shows,
 * where it came from, and the raw command line as detail. Kept for every terminal the daemon has described — a plain
 * shell the activity record forgets still has a name.
 */
export interface TerminalNameFacts {
  name: string;
  nameSource: string;
  commandLine?: string;
}

export type { TerminalPlace } from './terminal-places.svelte';

export interface ActivityOutcome {
  /** When the turn ended, epoch ms (daemon clock). */
  at: number;
  said: string | null;
  /** The daemon's verdict (`TurnOutcome.Kind`): a turn that ended on a question is `asked`. Absent from an older daemon. */
  kind?: 'finished' | 'asked';
  sessionManagerId?: string;
}

/**
 * Work an agent started that outlives its turn: background agents, shells, monitors and other tasks.
 * Each wakes the agent when it ends, so the daemon holds the agent working while any runs (`phase`).
 */
export interface BackgroundWork {
  agents: number;
  shells: number;
  monitors: number;
  /** Tasks of no kind above (a workflow, an MCP task), or what a footer counts only as "background tasks". */
  other?: number;
  /** The background agents its panel lists, top first (it may show fewer than `agents`). */
  subagents?: Subagent[];
}

/** One background agent: its type, what it is about, and what it is waiting on ("2 shells"). */
export interface Subagent {
  kind: string;
  doing?: string;
  waitingOn?: string;
}

interface ActivityPayload {
  title?: string | null;
  agent?: string | null;
  processId?: string;
  state?: string;
  phase?: string | null;
  evidence?: string | null;
  lastOutputAt?: string | null;
  quiet?: { since?: unknown; why?: unknown } | null;
  why?: unknown;
  attention?: unknown;
  prompt?: unknown;
  status?: string | null;
  progress?: number | null;
  progressState?: string | null;
  background?: Partial<BackgroundWork> | null;
  sessionManagerId?: string | null;
  outcome?: { at?: number | null; said?: string | null; kind?: string | null } | null;
  userVars?: unknown;
  badges?: unknown;
  programStatus?: unknown;
  inferred?: unknown;
  project?: { key?: string | null; name?: string | null; branch?: string | null } | null;
  folder?: string | null;
  name?: string | null;
  nameSource?: string | null;
  commandLine?: string | null;
  turnStartedAt?: number | null;
  stateSince?: number | null;
  /** Unread messages in its mailbox (`process-messages` reads it). */
  mail?: unknown;
}

function quietOfPayload(q: ActivityPayload['quiet']): Quiet | undefined {
  if (!q || typeof q.since !== 'number' || !Number.isFinite(q.since)) return undefined;
  const why = typeof q.why === 'string' && q.why.trim() ? q.why.trim().slice(0, 200) : undefined;
  return { since: q.since, ...(why ? { why } : {}) };
}

function projectOf(p: ActivityPayload): ProcessActivity['project'] {
  const name = typeof p.project?.name === 'string' ? p.project.name.trim() : '';
  return name ? { key: typeof p.project?.key === 'string' ? p.project.key : '', name } : undefined;
}

function outcomeOf(p: ActivityPayload): ActivityOutcome | undefined {
  const o = p.outcome;
  if (!o || typeof o.at !== 'number') return undefined;
  return {
    at: o.at,
    said: o.said ?? null,
    ...(o.kind === 'asked' || o.kind === 'finished' ? { kind: o.kind } : {}),
    ...(p.sessionManagerId ? { sessionManagerId: p.sessionManagerId } : {})
  };
}

function backgroundOf(b: Partial<BackgroundWork> | null | undefined): BackgroundWork | undefined {
  if (!b) return undefined;
  const n = (v: unknown) => (typeof v === 'number' && v > 0 ? Math.floor(v) : 0);
  const subagents = Array.isArray(b.subagents)
    ? b.subagents.filter((a) => a && typeof a.kind === 'string').map((a) => ({
        kind: a.kind,
        ...(typeof a.doing === 'string' && a.doing ? { doing: a.doing } : {}),
        ...(typeof a.waitingOn === 'string' && a.waitingOn ? { waitingOn: a.waitingOn } : {})
      }))
    : [];
  const other = n(b.other);
  const work: BackgroundWork = {
    agents: n(b.agents), shells: n(b.shells), monitors: n(b.monitors),
    ...(other ? { other } : {}), ...(subagents.length ? { subagents } : {})
  };
  return work.agents || work.shells || work.monitors || other || subagents.length ? work : undefined;
}

function sameBackground(a: BackgroundWork | undefined, b: BackgroundWork | undefined): boolean {
  return a === b || (!!a && !!b && JSON.stringify(a) === JSON.stringify(b));
}

/** A program's own notification (`process:notify`). `seq` makes two identical ones distinct. */
export interface ProcessNotification {
  seq: number;
  title: string;
  body: string;
}

interface NotifyPayload {
  processId?: string;
  title?: string;
  body?: string;
}

const KNOWN = new Set<string>(['needs-input', 'working', 'idle']);

/** `process:listActivity`'s reply: one row per live process, in `process:activity`'s shape. */
interface ListActivityResult {
  processes?: ActivityPayload[];
}

/**
 * Per-process cells (SPEC 2.5). `apply` replaces the whole `byProcess` record, so a reader of it
 * wakes on every process's update; a reader of a cell wakes only when that cell changes.
 */
export interface StatusCell {
  state: DaemonActivity;
  /**
   * When this state began: the daemon's `stateSince` when it gave one, so a reload does not start the age again; else when
   * this page first saw the state, carried across updates that do not change it.
   */
  since: number;
  /**
   * Working but gone quiet (the daemon's `quiet`), carried here as well as on the telemetry so the rail's derivations
   * (a desktop's `N quiet`) read it from the state relay. Changes once per stall, so it costs the relay nothing.
   */
  quiet?: Quiet;
  /** The agent CLI in it, carried here for the same readers: an agent the daemon has no state for is not `running`. */
  agent?: string;
}

/** The leaf telemetry: what one row shows and nothing derives from. The state and its time are the state cell's. */
export type TelemetryCell = Omit<ProcessActivity, 'state' | 'stateSince'>;

function sameTelemetry(a: TelemetryCell, b: TelemetryCell): boolean {
  return a.lastOutputAt === b.lastOutputAt && sameWhy(a.why, b.why) && sameAttention(a.attention, b.attention) && a.prompt?.id === b.prompt?.id && a.quiet?.since === b.quiet?.since && a.quiet?.why === b.quiet?.why
    && a.evidence === b.evidence && a.phase === b.phase && a.status === b.status
    && a.progress === b.progress && a.progressState === b.progressState && a.title === b.title
    && a.agent === b.agent && a.turnStartedAt === b.turnStartedAt && a.project?.key === b.project?.key
    && sameBackground(a.background, b.background) && a.outcome?.at === b.outcome?.at
    && sameUserVars(a.userVars, b.userVars) && sameBadges(a.badges, b.badges)
    && sameProgramStatus(a.programStatus, b.programStatus)
    && a.inferred?.at === b.inferred?.at && a.inferred?.title === b.inferred?.title && a.inferred?.state === b.inferred?.state;
}

/** Told of every change, in order — for a consumer that reacts to transitions, not to the latest value. */
export interface ProcessActivityListener {
  /** `next` is undefined when the process's activity was forgotten (exited, or no longer classified). */
  activity?(processId: string, next: ProcessActivity | undefined): void;
  notify?(processId: string, notification: ProcessNotification): void;
}

/** One per page; exported so that a test can open a second page. */
export function createProcessActivityStore() {
  // Keyed reactivity (SvelteMap): an update to one process wakes the readers of THAT process. It was a record replaced
  // whole on every push (`{ ...byProcess, [id]: next }`), which copied every process's entry and woke every reader of
  // any process — each card, row and ring re-derived on every other terminal's push, O(terminals) per event.
  const byProcess = new SvelteMap<string, ProcessActivity>();
  /** Each terminal's name as its daemon resolved it; replaced only when it changes, so a read wakes on a rename. */
  const names = new SvelteMap<string, TerminalNameFacts>();
  /** The session manager each terminal's daemon names it under: where a fact about it is sent back to. Not reactive. */
  const sessionManagers = new Map<string, string>();
  /** What the user did about each terminal's asks. Apart from the record, which forgets a plain shell: one that is ignored must still be listed as such. */
  const attentions = new SvelteMap<string, AskAttention>();

  function noteName(id: string, payload: ActivityPayload, listed = false) {
    // Where it is is kept apart from the activity record: a plain shell the record forgets is still in a project.
    // A listing row settles it even when it names none (terminal-places `listed`).
    terminalPlaces.note(id, payload as PlaceDelivery, listed);
    const name = typeof payload.name === 'string' ? payload.name.trim() : '';
    // An older daemon sends its spawn name as `name` with no source: that is not a resolved name.
    if (!name || typeof payload.nameSource !== 'string' || !payload.nameSource) return;
    const commandLine = typeof payload.commandLine === 'string' && payload.commandLine ? payload.commandLine : undefined;
    const was = names.get(id);
    if (was && was.name === name && was.nameSource === payload.nameSource && was.commandLine === commandLine) return;
    names.set(id, { name, nameSource: payload.nameSource, ...(commandLine ? { commandLine } : {}) });
  }
  /**
   * `needs-input` the GUI itself knows of, and the daemon cannot: a question about this process's host
   * that only the user can answer (a secret consent, SPEC §6.2). It outranks the daemon's word while
   * it is held — the terminal IS waiting on the user, whatever its screen shows — and the daemon's
   * latest word is kept underneath, so a release shows what is true now, not a stale guess.
   */
  let held = $state<Record<string, ProcessActivity>>({});
  /** The question behind each hold, by the id its asker gave it: what a clear names (`cleared-asks.svelte.ts`). */
  const heldAsks = new Map<string, string>();

  /**
   * When this page first saw each terminal's current daemon state: its age when the daemon gives none. Kept apart from
   * the state cell, which shows the window's own question and that question's time while one is held.
   */
  const daemonSeen = new Map<string, { state: DaemonActivity; since: number }>();

  const holdKey = (id: string) => `hold:${heldAsks.get(id)}`;

  /**
   * The window's own wait is what shows for it. One the user cleared is still asked, and answered where it always is, but
   * the daemon's word shows again.
   */
  function raised(id: string): boolean {
    return id in held && !clearedAsks.has(holdKey(id));
  }

  function effective(id: string): ProcessActivity | undefined {
    return raised(id) ? held[id] : byProcess.get(id);
  }
  const statusCells = new SvelteMap<string, StatusCell>();
  const telemetryCells = new SvelteMap<string, TelemetryCell>();

  /** Sets each cell only when it changed — a `set` notifies even with an equal value. */
  function writeCells(id: string, next: ProcessActivity, since: number) {
    const status = statusCells.get(id);
    if (!status || status.state !== next.state || status.since !== since || status.quiet?.since !== next.quiet?.since || status.agent !== next.agent) {
      statusCells.set(id, { state: next.state, since, ...(next.quiet ? { quiet: next.quiet } : {}), ...(next.agent ? { agent: next.agent } : {}) });
    }
    const { state: _state, stateSince: _stateSince, ...telemetry } = next;
    const held = telemetryCells.get(id);
    if (!held || !sameTelemetry(held, telemetry)) telemetryCells.set(id, telemetry);
  }

  /** Shows the daemon's word, with its time, or the page's own when it gave none. */
  function writeDaemonCells(id: string, daemon: ProcessActivity) {
    writeCells(id, daemon, daemon.stateSince ?? daemonSeen.get(id)?.since ?? Date.now());
  }

  function dropCells(id: string) {
    statusCells.delete(id);
    telemetryCells.delete(id);
  }
  let unsubs: Array<() => void> = [];
  const listeners = new Set<ProcessActivityListener>();
  // When each process was last told anything (a push, or forgotten), on a counter: a listing answered
  // after that is older than what the page already holds, and must not replace it.
  let clock = 0;
  const touched = new Map<string, number>();
  const seeding = new Set<string>();
  // Whether a listing that may name places is still to come: one in flight, or none answered yet since the page
  // loaded. A row reserves the line for its place only then — at load, never for a terminal started later.
  let listingsInFlight = $state(0);
  let listedOnce = $state(false);
  const MAX_TOUCHED = 4096;

  function touch(id: string) {
    touched.delete(id);
    touched.set(id, ++clock);
    // Bounded: only a listing in flight reads it, and that is about the newest processes.
    if (touched.size > MAX_TOUCHED) touched.delete(touched.keys().next().value!);
  }

  /**
   * Asks a host for every process's current activity (`process:listActivity`) and fills in the ones this
   * page has heard nothing about. The daemon pushes `process:activity` once per state to each of its
   * clients, and the client is the GUI backend's bridge, which outlives the page: a reloaded page was
   * never told again about a terminal whose state had not changed since, and neither was a page that
   * missed the one push. Its row then lost the agent's mark, the project and the title the daemon
   * reports, and fell back to the bare command ("claude") until the terminal next changed state, which
   * for an agent idling at its prompt can be hours. A listing for every host this window is connected to (host-links.svelte.ts) closes that, whatever
   * dropped the push. What a push said after the request was sent wins over the listing.
   */
  async function seed(sessionManagerId: string): Promise<void> {
    if (!sessionManagerId || seeding.has(sessionManagerId)) return;
    seeding.add(sessionManagerId);
    listingsInFlight++;
    const asked = clock;
    const mailAsked = processMessages.mark();
    try {
      const outcome = await tryRequest<ListActivityResult>('process:listActivity', { sessionManagerId });
      // A host whose daemon predates the listing has nothing to add; the pushes still come.
      if (!outcome.ok) return;
      for (const row of outcome.value.processes ?? []) {
        const id = row?.processId;
        // Its unread messages, for every terminal: a count can have moved while nothing else about it did.
        processMessages.listed(row, sessionManagerId, mailAsked);
        // Whether its working ring turns now (ActivityFlow): the listing is as of the reply, newer than any push before it.
        activityFlow.listed(id, (row as { flowing?: unknown }).flowing);
        // The name is always the listing's to give: a known terminal's push may have come from a daemon that
        // named it before the user renamed it from another client.
        if (id && (touched.get(id) ?? 0) <= asked) noteName(id, row, true);
        if (!id || (touched.get(id) ?? 0) > asked) continue;
        // A known one keeps what its push said, unless what the user put away changed while this page was not linked:
        // that clear, or the new ask after it, was pushed once and is not sent again.
        if (byProcess.has(id) && sameAttention(untrack(() => attentions.get(id)), readAttention(row.attention))) continue;
        apply(row);
      }
    } finally {
      seeding.delete(sessionManagerId);
      listingsInFlight--;
      listedOnce = true;
    }
  }

  function apply(payload: ActivityPayload) {
    const id = payload.processId;
    if (!id) return;
    touch(id);
    if (typeof payload.sessionManagerId === 'string' && payload.sessionManagerId) sessionManagers.set(id, payload.sessionManagerId);
    // A state this build does not know is treated as no information, not as a guess. The exception is a
    // program that has told us something itself (a status line, progress): the daemon cannot classify a
    // plain shell, but what that shell SAID is still worth keeping, under an honest 'unknown'.
    const known = !!payload.state && KNOWN.has(payload.state);
    noteName(id, payload);
    const attention = readAttention(payload.attention);
    if (!attention) attentions.delete(id);
    else if (!sameAttention(untrack(() => attentions.get(id)), attention)) attentions.set(id, attention);
    const userVars = readUserVars(payload.userVars);
    const badges = readBadges(payload.badges);
    const programStatus = readProgramStatus(payload.programStatus);
    const agent = typeof payload.agent === 'string' && payload.agent ? payload.agent : undefined;
    const hasOwnWords = !!agent || !!payload.status || typeof payload.progress === 'number' ||
      (!!payload.progressState && payload.progressState !== 'clear') || !!userVars || !!badges || !!programStatus;
    if (!known && !hasOwnWords) {
      forget(id);
      return;
    }
    const prompt = readPrompt(payload.prompt);
    const why = shownWhy(readWhy(payload.why), attention);
    const state = known ? shownState(payload.state as DaemonActivity, attention) : 'unknown';
    // A daemon that lost the time sends null: what it said before of the same state stands.
    const was = untrack(() => byProcess.get(id));
    const stateSince = typeof payload.stateSince === 'number' && payload.stateSince > 0
      ? payload.stateSince
      : was?.state === state ? was.stateSince : undefined;
    const next: ProcessActivity = {
      state,
      ...(stateSince !== undefined ? { stateSince } : {}),
      ...(known && payload.state === 'working' && payload.phase === 'background' ? { phase: 'background' as const } : {}),
      evidence: payload.evidence ?? undefined,
      lastOutputAt: payload.lastOutputAt ?? undefined,
      ...(known && payload.state === 'working' ? { quiet: quietOfPayload(payload.quiet) } : {}),
      ...(why ? { why } : {}),
      ...(attention ? { attention } : {}),
      ...(prompt ? { prompt } : {}),
      status: payload.status ?? undefined,
      progress: typeof payload.progress === 'number' ? payload.progress : undefined,
      progressState: payload.progressState ?? undefined,
      title: payload.title ?? undefined,
      agent,
      background: backgroundOf(payload.background),
      outcome: outcomeOf(payload),
      userVars,
      badges,
      programStatus,
      inferred: readInferred(payload.inferred),
      // A push that settles the place (a folder: it is in no project now) replaces it; one silent on the place keeps it.
      // Surfaces read the place (`placeOf`), which a listing also refreshes for a terminal already known.
      project: projectOf(payload) ?? ('folder' in payload ? undefined : was?.project),
      ...(typeof payload.turnStartedAt === 'number' && payload.turnStartedAt > 0 ? { turnStartedAt: payload.turnStartedAt } : {})
    };
    byProcess.set(id, next);
    if (daemonSeen.get(id)?.state !== state) daemonSeen.set(id, { state, since: Date.now() });
    if (raised(id)) return;
    writeDaemonCells(id, next);
    flushSync();
    for (const l of listeners) l.activity?.(id, next);
  }

  /**
   * `ask` names the question: another one with the same words is held anew, from now, and shows although the last was
   * cleared. The same one delivered again keeps its time, also with other words.
   */
  function hold(id: string, evidence: string, ask: string) {
    const was = heldAsks.get(id) === ask ? held[id] : undefined;
    if (was?.evidence === evidence) return;
    const since = was?.stateSince ?? Date.now();
    const next: ProcessActivity = { state: 'needs-input', evidence, stateSince: since };
    const showed = raised(id);
    heldAsks.set(id, ask);
    held = { ...held, [id]: next };
    if (!raised(id)) {
      // Cleared before a reload, or on another terminal of the same host.
      if (showed) showDaemons(id);
      return;
    }
    writeCells(id, next, since);
    flushSync();
    for (const l of listeners) l.activity?.(id, next);
  }

  /** Whether the user cleared the question `ask` (`hold`'s): another one its asker has open should show instead. */
  function holdCleared(ask: string): boolean {
    return clearedAsks.has(`hold:${ask}`);
  }

  function release(id: string) {
    if (!(id in held)) return;
    const showed = raised(id);
    const { [id]: _gone, ...rest } = held;
    held = rest;
    heldAsks.delete(id);
    // A cleared one gave way when it was cleared.
    if (showed) showDaemons(id);
  }

  /** The window's wait no longer shows: the daemon's latest word does. */
  function showDaemons(id: string) {
    const daemon = byProcess.get(id);
    if (daemon) writeDaemonCells(id, daemon);
    else dropCells(id);
    flushSync();
    for (const l of listeners) l.activity?.(id, daemon);
  }

  /** The user cleared the window's own wait on this terminal. False when it holds none. */
  function clearHold(id: string): boolean {
    if (!raised(id)) return false;
    const key = holdKey(id);
    // One question can hold every terminal of its host: cleared once, it gives way on all of them.
    const shown = Object.keys(held).filter((other) => raised(other) && holdKey(other) === key);
    clearedAsks.clear(key);
    held = { ...held };
    for (const other of shown) showDaemons(other);
    return true;
  }

  let notifySeq = 0;
  let notifications = $state<Record<string, ProcessNotification>>({});

  /** Only the latest per process is kept: a notification is news once, and the consumer reacts to `seq`. */
  function applyNotify(payload: NotifyPayload) {
    const id = payload.processId;
    if (!id || (!payload.title && !payload.body)) return;
    const notification = { seq: ++notifySeq, title: payload.title ?? '', body: payload.body ?? '' };
    notifications = { ...notifications, [id]: notification };
    flushSync();
    for (const l of listeners) l.notify?.(id, notification);
  }

  function forget(id: string) {
    touch(id);
    if (!byProcess.has(id)) return;
    byProcess.delete(id);
    daemonSeen.delete(id);
    // Typing into the terminal does not answer a question the GUI is holding open for it.
    if (raised(id)) return;
    dropCells(id);
    flushSync();
    for (const l of listeners) l.activity?.(id, undefined);
  }

  /**
   * The process ended: nothing of it is kept. `forget` alone (also the "user answered" path, which
   * must not lose the latest notification) left one notification per process that ever raised one,
   * for the life of the page.
   */
  function retire(id: string) {
    if (id in held) {
      const { [id]: _gone, ...rest } = held;
      held = rest;
      heldAsks.delete(id);
    }
    forget(id);
    names.delete(id);
    attentions.delete(id);
    sessionManagers.delete(id);
    terminalPlaces.forget(id);
    if (!byProcess.has(id)) dropCells(id);
    if (!(id in notifications)) return;
    const { [id]: _gone, ...rest } = notifications;
    notifications = rest;
    flushSync();
  }

  return {
    /** The state cell: `{ state, since }`, invalidated only when this process's state changes. */
    statusCell(processId: string | undefined): StatusCell | undefined {
      return processId ? statusCells.get(processId) : undefined;
    },
    /** Every state cell, for the rail's activity relay (spec §2.5); a read wakes on any change. */
    allStatusCells(): Iterable<readonly [string, StatusCell]> {
      return statusCells.entries();
    },
    /** The telemetry cell, invalidated only when one of this process's telemetry fields changes. */
    telemetryCell(processId: string | undefined): TelemetryCell | undefined {
      return processId ? telemetryCells.get(processId) : undefined;
    },
    /** The daemon's latest word on a process, or undefined when it has said nothing. */
    get(processId: string | undefined): ProcessActivity | undefined {
      return processId ? effective(processId) : undefined;
    },
    /** Every terminal the daemon has described and not forgotten, with its latest word. Reactive (wakes on any change). */
    all(): Array<[string, ProcessActivity]> {
      return [...byProcess.keys()].map((id) => [id, effective(id)!] as [string, ProcessActivity]).filter(([, a]) => !!a);
    },
    /** The terminals at a prompt by their daemon's own word, those too on which the window's own question shows (`hold`). Reactive. */
    atPrompt(): string[] {
      return [...byProcess].flatMap(([id, a]) => (a.state === 'needs-input' ? [id] : []));
    },
    /** The session manager a terminal's daemon names it under, when it said: how to reach its host. */
    sessionManagerOf(processId: string | undefined | null): string | undefined {
      return processId ? sessionManagers.get(processId) : undefined;
    },
    /** What the user did about this terminal's asks, or undefined. Reactive. */
    attentionOf(processId: string | undefined | null): AskAttention | undefined {
      return processId ? attentions.get(processId) : undefined;
    },
    /** The terminals the user ignores, by daemon id. Reactive. */
    ignoredIds(): string[] {
      return [...attentions].filter(([, a]) => a.ignored).map(([id]) => id);
    },
    /** What the daemon calls this terminal (its resolved name), or undefined from a daemon too old to say. Reactive. */
    nameOf(processId: string | undefined | null): TerminalNameFacts | undefined {
      return processId ? names.get(processId) : undefined;
    },
    /** Where the daemon says this terminal works (project · branch, else a folder), or undefined. Reactive. */
    placeOf(processId: string | undefined | null): TerminalPlace | undefined {
      return terminalPlaces.of(processId);
    },
    /** A listing that may name terminals' places is still to come (one in flight, or none answered yet). Reactive. */
    placesPending(): boolean {
      return listingsInFlight > 0 || !listedOnce;
    },
    /** The user typed into it: whatever it was waiting for has been answered. */
    answered: forget,
    /** The GUI holds `needs-input` on this process until `release` (an open question about its host). */
    hold,
    release,
    clearHold,
    holdCleared,
    /** The window's own question this terminal waits on (`hold`), by its id; its daemon does not know. */
    holds: (id: string): string | null => (raised(id) ? heldAsks.get(id) ?? id : null),
    /** The processes currently held. */
    heldIds(): string[] {
      return Object.keys(held);
    },
    /** The process exited (`process:exited`): its state and its latest notification both go. */
    exited: retire,
    apply,
    applyNotify,
    /** The latest notification this process raised, if any. */
    notification(processId: string | undefined): ProcessNotification | undefined {
      return processId ? notifications[processId] : undefined;
    },
    subscribe(listener: ProcessActivityListener): () => void {
      listeners.add(listener);
      return () => { listeners.delete(listener); };
    },
    start() {
      if (unsubs.length) return;
      unsubs = [
        on<ActivityPayload>('process:activity', apply),
        on<NotifyPayload>('process:notify', applyNotify),
        on<{ processId?: string }>('process:exited', (p) => p.processId && retire(p.processId)),
        hostLinks.onLinked((l) => void seed(l.sessionManagerId))
      ];
    },
    /** Fills in what a host says about processes this page has not heard of (see `seed`). */
    seed,
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      byProcess.clear();
      daemonSeen.clear();
      held = {};
      heldAsks.clear();
      notifications = {};
      statusCells.clear();
      telemetryCells.clear();
      names.clear();
      attentions.clear();
      sessionManagers.clear();
      terminalPlaces.clear();
      touched.clear();
      seeding.clear();
      listingsInFlight = 0;
      listedOnce = false;
      clock = 0;
    }
  };
}

export const processActivity = createProcessActivityStore();
processActivity.start();
