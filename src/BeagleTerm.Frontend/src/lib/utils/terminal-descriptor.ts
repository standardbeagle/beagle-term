/**
 * One terminal, described once, for every card and row that shows it (docs/design/terminal-names.md, Decision 4):
 * the desktop Inbox, the phone's cards, the dock and the Desktops rail all build from {@link terminalDescriptor} and
 * differ only in layout — {@link inboxCardModel} shows all of it, {@link phoneCardModel} a compact subset.
 *
 * Every fact is the daemon's (the `process.activity` push and `process.listActivity`): the NAME it resolved
 * (`TerminalNaming` — the user's name, the agent's session title, `Claude Code · beagle-term`, a short command, the
 * shell), the agent it detected, the project or folder it was started in, when its current turn began, the
 * background work it holds, and its own words (status line, program status, the screen line behind the state). This
 * module orders them and words them; it decides none of them. The one exception is {@link fallbackName}, for a
 * daemon too old to send a name — the same precedence, so an upgrade changes nothing a user can see.
 */
import { askText } from './ask-text';
import { agentFace, programOf } from './dock-identity';
import { cardAgent, type CardAgent } from './card-identity';
import { terminalLabel } from './terminal-label';

/** Where a name came from (`TerminalNaming.Source*`). */
export type NameSource = 'user' | 'title' | 'agent' | 'command' | 'shell';

/** The background work an agent holds (`process.activity {background}`). */
export interface DescriptorBackground {
  agents?: number;
  shells?: number;
  monitors?: number;
  other?: number;
  subagents?: ReadonlyArray<{ kind?: string; doing?: string; waitingOn?: string }>;
}

/** What a surface knows about one terminal: the daemon's record plus the host label and state it already worked out. */
export interface TerminalRecord {
  /** The daemon's name for it, and where that came from; absent from a daemon too old to resolve one. */
  name?: string | null;
  nameSource?: string | null;
  /** The raw command line (`commandLine`), else the command it was spawned with. */
  commandLine?: string | null;
  /** The agent CLI the daemon found running in it (`claude`, `agy`, …), null for a plain program. */
  agent?: string | null;
  /** The window title its program set (OSC 0/2). Only read by {@link fallbackName}. */
  title?: string | null;
  project?: { name?: string | null; branch?: string | null } | null;
  folder?: string | null;
  /** The host, already named by THE host rule (`hostLabelOf`), and its tooltip (`hostTitleOf`). */
  host: string;
  hostTitle?: string | null;
  /** The state as the surface shows it (the shared vocabulary's word: `Working`, `Waiting for you`, …). */
  stateLabel: string;
  /** Epoch ms the state began, when known. */
  stateSince?: number | null;
  /** Epoch ms its current turn began (`turnStartedAt`): the start of "time on task". */
  turnStartedAt?: number | null;
  /** Working only on background work it started (its turn is over). */
  inBackground?: boolean;
  /** The agent's own words: its status line (OSC), its program-status line, the screen line behind its state. */
  status?: string | null;
  programStatus?: string | null;
  evidence?: string | null;
  background?: DescriptorBackground | null;
}

export interface TerminalDescriptor {
  /** The headline: what the terminal is called on every surface. */
  name: string;
  nameSource: NameSource;
  /** Where it works: the project (with its branch) or the folder; null when neither is known. */
  project: string | null;
  branch: string | null;
  /** Who runs in it: the agent's face, or the program, or Shell. */
  agent: CardAgent;
  /** The context line: `beagle-term · Claude Code` (place · who). */
  context: string;
  host: string;
  hostTitle: string;
  stateLabel: string;
  /** How long it has been in its state (ms), when known. */
  stateFor: number | null;
  /** How long it has been on its current task (ms): since its turn began, never since the process started. */
  timeOnTask: number | null;
  /** The work it holds in the background: `6 shells, 1 monitor`, `2 subagents`. */
  work: string | null;
  /** What it is doing right now, in its own words when it has any. */
  activity: string | null;
  /** The raw command line — detail only, null when the name already is the command. */
  command: string | null;
}

const SOURCES = new Set<NameSource>(['user', 'title', 'agent', 'command', 'shell']);

