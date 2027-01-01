/**
 * Who a process is, what it is on, and what its details card says — gathered from the stores, once,
 * for every surface that names a process that way: the dock card and the Desktops rail row. The
 * rules themselves are pure (`dock-identity.ts`, `dock-hover.ts`); this file only collects their
 * facts, so the two surfaces cannot disagree about which agent or which project a process is.
 *
 * Facts only: the agent is the daemon's word (`process.activity {agent}`) or the chat's provider,
 * the repository is the one the daemon read where the process runs. A PowerShell tab's shell moves,
 * so its session's CURRENT identity; a terminal's is where it was started.
 *
 * Call these inside a `$derived`: every read below is a rune-backed store, so the caller re-derives
 * when any of them changes.
 */
import type { DesktopProcess } from '$lib/types/desktop';
import type { RepoIdentity } from '$lib/types/terminal';
import type { AgentChatSlot } from '$lib/stores/desktop-overlay.svelte';
import type { ActivityState } from '$lib/utils/activity-state';
import { daemonTerminalName, processTitle } from '$lib/stores/process-title';
import { processActivity } from '$lib/stores/process-activity.svelte';
import { processSuspension } from '$lib/stores/process-suspension.svelte';
import { processPreview } from '$lib/stores/process-preview.svelte';
import { interruptions } from '$lib/stores/interruptions.svelte';
import { chatActivityState } from '$lib/stores/ai-chat.svelte';
import { activityClock } from '$lib/stores/activity-clock.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { processConnectionKey } from '$lib/stores/connection.svelte';
import { projectsStore } from '$lib/stores/projects.svelte';
import { surfaces } from '$lib/stores/surfaces.svelte';
import { pendingOf, reviewPlaceName } from '$lib/utils/review-list';
import { askText } from '$lib/utils/ask-text';
import { hostLabelOf } from '$lib/utils/host-name';
import { formatUserVars } from '$lib/terminal/user-vars';
import { processActivityState } from '$lib/utils/process-activity-state';
import { agentFace, chatLabelText, chosenName, dockIdentity, isKnownAgent, programOf, type DockIdentity } from '$lib/utils/dock-identity';
import { terminalLabel, type TerminalLabel } from '$lib/utils/terminal-label';
import { processLine, stateLine, type ProcessLine, type StateLine } from '$lib/utils/process-line';
import { dockHoverRows, lastNonBlank, type HoverRow } from '$lib/utils/dock-hover';
import { ringMotionWords } from '$lib/utils/ring-motion';
import { motion } from '$lib/stores/motion.svelte';
import { collapseHome, isCaseInsensitivePlatform } from '$lib/utils/path-display';
import { chatPlaces } from '$lib/stores/chat-places.svelte';
import { terminalPlaces, type CwdSource } from '$lib/stores/terminal-places.svelte';
import { knownComputers } from '$lib/stores/host-identity.svelte';
import { placeRepoIdentity } from '$lib/utils/chat-place';
import { consoleLinkWord, consoleMachine, isConsole } from '$lib/stores/console-identity';
import { CONSOLE_NAME } from '$lib/utils/console-face';

/** The id the daemon reports this process's activity and screen under. */
function activityIdOf(process: DesktopProcess): string {
  return process.daemonProcessId ?? process.id;
}

export interface ProcessWhere {
  cwd?: string;
  repo?: RepoIdentity;
}

/**
 * A terminal's place as every surface shows it (header, rail row, Projects tree, dock card, place card): one accessor,
 * one order. The order itself is the daemon's (`PlaceObserver`: the running program's own place, the shell's report only
 * while the shell is in front, a far host's report behind ssh, else unknown); this only adds what the page holds —
 * the shell's own place for a PowerShell tab, the last place of a terminal that has ended (`last`), and where it was
 * started when nothing was ever observed (`start`).
 */
