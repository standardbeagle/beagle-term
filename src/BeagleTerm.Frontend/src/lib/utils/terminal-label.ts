/**
 * What a terminal is called where it is listed: its task or agent, and its project beside it, never the line that
 * started it. The daemon's name leads when it says something (`TerminalNaming`: the user's name, the agent's session
 * title); a name the daemon made of the agent and the project is split again, since a list shows the project in a place
 * of its own; a command is the program and its words up to the first option. The whole line is `detail`, for a tooltip.
 */
import { agentFace, isKnownAgent, programOf, splitCommand } from './dock-identity';

export interface TerminalLabelFacts {
  /** The daemon's resolved name and where it came from (`processActivity.nameOf`). */
  name?: string | null;
  nameSource?: string | null;
  commandLine?: string | null;
  /** The agent the daemon found running in it. */
  agent?: string | null;
  project?: string | null;
  /** What the window recorded when the daemon has said nothing yet: a name, or a command line. */
  fallback?: string | null;
}

export interface TerminalLabel {
  title: string;
  project: string | null;
  /** The whole command line, when the title is not it. */
  detail: string | null;
}

const MAX_COMMAND = 40;

/** `cargo build --release` → `cargo build`; `/usr/bin/claude --resume x` → `claude`. */
export function shortCommand(line: string): string {
  const { program, rest } = splitCommand(line);
  if (!program) return line.trim();
  const words = [program];
  // An option may take the next word, so nothing after the first one is sure to be the command's own.
  for (const w of rest.split(/\s+/)) {
    if (!w || /^[-'"&|;<>]/.test(w)) break;
    words.push(w);
  }
  const short = words.join(' ');
  return short.length <= MAX_COMMAND ? short : `${short.slice(0, MAX_COMMAND - 1).trimEnd()}…`;
}

export function terminalLabel(f: TerminalLabelFacts): TerminalLabel {
  const project = f.project?.trim() || null;
  // `/x` is how the console was asked for a terminal, not what runs in it.
  const line = (f.commandLine ?? f.fallback ?? '').trim().replace(/^\/x\s+/, '');
  const named = f.name?.trim() || null;
  const program = programOf(line);
  const agent = f.agent?.trim().toLowerCase() || (isKnownAgent(program) ? program : null);
  const title = named && (f.nameSource === 'user' || f.nameSource === 'title' || f.nameSource === 'shell') ? named
    : agent ? agentFace(agent).label
      : shortCommand(line || named || '') || 'terminal';
  return { title, project: project === title ? null : project, detail: line && line !== title ? line : null };
}
