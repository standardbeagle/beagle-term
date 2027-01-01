/**
 * Who a dock card is, at a glance: a mark and a colour for WHAT runs (which agent, or which program),
 * and a lead label for what it is working ON (the project, else the task its title names, else the
 * folder). Pure — the card passes facts and draws the answer.
 *
 * Which agent a terminal runs is the daemon's decision (`process.activity {agent}`, from
 * AgentProcessDetector), and an agent chat says its own provider (`agentKind`). This module does
 * not decide that anything is an agent: it only gives a word the daemon sent a face. A name it has
 * no face for still gets one (its own monogram, a colour hashed from the name), so a new agent the
 * daemon learns to see needs no change here.
 *
 * The lead is the project, not the agent, because the mark already says the agent: two Claude
 * cards on different repositories must differ in the first word you read, and they would not if
 * both led with "claude".
 */
import type { AgentProcessKind, ProcessType } from '$lib/types/desktop';
import type { RepoIdentity } from '$lib/types/terminal';
import { monogram } from './monogram';
import { projectNameOf } from './rail-projects';

/** How an agent looks: the name a person calls it, a short mark, and its colour. */
export interface AgentFace {
  label: string;
  mark: string;
  color: string;
}

/**
 * Faces for the agent names the daemon reports. Colours are each vendor's own hue where it has
 * one, readable as a 22% wash and a 3px stripe in both themes; letters are drawn in the theme's
 * text colour, never in the hue, and a chat derives its text and button colours from the hue
 * (`agent-accent.ts`), so contrast never depends on it.
 *
 * Checked against the vendors on 2026-12-26: Claude's orange (Anthropic's brand-guidelines skill), the
 * periwinkle of OpenAI's Codex CLI picture (its brand page names no Codex colour; #10a37f was ChatGPT's), GitHub's
 * "Purple 4", the blue of Antigravity's symbol, and OpenCode's grey (its brand uses one grey scale).
 */
const FACES: Record<string, AgentFace> = {
  claude: { label: 'Claude Code', mark: 'Cl', color: '#d97757' },
  codex: { label: 'Codex', mark: 'Cx', color: '#6867af' },
  copilot: { label: 'Copilot', mark: 'Co', color: '#8534f3' },
  gemini: { label: 'Gemini CLI', mark: 'Ge', color: '#4285f4' },
  opencode: { label: 'opencode', mark: 'Oc', color: '#8f8f8f' },
  agy: { label: 'Antigravity', mark: 'Ag', color: '#3186ff' },
  aider: { label: 'Aider', mark: 'Ai', color: '#14b8a6' },
  amp: { label: 'Amp', mark: 'Am', color: '#e5484d' },
  goose: { label: 'Goose', mark: 'Go', color: '#7c8a9e' },
  kimi: { label: 'Kimi', mark: 'Ki', color: '#6366f1' },
  crush: { label: 'Crush', mark: 'Cr', color: '#e54d9a' },
  'cursor-agent': { label: 'Cursor Agent', mark: 'Cu', color: '#8a8f98' },
  qwen: { label: 'Qwen Code', mark: 'Qw', color: '#7c3aed' },
  droid: { label: 'Factory Droid', mark: 'Dr', color: '#ef6f2e' },
  pi: { label: 'Pi', mark: 'Pi', color: '#0f9d8a' },
  atomic: { label: 'Atomic', mark: 'At', color: '#d4508b' },
  'kiro-cli': { label: 'Kiro', mark: 'Kr', color: '#9046ff' },
  acp: { label: 'ACP agent', mark: 'Ac', color: '#0ea5e9' }
};

/** Every agent with a face of its own. */
export const KNOWN_AGENTS: readonly string[] = Object.keys(FACES);

/** The chat providers an `agent` process presents, as the agent names the faces are keyed by. */
const CHAT_AGENT: Record<AgentProcessKind, string> = { claude: 'claude', copilot: 'copilot', acp: 'acp' };

/** Names an ACP chat's agent goes by that are not its face's: the daemon's id, or its adapter's program. */
const ACP_NAME: Record<string, string> = { 'codex-acp': 'codex', cursor: 'cursor-agent' };