export interface PlaceView {
  /** The full path; null when unknown (behind a transparent program, or never reported). */
  cwd: string | null;
  project: string | null;
  branch: string | null;
  /** Which fact said it: the daemon's word, `shell` for a PowerShell tab's session, `last` for an ended terminal. */
  source: CwdSource | 'shell' | 'last' | null;
  /** When it was observed (this page's clock), when the daemon said. */
  observedAt?: number;
  startedIn: string | null;
  /** The far host a `remote` place is on (its label by the window's host names), else null: the terminal's own host. */
  remoteHost: string | null;
  /** The home and platform of the host the path is on, for `formatPlacePath`; none for a far host. */
  home?: string;
  platform?: string;
}

/** A far host's name as OSC 7 gave it (`devbox-7.lan`), by the window's host names (`devbox`) when it is one of them. */
export function remoteHostLabel(host: string): string {
  const bare = host.toLowerCase().split('.')[0];
  for (const [key, computer] of knownComputers()) {
    if (computer.toLowerCase() === host.toLowerCase() || computer.toLowerCase().split('.')[0] === bare) return hostLabelOf(key);
  }
  return host;
}

function envOf(sessionManagerId: string | null | undefined, hostKey: string | null | undefined) {
  const own = sessionManagerId ? sessionManagerStore.getSessionManager(sessionManagerId) : undefined;
  if (own?.env?.home) return own.env;
  return hostKey ? sessionManagerStore.managersOn(hostKey).find((m) => m.env?.home)?.env : undefined;
}

/**
 * The place of the terminal the daemon reports under `activityId` (a tile's daemon process, or an inline terminal's
 * session): `startCwd` is where the page recorded it started, used only when nothing was ever observed; `ended` reads
 * its last observed place. `sessionManagerId` / `hostKey` find the host's home for display.
 */
export function terminalPlaceOf(
  activityId: string | null | undefined,
  f: { startCwd?: string | null; ended?: boolean; sessionManagerId?: string | null; hostKey?: string | null } = {}
): PlaceView {
  const place = activityId ? terminalPlaces.of(activityId) : undefined;
  const dir = place?.dir ?? (f.ended ? terminalPlaces.lastOf(activityId) : undefined);
  const env = envOf(f.sessionManagerId, f.hostKey);
  const project = place?.project?.name ?? null;
  const branch = place?.project?.branch ?? null;
  if (dir) {
    const remote = dir.source === 'remote';
    return {
      cwd: dir.cwd,
      project: remote ? null : project,
      branch: remote ? null : branch,
      source: f.ended ? 'last' : dir.source,
      observedAt: dir.observedAt,
      startedIn: dir.startedIn ?? f.startCwd ?? null,
      remoteHost: remote && dir.host ? remoteHostLabel(dir.host) : null,
      ...(remote ? {} : { home: env?.home, platform: env?.platform })
    };
  }
  // An older daemon (no directory facts), or a terminal not placed yet: where it was started, said as such.
  const start = f.startCwd ?? null;
  return {
    cwd: start, project, branch, source: start ? (f.ended ? 'last' : 'start') : null, startedIn: start,
    remoteHost: null, home: env?.home, platform: env?.platform
  };
}

/**
 * `terminalPlaceOf` for a process on a desktop: a terminal tile by its daemon id; a PowerShell tab by its session's
 * location (`shell`: where its next command runs); an agent chat by the daemon's chat place.
 */
export function terminalPlace(process: DesktopProcess, chat?: AgentChatSlot): PlaceView {
  const hostKey = processConnectionKey(process);
  const ended = process.state === 'exited';
  if (process.type === 'pty') {
    return terminalPlaceOf(activityIdOf(process), {
      startCwd: process.startCwd ?? process.source?.cwd, ended, sessionManagerId: process.sessionManagerId, hostKey
    });
  }
  const where = processWhere(process, chat);
  const env = envOf(process.sessionManagerId, hostKey);
  const placed = terminalPlaces.of(process.type === 'powershell' ? process.id : activityIdOf(process));
  return {
    cwd: where.cwd ?? null,
    project: placed?.project?.name ?? (where.repo?.state === 'repo' ? reviewPlaceName(where.repo, where.cwd) || null : null),
    branch: placed?.project?.branch ?? (where.repo?.state === 'repo' ? where.repo.branch ?? null : null),
    source: where.cwd ? (process.type === 'powershell' ? 'shell' : 'process') : null,
    startedIn: process.source?.cwd ?? null,
    remoteHost: null,
    home: env?.home,
    platform: env?.platform
  };
}

