/**
 * The `/` sheet's list (DESIGN.md "Key bar › Commands"): the slash commands the agent in a terminal offers, as its
 * host's daemon read them (`screen:commands` → `agentcmd.list`): the agent's common built-ins first, in their table's
 * order, then the commands and skills its files define on that host. Pure: the sheet filters and shows it.
 */

import { unsent } from './unsent';

export type CommandSource = 'builtin' | 'user' | 'project' | 'plugin';

export interface AgentCommand {
  /** The name without the slash: `compact`, `frontend:component`, `tools:sync`. */
  name: string;
  description: string | null;
  source: CommandSource;
}

export interface CommandList {
  /** The agent the daemon found in the terminal; null when none (then there is nothing to list). */
  agent: string | null;
  commands: AgentCommand[];
  /** A bound was reached on the host: not every file was read. */
  truncated: boolean;
}

const SOURCES = new Set<CommandSource>(['builtin', 'user', 'project', 'plugin']);
const NAME = /^[A-Za-z0-9._:-]{1,200}$/;

function commandsOf(v: unknown, fallback: CommandSource): AgentCommand[] {
  if (!Array.isArray(v)) return [];
  const out: AgentCommand[] = [];
  for (const c of v) {
    if (!c || typeof c !== 'object') continue;
    const r = c as Record<string, unknown>;
    if (typeof r.name !== 'string' || !NAME.test(r.name)) continue;
    out.push({
      name: r.name,
      description: typeof r.description === 'string' && r.description.trim() ? r.description.trim() : null,
      source: typeof r.source === 'string' && SOURCES.has(r.source as CommandSource) ? (r.source as CommandSource) : fallback
    });
  }
  return out;
}

/** The reply of `screen:commands`, as one list: common first, then the rest, each name once. */
export function commandList(reply: unknown): CommandList {
  const r = reply && typeof reply === 'object' ? (reply as Record<string, unknown>) : {};
  const seen = new Set<string>();
  const commands: AgentCommand[] = [];
  for (const c of [...commandsOf(r.common, 'builtin'), ...commandsOf(r.available, 'user')]) {
    const key = c.name.toLowerCase();
    if (seen.has(key)) continue;
    seen.add(key);
    commands.push(c);
  }
  return { agent: typeof r.agent === 'string' && r.agent ? r.agent : null, commands, truncated: r.truncated === true };
}

/**
 * The commands matching `query` (a leading `/` ignored, case ignored): names that start with it first, then names
 * that contain it, then descriptions that contain it — each group in the list's own order, so the common ones still
 * lead. An empty query is the whole list.
 */
export function filterCommands(list: readonly AgentCommand[], query: string): AgentCommand[] {
  const q = query.trim().replace(/^\//, '').toLowerCase();
  if (!q) return [...list];
  const starts: AgentCommand[] = [];
  const inName: AgentCommand[] = [];
  const inDescription: AgentCommand[] = [];
  for (const c of list) {
    const name = c.name.toLowerCase();
    // A namespaced name also "starts" at each segment: `ship` finds `tools:ship-it`.
    if (name.startsWith(q) || name.split(':').some((s) => s.startsWith(q))) starts.push(c);
    else if (name.includes(q)) inName.push(c);
    else if (c.description?.toLowerCase().includes(q)) inDescription.push(c);
  }
  return [...starts, ...inName, ...inDescription];
}

/** A picked command as it stands in the compose box: the command and a space, ready for arguments. */
export function commandText(c: Pick<AgentCommand, 'name'>): string {
  return `/${c.name} `;
}

/** `draft` without the command it starts with. Only one of `known` is a command: a path (`/etc/hosts`) is text. */
function withoutCommand(draft: string, known: readonly AgentCommand[]): string {
  const text = draft.trimStart();
  const first = /^\/(\S+)\s*/.exec(text);
  return first && known.some((c) => c.name === first[1]) ? text.slice(first[0].length) : text;
}

/** A command picked while a line of the box was still on its way: the words of that line now stand behind it. */
export interface PickedOver {
  /** What the pick put in front (`commandText`). */
  command: string;
  /** The words of the line on its way, as they stand behind the command. */
  words: string;
}

/**
 * What a tap makes of the compose box: the command in front of `draft`, which becomes its arguments. A command the
 * draft already starts with is replaced. `onWay` is the line last sent from the box and not known to be typed, `over`
 * what an earlier pick made of it.
 */
export function pickInto(draft: string, c: Pick<AgentCommand, 'name'>, known: readonly AgentCommand[],
  onWay: string | null = null, over: PickedOver | null = null): { text: string; over: PickedOver | null } {
  const command = commandText(c);
  let words: string | null = null;
  if (over && draft.startsWith(over.command)) words = over.words;
  else if (onWay && unsent(draft, onWay) !== draft) words = withoutCommand(onWay, known);
  return { text: command + withoutCommand(draft, known), over: words === null ? null : { command, words } };
}

/** `unsent`, also where a command was picked in front of the line meanwhile: the command stays, the sent words go. */
export function unsentBehind(now: string, sent: string, over: PickedOver | null): string {
  if (!over || !now.startsWith(over.command)) return unsent(now, sent);
  return over.command + unsent(now.slice(over.command.length), over.words);
}