/** The agent an ACP command (or the daemon's id for one) starts, by the name its face has; an unknown one is its own program. */
export function acpAgent(command: string | undefined): string {
  const program = programOf(command);
  return (Object.hasOwn(ACP_NAME, program) ? ACP_NAME[program] : program) || 'acp';
}

/** Which agent a chat runs: an ACP chat is the agent its command starts, when that is one we know by name. */
function chatAgent(kind: AgentProcessKind | undefined, command: string | undefined, isLabel?: boolean): string {
  if (kind && kind !== 'acp') return CHAT_AGENT[kind];
  const agent = acpAgent(command);
  return isLabel && !isKnownAgent(agent) ? 'acp' : agent;
}

/** A chat's label without its place among its kind's chats (`2 · agy --yolo` → `agy --yolo`, desktop-overlay agentChatLabel). */
export function chatLabelText(name: string): string {
  return name.replace(/^\d+ · /, '');
}

function hashHue(name: string): number {
  let h = 0;
  for (const ch of name) h = (h * 31 + ch.codePointAt(0)!) >>> 0;
  return h % 360;
}

/** Names that unrelated programs have as well: only the daemon, which sees the process, says that the agent runs. */
const SHARED_NAMES = new Set(['pi', 'atomic']);

/** Whether a program is an agent this table has a face for: its name then says who runs, before the daemon has. */
export function isKnownAgent(name: string): boolean {
  const key = name.trim().toLowerCase();
  return Object.hasOwn(FACES, key) && !SHARED_NAMES.has(key);
}

/** The face for an agent name: a known one, else one made from the name itself. */
export function agentFace(agent: string): AgentFace {
  const key = agent.trim().toLowerCase();
  const known = FACES[key];
  if (known) return known;
  const m = monogram(key);
  return {
    label: agent,
    mark: m.length > 1 ? m[0] + m.slice(1).toLowerCase() : m,
    color: `hsl(${hashHue(key)} 55% 50%)`
  };
}

/** The program a command line runs, without directory or extension (`C:\x\Codex.exe -y` → `codex`). */
export function programOf(command: string | undefined): string {
  return splitCommand(command).program;
}