/**
 * The folder a terminal is in ON THE HOST ITS DAEMON RUNS ON, for what reads files through that daemon (the file
 * tree): none while it is on another host over ssh, where `processWhere` answers with the folder it left.
 */
export function daemonFolderOf(process: DesktopProcess): string | undefined {
  if (process.type === 'pty' && terminalPlaces.of(activityIdOf(process))?.dir?.source === 'remote') return undefined;
  return processWhere(process).cwd;
}

/** Where the process runs, and the repository there when it is in one. */
export function processWhere(process: DesktopProcess, chat?: AgentChatSlot): ProcessWhere {
  const hostKey = processConnectionKey(process);
  if (process.type === 'powershell') {
    const sm = process.sessionManagerId ? sessionManagerStore.getSessionManager(process.sessionManagerId) : undefined;
    return { cwd: sm?.cwd || process.source?.cwd, repo: sm?.repo };
  }
  if (process.type === 'agent') {
    // The daemon's own word on where the agent works (§6.3) when it has given one: nothing to guess or ask.
    const place = chatPlaces.get(chat?.session.sessionId);
    if (place) return { cwd: place.cwd, repo: placeRepoIdentity(place) ?? { state: 'none' } };
    const cwd = chat?.session.agentCwd ?? undefined;
    return { cwd, repo: cwd ? projectsStore().identityOf(hostKey, cwd) : undefined };
  }
  // A terminal is where its daemon last saw it (terminalPlaceOf's order), else where it was started.
  const id = activityIdOf(process);
  const dir = terminalPlaces.of(id)?.dir ?? (process.state === 'exited' ? terminalPlaces.lastOf(id) : undefined);
  const live = dir && dir.source !== 'remote' && dir.cwd ? dir.cwd : undefined;
  const started = process.startCwd ?? process.source?.cwd;
  if (live && live !== started) return { cwd: live, repo: projectsStore().identityOf(hostKey, live) };
  const cwd = started;
  return { cwd, repo: process.startRepo ?? (cwd ? projectsStore().identityOf(hostKey, cwd) : undefined) };
}

/** Its host's home folder and platform: from its own session manager, else any on its host; undefined until one says. */
function homeOf(process: DesktopProcess) {
  const own = process.sessionManagerId ? sessionManagerStore.getSessionManager(process.sessionManagerId) : undefined;
  return own?.env?.home ? own.env : sessionManagerStore.managersOn(processConnectionKey(process)).find((m) => m.env?.home)?.env;
}

/**
 * Where a process runs, as a header shows it: `processWhere`'s directory — for a terminal the one
 * its row records it started in (`startCwd`, kept by the daemon's layout), so it is known for a
 * terminal that ended or was lost with its daemon — with the host's home shown as `~` by that host's
 * own rules (`collapseHome`, as the block header does). The home comes from the process's session
 * manager, else from any manager on its host (a lost terminal's manager is usually gone); without
 * one nothing is collapsed. Null when no directory is known.
 */
export function processCwdDisplay(process: DesktopProcess, chat?: AgentChatSlot): { text: string; raw: string } | null {
  const raw = processWhere(process, chat).cwd;
  if (!raw) return null;
  const env = homeOf(process);
  return { text: collapseHome(raw, env?.home, isCaseInsensitivePlatform(env?.platform)) || raw, raw };
}

/**
 * The project a process is in, as a short name for its pane's title: the repository's project name
 * as the Projects list names it (`projectNameOf`), else the last folder of where it runs —
 * `reviewPlaceName`, the rule reviews are filed under. Null when nothing is known (a web page).
 */