const PRODUCT_TITLES = new Set([
  'claude', 'claude code', 'antigravity', 'agy', 'codex', 'openai codex', 'copilot', 'github copilot', 'gemini', 'gemini cli',
  'opencode', 'aider', 'amp', 'goose', 'kimi', 'crush', 'cursor agent', 'cursor-agent', 'qwen', 'qwen code', 'droid', 'factory',
  'factory droid', 'pi', 'atomic', 'kiro', 'kiro cli', 'kiro-cli', 'new session', 'new conversation'
]);

const SHELLS: Record<string, string> = {
  bash: 'bash', sh: 'sh', zsh: 'zsh', fish: 'fish', dash: 'dash', ksh: 'ksh', tcsh: 'tcsh', csh: 'csh', nu: 'nu',
  elvish: 'elvish', xonsh: 'xonsh', pwsh: 'PowerShell', powershell: 'PowerShell', cmd: 'Command Prompt', login: 'shell'
};

/**
 * How a card names what runs in it: the card rule's own (`cardAgent`, from #230's `card-identity.ts`), whose agent
 * words are the dock's table — the single source of an agent's display name.
 */
export function descriptorAgent(agent: string | null | undefined, commandLine?: string | null): CardAgent {
  return cardAgent(agent, commandLine);
}

/** An agent's display name: the dock's word for it (`agentFace`), the same one its card mark carries. */
function agentName(agent: string): string {
  return agentFace(agent).label;
}

/** A title worth a name (`TerminalNaming.CleanTitle`): no spinner, no `Administrator:`, not a path or the product's own name. */
function cleanAgentTitle(title: string | null | undefined, program: string, agent: string): string | null {
  if (!title) return null;
  let t = title.trim().replace(/^[^\p{L}\p{N}/~\\]+/u, '').trim().replace(/^Administrator:\s*/i, '').trim();
  if (!t) return null;
  if (t.startsWith('/') || t.startsWith('~') || /^[a-z]:[\\/]/i.test(t)) return null;
  const lower = t.toLowerCase();
  if (PRODUCT_TITLES.has(lower) || lower === program || programOf(lower) === program) return null;
  if (lower === agent || lower === agentName(agent).toLowerCase()) return null;
  if (t.length > 80) t = t.slice(0, 79) + '…';
  return t;
}

/**
 * The name a daemon too old to send one would have given (`TerminalNaming.Resolve`, same order): the user's name,
 * the agent's title, `<agent> · <project>`, a short command, the shell.
 */
export function fallbackName(r: Pick<TerminalRecord, 'commandLine' | 'agent' | 'title' | 'project' | 'folder'> & { given?: string | null }): { name: string; source: NameSource } {
  const given = r.given?.trim();
  if (given) return { name: given, source: 'user' };
  const line = (r.commandLine ?? '').trim();
  const program = programOf(line);
  const agent = r.agent?.trim().toLowerCase();
  if (agent) {
    const title = cleanAgentTitle(r.title, program, agent);
    if (title) return { name: title, source: 'title' };
    const where = r.project?.name?.trim() || r.folder?.trim();
    const who = agentName(agent);
    return { name: where ? `${who} · ${where}` : who, source: 'agent' };
  }
  if (!program) return { name: 'shell', source: 'shell' };
  const args = line.split(/\s+/).slice(1);
  if (program in SHELLS && args.every((a) => a.startsWith('-') && a.length <= 16)) return { name: SHELLS[program], source: 'shell' };
  const short = [program, ...args].join(' ');
  return { name: short.length <= 48 ? short : short.slice(0, 47).trimEnd() + '…', source: 'command' };
}

/** "2 subagents, 6 shells, 1 monitor": the work it holds behind its turn; null when none. */
export function workPhrase(b: DescriptorBackground | null | undefined): string | null {
  if (!b) return null;
  const parts: string[] = [];
  const say = (count: number, one: string) => { if (count > 0) parts.push(`${count} ${one}${count === 1 ? '' : 's'}`); };
  say((b.agents ?? 0) > 0 ? b.agents! : b.subagents?.length ?? 0, 'subagent');
  say(b.shells ?? 0, 'shell');
  say(b.monitors ?? 0, 'monitor');
  say(b.other ?? 0, parts.length ? 'other task' : 'background task');
  return parts.length ? parts.join(', ') : null;
}