/** The program a command line starts (as {@link programOf}) and what follows it on the line. */
export function splitCommand(command: string | undefined): { program: string; rest: string } {
  const trimmed = (command ?? '').trim();
  if (!trimmed) return { program: '', rest: '' };
  let first: string;
  let end: number;
  if ((trimmed[0] === '"' || trimmed[0] === "'") && trimmed.indexOf(trimmed[0], 1) > 0) {
    end = trimmed.indexOf(trimmed[0], 1) + 1;
    first = trimmed.slice(1, end - 1);
  } else {
    first = trimmed.split(/\s+/)[0];
    // An unquoted path may hold spaces (`C:\\Program Files\\…\\x.exe`, `/mnt/c/Program Files/…`), so it runs to its
    // extension, unless an option or another path starts first. A bare word is the program: `bash ./deploy.sh` runs bash.
    if (/[\\/]/.test(first)) {
      first = /^\S+?(?:\s(?![-./"'])\S*?)*?\.(?:exe|cmd|bat|com|ps1|sh)(?=\s|$)/i.exec(trimmed)?.[0] ?? first;
    }
    end = first.length;
  }
  return { program: programName(first), rest: trimmed.slice(end).trim() };
}

function programName(first: string): string {
  const base = first.replace(/\\/g, '/').replace(/\/+$/, '').split('/').pop() ?? '';
  return base.replace(/\.(?:exe|cmd|bat|com|ps1|sh)$/i, '').toLowerCase();
}

function basename(path: string): string {
  const parts = path.replace(/[\\/]+$/, '').split(/[\\/]/);
  return parts[parts.length - 1] || path;
}

/**
 * A window title worth showing: decoration a program spins in front of it (Claude Code's `✳`,
 * braille spinners) removed, and none at all when it only repeats the program or is a path — a
 * console's default title is the executable's path, which says nothing the mark does not.
 */
export function cleanTitle(title: string | undefined, program: string): string | null {
  if (!title) return null;
  // Windows prefixes an elevated console's title with "Administrator: " — the host's word, not the program's.
  const t = title.replace(/^[^\p{L}\p{N}]+/u, '').replace(/^Administrator:\s*/i, '').trim();
  if (!t) return null;
  if (/^[a-z]:[\\/]/i.test(t) || t.startsWith('/') || t.startsWith('~/')) return null;
  const lower = t.toLowerCase();
  if (program && (lower === program || programOf(lower) === program)) return null;
  return t;
}

export interface DockIdentityInput {
  type: ProcessType;
  /** Agent process only: the chat provider it presents. */
  agentKind?: AgentProcessKind;
  /** Agent process only: the command its chat runs (`agy --yolo`), which says which agent an ACP chat is. */
  chatCommand?: string;
  /** `chatCommand` is only the process's label, which may be a prompt: it names an agent when it is one we know. */
  chatCommandIsLabel?: boolean;
  /** The agent the daemon found running in this terminal (`process.activity {agent}`). */
  daemonAgent?: string;
  command: string;
  /** The process's display name (`processTitle`), the last resort for the lead. */
  displayName: string;
  /** The repository it runs in, when known. */
  repo?: RepoIdentity;
  /** Where it runs. */
  cwd?: string;
  /** The window title the program set (OSC 0/2). */
  title?: string;
  /**
   * The project the daemon names for where the process was started, for a process the page has no
   * repository for (`process.listActivity`'s `project`).
   */
  project?: string;
  /**
   * A name the user gave the process (Rename, or a pane title set on purpose), as opposed to the one
   * it was spawned under; see `givenName`. It leads over everything the program or its folder says.
   */
  givenName?: string;
  /** A panel of this command is a tile of its own somewhere (pane-tabs). */
  besidePanels?: boolean;
}

/** Names a terminal gets when nobody named it: what the page falls back to when spawning one. */
const FALLBACK_NAMES = new Set(['', 'shell', 'terminal']);

/**
 * The process's name when someone CHOSE it, else null: a name that is only the program it runs
 * (`claude`, `claude --resume …`, `/usr/bin/claude`) or a spawn fallback is the default, not a choice.
 * A choice is the strongest label there is — the user's word outranks the program's title, the
 * project and the folder — while a default must never displace a richer label once one is known.
 */
export function givenName(name: string | undefined, command: string | undefined): string | null {
  const n = (name ?? '').trim();
  if (FALLBACK_NAMES.has(n.toLowerCase())) return null;
  const program = programOf(command);
  if (n === (command ?? '').trim() || (program && programOf(n) === program)) return null;
  return n;
}

/** The facts `chosenName` reads: a process's name, where it came from, and what it runs. */
export interface NamedFacts {
  name?: string;
  nameSource?: 'user' | 'auto';
  command?: string;
}

/**
 * A line typed to launch something (`cdsp -c`, `claude --dangerously-skip-permissions`): a word
 * followed by at least one flag. Nobody names a terminal that way, so for a row older than the
 * recorded name source this is what tells a launch line from a choice.
 */
function isLaunchLine(name: string): boolean {
  const words = name.trim().split(/\s+/);
  return words.length > 1 && words.slice(1).some((w) => /^--?[A-Za-z0-9]/.test(w));
}

/**
 * The process's name when someone CHOSE it, else null — read from where the name came from
 * (`nameSource`), never from comparing it with the command: a terminal started by an alias
 * (`cdsp -c`, which runs claude) has a row command (`claude`) that differs from the line that was
 * typed, and the comparison took that line for a choice, so it led the rail and the dock over the
 * project. A row written before the source was recorded is a launch line when it is shaped like
 * one, else the old comparison (`givenName`) decides.
 */
export function chosenName(p: NamedFacts): string | null {
  const n = (p.name ?? '').trim();
  if (p.nameSource === 'user') return FALLBACK_NAMES.has(n.toLowerCase()) ? null : n;
  if (p.nameSource === 'auto') return null;
  return isLaunchLine(n) ? null : givenName(p.name, p.command);
}

export type DockLeadKind = 'project' | 'task' | 'folder' | 'name';

export interface DockIdentity {
  /** The desktop's console: it wears its own icon (ConsoleIcon), not letters. */
  console?: boolean;
  /** The agent's key (`claude`, `codex`, …) or null for a program that is not one. */
  agent: string | null;
  /** Who runs: the agent's name, else the program. */
  who: string;
  /** Two letters (or one) for the mark tile. */
  mark: string;
  /** The agent's colour, or null for a plain program (drawn neutral). */
  color: string | null;
  /** The first thing to read: what it is working on. */
  lead: string;
  leadKind: DockLeadKind;
  /** The checked-out branch, when the lead is a project. */
  branch: string | null;
  /** The program's own title when it adds to the lead (a project's task). */
  task: string | null;
}

export function dockIdentity(input: DockIdentityInput): DockIdentity {
  // A browser panel: a page, not a program. Its lead is the page's title (the process name follows
  // it), and its address is drawn under it by the card itself.
  if (input.type === 'browser') {
    return {
      agent: null, who: 'Browser', mark: 'Wb', color: null,
      lead: input.displayName || input.command || 'Browser', leadKind: 'name', branch: null, task: null
    };
  }
  // A file viewer panel: its lead is the file's name (the process name), its path under it.
  if (input.type === 'viewer') {
    return {
      agent: null, who: 'Viewer', mark: 'Vw', color: null,
      lead: input.displayName || input.command || 'Viewer', leadKind: 'name', branch: null, task: null
    };
  }
  // A panel peeled out of its pane's tabs (model pane-tabs): its lead is the panel's title; its command is a tab key.
  if (input.type === 'panel') {
    return {
      agent: null, who: 'Panel', mark: 'Pn', color: null,
      lead: input.displayName || 'Panel', leadKind: 'name', branch: null, task: null
    };
  }
  const program = input.type === 'powershell' ? 'powershell' : programOf(input.command);
  const agent = input.type === 'agent'
    ? chatAgent(input.agentKind, input.chatCommand, input.chatCommandIsLabel)
    : input.daemonAgent ? input.daemonAgent.trim().toLowerCase() : null;

  let who: string;
  let mark: string;
  let color: string | null;
  if (agent) {
    const face = agentFace(agent);
    who = face.label;
    mark = face.mark;
    color = face.color;
  } else {
    who = input.type === 'powershell' ? 'PowerShell' : program || input.displayName;
    const m = monogram(program || input.displayName || '?');
    mark = input.type === 'powershell' ? 'PS' : m.length > 1 ? m[0] + m.slice(1).toLowerCase() : m;
    color = null;
  }

  const title = cleanTitle(input.title, program);
  const repo = input.repo?.state === 'repo' ? input.repo : undefined;
  const project = repo ? projectNameOf(repo) : input.project?.trim() ?? '';
  // A tile named after the agent it runs ("claude" on a shell the user typed claude into) names nothing the mark
  // does not: not a choice either.
  // A command shown beside its panels goes by its program, as its tab and each panel's "from …" call it.
  const given = input.givenName?.trim() || (input.besidePanels && !agent ? program : undefined);
  if (given && !(agent && programOf(given) === agent)) {
    return {
      agent, who, mark, color,
      lead: given,
      leadKind: 'name',
      branch: repo && project ? repo.branch ?? (repo.detached ? 'detached' : null) : null,
      task: title
    };
  }
  if (project) {
    return {
      agent, who, mark, color,
      lead: project,
      leadKind: 'project',
      branch: repo ? repo.branch ?? (repo.detached ? 'detached' : null) : null,
      task: title
    };
  }
  if (title) return { agent, who, mark, color, lead: title, leadKind: 'task', branch: null, task: null };
  if (input.cwd) return { agent, who, mark, color, lead: basename(input.cwd), leadKind: 'folder', branch: null, task: null };
  return { agent, who, mark, color, lead: input.displayName || who, leadKind: 'name', branch: null, task: null };
}