export function processProjectName(process: DesktopProcess, chat?: AgentChatSlot): string | null {
  if (process.type === 'browser' || process.type === 'viewer' || process.type === 'panel') return null;
  const where = processWhere(process, chat);
  return reviewPlaceName(where.repo, where.cwd) || daemonProjectName(activityIdOf(process));
}

/**
 * The project the daemon names for where a terminal IS (`processActivity.placeOf`), or null.
 * The fallback for a terminal the page holds no directory for — one docked from an inline block
 * started before blocks recorded theirs, or an inline block itself, whose rail row has no process.
 *
 * Read from the place, never the activity record's `project`: that one was set by a listing only for a
 * process the page had not heard of, and kept across pushes — so after a reconnect or a live upgrade
 * handover (a listing for a known process) and after a `cd` out of a repository (a push with a folder),
 * it still named the project the terminal had left (terminal-project-transitions.test.ts).
 */
export function daemonProjectName(activityId: string | undefined | null): string | null {
  return activityId ? processActivity.placeOf(activityId)?.project?.name ?? null : null;
}

/**
 * The name a Desktops row shows for a process that is not a known agent: the name it has (and that
 * Rename edits) when someone chose it, else — a terminal named only after the command line that
 * started it (`cdsp -c`) — the project its pane title shows (`processProjectName`), else that name.
 * One derivation for the row and the pane header, so they cannot name a terminal differently.
 */
export function processRowName(process: DesktopProcess, chat?: AgentChatSlot): string | null {
  // The daemon's name, when it has given one: the rule every surface shows (docs/design/terminal-names.md).
  const named = daemonTerminalName(process);
  if (named) return named;
  if (process.type !== 'pty' || chosenName(process)) return null;
  return processProjectName(process, chat);
}

/**
 * A process's name where it is listed by name alone (the dock's compact icon): the Desktops row's
 * rule (`processRowName`) — a terminal named only by its launch line goes by its project — else its
 * title.
 */
export function processListName(process: DesktopProcess, chat?: AgentChatSlot): string {
  return processRowName(process, chat) ?? processTitle(process);
}

/** What an agent chat runs: its own word, else the label its process was given from it. */
function chatCommandOf(process: DesktopProcess, chat?: AgentChatSlot): string {
  return saidCommandOf(chat) ?? chatLabelText(process.name);
}

/** The command a chat was opened with, when the page holds the chat and it named one. */
function saidCommandOf(chat?: AgentChatSlot): string | null {
  const command = (chat?.session.init as Record<string, unknown> | null | undefined)?.command;
  return typeof command === 'string' && command ? command : null;
}

/**
 * The project a list says a process is in: the daemon's word for where it works, else the repository the page knows, else
 * the folder's name. The home folder is no project: a program there is known by what it is.
 */
function listProjectOf(process: DesktopProcess, chat?: AgentChatSlot): string | null {
  // The daemon names a folder that is no repository by its folder, the home folder included.
  const where = processWhere(process, chat);
  if (where.repo?.state !== 'repo') {
    if (processCwdDisplay(process, chat)?.text === '~') return null;
    // A shell's home comes a moment after its folder. Until then the folder may be the home one: named as a project it
    // would take the name back at once, and its row would change height under the pointer.
    if (process.type === 'powershell' && !homeOf(process)) return null;
  }
  const said = daemonProjectName(activityIdOf(process));
  if (said) return said;
  return processProjectName(process, chat);
}