/** A line of the agent's own that says something: trimmed, one line, bounded. */
function said(s: string | null | undefined): string | null {
  const t = s?.replace(/\s+/g, ' ').trim();
  if (!t) return null;
  return t.length > 120 ? t.slice(0, 119) + '…' : t;
}

export function terminalDescriptor(r: TerminalRecord, now: number): TerminalDescriptor {
  const daemonName = r.name?.trim();
  const source = r.nameSource && SOURCES.has(r.nameSource as NameSource) ? (r.nameSource as NameSource) : null;
  const named = daemonName && source ? { name: daemonName, source } : fallbackName(r);
  const command = (r.commandLine ?? '').trim();
  // A name that is only its command line is the program and its first words (terminalLabel, the lists' own rule): the
  // whole of it is `command`, for the tooltip. Cut in the middle, it was the options that stayed on a card.
  const name = named.source === 'command'
    ? terminalLabel({ name: named.name, nameSource: named.source, commandLine: command || named.name, agent: r.agent }).title
    : named.name;
  const project = r.project?.name?.trim() || r.folder?.trim() || null;
  const branch = r.project?.name?.trim() ? r.project?.branch?.trim() || null : null;
  const agent = descriptorAgent(r.agent, r.commandLine);
  const place = project ? (branch ? `${project} (${branch})` : project) : null;
  // The context says what the name does not: a name that already is "Claude Code · beagle-term" leaves only the place's branch.
  const context = [place, agent.label].filter(Boolean).join(' · ');
  const stateSince = r.stateSince ?? null;
  const turn = r.turnStartedAt ?? null;
  return {
    name,
    nameSource: named.source,
    project,
    branch,
    agent,
    context,
    host: r.host,
    hostTitle: r.hostTitle?.trim() || r.host,
    stateLabel: r.stateLabel,
    stateFor: stateSince !== null ? Math.max(0, now - stateSince) : null,
    timeOnTask: turn !== null ? Math.max(0, now - turn) : null,
    work: workPhrase(r.background),
    activity: said(r.status) ?? said(r.programStatus) ?? said(askText(r.evidence)) ?? null,
    command: command && command !== name ? command : null
  };
}

/** `42s`, `7m`, `1h 05m`, `2d`: a duration as a card prints it. */
export function shortDuration(ms: number): string {
  const s = Math.floor(ms / 1000);
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m}m`;
  const h = Math.floor(m / 60);
  if (h < 24) return `${h}h ${String(m % 60).padStart(2, '0')}m`;
  return `${Math.floor(h / 24)}d`;
}

/** What the desktop Inbox's card shows: every field of the descriptor, each on its line. */
export interface InboxCardModel {
  headline: string;
  /** `beagle-term · Claude Code`. */
  context: string;
  /** The current activity: the agent's own words, else the state with how long it has been in it. */
  activity: string;
  /** The agent's own words alone (status line, status record, the screen line that justified the state), if any. */
  said: string | null;
  /** `on task 12m` — since the turn began. */
  onTask: string | null;
  /** `6 shells, 1 monitor`. */
  work: string | null;
  /** The host's alias, or null when the card should not name it (every card on one host, or the window's own). */
  host: string | null;
  hostTitle: string;
  /** Detail for the tooltip: the command line. */
  detail: string | null;
}

export function inboxCardModel(d: TerminalDescriptor): InboxCardModel {
  const inState = d.stateFor !== null ? `${d.stateLabel.toLowerCase()} ${shortDuration(d.stateFor)}` : d.stateLabel.toLowerCase();
  return {
    headline: d.name,
    context: d.context,
    activity: d.activity ?? inState,
    said: d.activity,
    onTask: d.timeOnTask !== null ? `on task ${shortDuration(d.timeOnTask)}` : null,
    work: d.work,
    host: d.host,
    hostTitle: d.hostTitle,
    detail: d.command
  };
}

/** What a phone card shows: the same headline, context and host, compact. */
export interface PhoneCardModel {
  headline: string;
  context: string;
  host: string;
  /** One line under the state: what it is doing, else on-task time, else the work it holds. */
  line: string | null;
}

export function phoneCardModel(d: TerminalDescriptor): PhoneCardModel {
  return {
    headline: d.name,
    context: d.context,
    host: d.host,
    line: d.activity ?? (d.timeOnTask !== null ? `on task ${shortDuration(d.timeOnTask)}` : null) ?? d.work
  };
}