/** What a process is about and the line that started it, in the words every list uses (`terminalLabel`). */
export function processLabel(process: DesktopProcess, chat?: AgentChatSlot): TerminalLabel {
  if (process.type === 'browser' || process.type === 'viewer' || process.type === 'panel')
    return { title: processTitle(process), project: null, detail: process.command || null };
  const project = listProjectOf(process, chat);
  if (process.type === 'agent') {
    const command = chatCommandOf(process, chat);
    const prompt = chat?.session.init?.initialPrompt?.trim().split('\n')[0];
    const program = programOf(command);
    // Unnamed by a prompt, it is its agent; a label that is no agent's command is the prompt it was named from.
    const title = prompt || (isKnownAgent(program) ? agentFace(program).label : command) || 'Agent chat';
    return { title, project: project === title ? null : project, detail: command !== title ? command : null };
  }
  if (process.type === 'powershell') return { title: processTitle(process), project, detail: null };
  const id = activityIdOf(process);
  const daemon = processActivity.get(id);
  const named = processActivity.nameOf(id);
  const chosen = named ? null : chosenName(process);
  return terminalLabel({
    name: named?.name ?? chosen ?? daemon?.title, nameSource: named?.nameSource ?? (chosen ? 'user' : daemon?.title && daemon.agent ? 'title' : null),
    commandLine: named?.commandLine ?? [process.command, ...(process.args ?? [])].join(' '),
    agent: daemon?.agent, project, fallback: process.name
  });
}

/** A title that is only the agent's own name. */
function isAgentLabel(title: string, agent: string | null | undefined): boolean {
  return !!agent && title === agentFace(agent).label;
}

/** How every list of running programs says a process: its project, then what it is about (process-line.ts). */
export function processLineOf(process: DesktopProcess, chat?: AgentChatSlot, opts: { besidePanels?: boolean } = {}): ProcessLine {
  // The console and the machine its next command runs on; the prompt at its foot says the folder and branch.
  if (isConsole(process)) return processLine({ title: CONSOLE_NAME }, consoleMachine(process)?.label);
  const label = processLabel(process, chat);
  // A command shown beside its panels goes by its program, as its tab and each panel's "from …" call it (dock-identity.ts).
  if (opts.besidePanels && process.type === 'pty' && !processActivity.get(activityIdOf(process))?.agent) return processLine({ title: label.title });
  // The daemon's word on where it works, branch included; the page's own reading only when it has given none.
  const said = processActivity.placeOf(activityIdOf(process))?.project;
  const repo = said ? undefined : processWhere(process, chat).repo;
  return { ...processLine({ ...label, branch: said ? said.branch : repo?.state === 'repo' ? repo.branch : null }), untitled: isAgentLabel(label.title, processActivity.get(activityIdOf(process))?.agent) };
}

/** `processLineOf` for a terminal in a shell's transcript, which is no process of the desktop's: by its daemon id. */
export function terminalLineOf(activityId: string, command: string): ProcessLine {
  const named = processActivity.nameOf(activityId);
  const at = processActivity.placeOf(activityId);
  const sm = sessionManagerStore.getSessionManager(processActivity.sessionManagerOf(activityId) ?? '');
  const home = !at?.project?.branch && !!at?.dir?.cwd && at.dir.cwd === sm?.env?.home;
  const place = home ? undefined : at?.project;
  const agent = processActivity.get(activityId)?.agent;
  const label = terminalLabel({
    name: named?.name, nameSource: named?.nameSource, commandLine: named?.commandLine, agent,
    project: place?.name, fallback: command
  });
  return { ...processLine({ ...label, branch: place?.branch }), untitled: isAgentLabel(label.title, agent) };
}

/** The folder a listed program works in, its host's home as `~`: what says where it is when no project does. */
export function rowFolder(activityId: string, process?: DesktopProcess): string | null {
  const own = process ? processCwdDisplay(process)?.text : null;
  if (own) return own;
  const view = terminalPlaceOf(activityId, { sessionManagerId: processActivity.sessionManagerOf(activityId) });
  if (view.cwd) return collapseHome(view.cwd, view.home, isCaseInsensitivePlatform(view.platform)) || view.cwd;
  const place = processActivity.placeOf(activityId);
  return place?.folder ?? place?.project?.name ?? null;
}

/** What it is doing and for how long, in the words every list uses; `state` is the one its ring shows. */
export function processStateLine(process: DesktopProcess, state: ActivityState, now: number): StateLine {
  const link = isConsole(process) && state === 'ready' ? consoleLinkWord(process) : null;
  if (link) return { word: link, tone: 'quiet' };
  const id = activityIdOf(process);
  const daemon = processActivity.get(id);
  const interrupted = interruptions.forOwner(process.id);
  return stateLine({
    state, now, why: daemon?.why, turnStartedAt: daemon?.turnStartedAt, since: processActivity.statusCell(id)?.since,
    interrupted: interrupted ? INTERRUPTION_LABEL[interrupted] ?? interrupted : null,
    suspended: process.state !== 'exited' && processSuspension.isSuspended(process.daemonProcessId),
    silent: process.type === 'pty' && !daemon?.agent && (daemon?.state ?? 'unknown') === 'unknown'
  });
}

/** Who runs in the process and what it is working on (`dockIdentity`, over the stores' facts). */
export function processIdentity(process: DesktopProcess, chat?: AgentChatSlot,
  opts: { besidePanels?: boolean } = {}): DockIdentity {
  if (isConsole(process)) return { console: true, agent: null, who: CONSOLE_NAME, mark: '', color: null, lead: consoleMachine(process)?.label ?? CONSOLE_NAME, leadKind: 'name', branch: null, task: null };
  const where = processWhere(process, chat);
  const daemon = processActivity.get(activityIdOf(process));
  // The daemon's name decides the lead as it does everywhere: a chosen name leads, an agent's session title (live or
  // remembered for its conversation) is its task.
  const named = process.type === 'pty' && process.daemonProcessId ? processActivity.nameOf(process.daemonProcessId) : undefined;
  return dockIdentity({
    type: process.type,
    agentKind: process.agentKind,
    chatCommand: process.type === 'agent' ? chatCommandOf(process, chat) : undefined,
    chatCommandIsLabel: !saidCommandOf(chat),
    daemonAgent: daemon?.agent,
    command: process.command,
    displayName: processTitle(process),
    repo: where.repo,
    cwd: where.cwd,
    title: named ? (named.nameSource === 'title' ? named.name : undefined) : daemon?.title,
    project: daemon?.project?.name,
    besidePanels: opts.besidePanels,
    // A terminal's own name only: a PowerShell tab's or a chat's name is its kind's default or its host.
    givenName: named
      ? (named.nameSource === 'user' ? named.name : undefined)
      : process.type === 'pty' ? chosenName(process) ?? undefined : undefined
  });
}

/**
 * The process's activity state: the one process-state rule (`processActivityState`, shared with its
 * pane) fed from the stores. `executing` is the caller's: whether a command is in flight on it.
 */
export function processRingState(process: DesktopProcess, f: { chat?: AgentChatSlot; executing: boolean }): ActivityState {
  return processActivityState({
    isAgent: process.type === 'agent',
    chat: f.chat ? chatActivityState(f.chat.session, activityClock.now) : null,
    exited: process.state === 'exited',
    interruption: interruptions.forOwner(process.id),
    daemon: processActivity.get(activityIdOf(process))?.state,
    suspended: process.state !== 'exited' && processSuspension.isSuspended(process.daemonProcessId),
    executing: f.executing
  });
}

/**
 * Whether a working ring turns (`StateRing`'s `flow`): true for a terminal the daemon says is working, for as long as its
 * turn is open — output recency does not stop it; silence past its threshold makes the state `stalled`, which has its
 * own look. Undefined where the daemon does not speak for the ring (a chat, a console command), which keeps the ring
 * turning too. How much the window may move at all is the motion tier's (motion.svelte.ts), never this.
 *
 * It used to follow the daemon's flow (activity-flow.svelte.ts: still 4 s after the last output), so an agent thinking
 * between outputs — most of a turn — read as stopped, and a window on AC with a quiet CPU looked dead.
 */
export function processRingFlow(process: DesktopProcess, state: ActivityState): boolean | undefined {
  if (state !== 'working') return undefined;
  return processActivity.get(activityIdOf(process))?.state === 'working' ? true : undefined;
}

/**
 * The daemon holds this terminal working only for the background work its agent's finished turn left running
 * (`process:activity {phase: 'background'}`). Every surface draws that the same way — the calm orb, a still ring — and
 * never as a live turn (the rail's `inBackgroundOf` is the same fact for a rail node).
 */
export function processInBackground(process: DesktopProcess): boolean {
  if (process.type !== 'pty' && process.type !== 'powershell') return false;
  return processActivity.get(activityIdOf(process))?.phase === 'background';
}

/** An interruption, in the words a card shows for it. */
export const INTERRUPTION_LABEL: Record<string, string> = {
  'daemon-restarted': 'session lost',
  'held-elsewhere': 'held elsewhere',
  unverified: "can't verify — may still be running"
};

/** The agent's latest words, or the screen's last line the daemon last described. */
function lastLineOf(process: DesktopProcess, chat?: AgentChatSlot): string | undefined {
  if (chat) return lastNonBlank((chat.session.lastResponse || '').split('\n'));
  // The screen is not read any more once the program has ended, so what is known is a line from before its end.
  if (process.state === 'exited') return undefined;
  const preview = processPreview.get(activityIdOf(process));
  return lastNonBlank(preview?.screen?.lines ?? preview?.lines);
}

/**
 * The details card's rows for a process (`dockHoverRows`, over the stores' facts). Only the caller
 * knows the state it shows (so the card and its ring agree) and the desktop the process is on.
 */
export function processHoverRows(
  process: DesktopProcess,
  f: { identity: DockIdentity; state: ActivityState; chat?: AgentChatSlot; desktopName?: string }
): HoverRow[] {
  const chat = f.chat;
  const id = activityIdOf(process);
  const daemon = processActivity.get(id);
  const where = processWhere(process, chat);
  const hostKey = processConnectionKey(process);
  const sm = process.sessionManagerId ? sessionManagerStore.getSessionManager(process.sessionManagerId) : undefined;
  const interrupted = interruptions.forOwner(process.id);
  const reviews = process.daemonProcessId
    ? pendingOf(surfaces.all).filter((r) => r.surface.ownerProcessId === process.daemonProcessId)
    : [];
  const line = processLineOf(process, chat);
  const rows = dockHoverRows({
    title: line.untitled ? undefined : line.about ?? undefined,
    identity: f.identity,
    model: chat?.session.stats?.model,
    commandLine: process.type === 'pty' ? [process.command, ...(process.args ?? [])].join(' ') : undefined,
    repo: where.repo,
    cwd: where.cwd,
    host: { kind: process.source?.kind ?? 'local', label: hostLabelOf(hostKey, sm?.hostLabel ?? process.source?.hostname ?? null) },
    state: f.state,
    stateSince: processActivity.statusCell?.(id)?.since,
    now: activityClock.now,
    waitingOn: daemon?.state === 'needs-input' ? askText(daemon.evidence) ?? undefined : chat?.session.pendingInputRequest?.question,
    status: daemon?.status ?? (chat?.session.status || undefined),
    lastLine: lastLineOf(process, chat),
    interruption: interrupted ? INTERRUPTION_LABEL[interrupted] ?? interrupted : undefined,
    suspended: process.state !== 'exited' && processSuspension.isSuspended(process.daemonProcessId),
    exited: process.state === 'exited',
    exitCode: process.exitCode,
    desktopName: f.desktopName,
    reviews: reviews.map((r) => ({ title: r.surface.title ?? '', since: r.since })),
    motion: ringMotionWords({ state: f.state, background: processInBackground(process), tier: motion.tier, reasons: motion.reasons })
  });
  // What the program's shell integration published (OSC 1337 SetUserVar, kept by the daemon):
  // plain text, bounded, never a link or an action.
  const vars = formatUserVars(daemon?.userVars, 8);
  if (vars.length) rows.push({ key: 'vars', label: 'Set by it', value: vars[0], items: vars.slice(1) });
  return rows;
}
