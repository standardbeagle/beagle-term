/**
 * "Plan work": a talk with an AI about a project. What the project's host offers for one (`plan:talkOptions`), what it says to
 * open for one (`plan:talkLaunch`), and the choice the user made last.
 */
import type { BacklogStart } from './backlog';

export type TalkWay = 'chat' | 'terminal';
export const TALK_WAYS: readonly { way: TalkWay; label: string }[] = [
  { way: 'chat', label: 'In a chat' },
  { way: 'terminal', label: 'In a terminal' }
];

export interface TalkAgent {
  way: TalkWay;
  agent: string;
  name: string;
  /** Why this host cannot start it; null when it can. */
  missing: string | null;
  models: string[];
  efforts: string[];
  effortInModel: boolean;
}
export interface TalkOptions { folder: string | null; agents: TalkAgent[] }
export interface TalkChoice extends BacklogStart { way: TalkWay }
export interface TalkLaunch {
  kind: 'pty' | 'claude' | 'acp';
  command: string | null;
  args: string[];
  prompt: string | null;
  model: string | null;
  effort: string | null;
  cwd: string;
  name: string;
}

const record = (v: unknown): Record<string, unknown> | null => (v && typeof v === 'object' && !Array.isArray(v) ? (v as Record<string, unknown>) : null);
const text = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
const texts = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : []);
const isWay = (v: unknown): v is TalkWay => v === 'chat' || v === 'terminal';

export function parseTalkOptions(v: unknown): TalkOptions | null {
  const o = record(v);
  if (!o || !Array.isArray(o.agents)) return null;
  const agents = o.agents.flatMap((x): TalkAgent[] => {
    const a = record(x);
    const agent = text(a?.agent);
    return a && agent && isWay(a.way)
      ? [{ way: a.way, agent, name: text(a.name) ?? agent, missing: text(a.missing), models: texts(a.models), efforts: texts(a.efforts), effortInModel: a.effortInModel === true }]
      : [];
  });
  return { folder: text(o.folder), agents };
}

export function parseTalkLaunch(v: unknown): TalkLaunch | null {
  const o = record(v);
  const [cwd, command] = [text(o?.cwd), text(o?.command)];
  if (!o || !cwd || (o.kind !== 'pty' && o.kind !== 'claude' && o.kind !== 'acp') || (o.kind !== 'claude' && !command)) return null;
  return { kind: o.kind, command, args: texts(o.args), prompt: text(o.prompt), model: text(o.model), effort: text(o.effort), cwd, name: text(o.name) ?? 'Plan work' };
}

export function parseTalkChoice(stored: string | null): TalkChoice | null {
  if (!stored) return null;
  try {
    const o = record(JSON.parse(stored));
    const agent = text(o?.agent);
    return o && agent && isWay(o.way) ? { way: o.way, agent, model: text(o.model), effort: text(o.effort) } : null;
  } catch { return null; }
}

export const talkAgent = (o: TalkOptions | null, c: Pick<TalkChoice, 'way' | 'agent'>): TalkAgent | undefined =>
  o?.agents.find((a) => a.way === c.way && a.agent === c.agent);

/** The choice as this host can start it: a model or effort it does not know is left to the program. Null when it cannot. */
export function startable(o: TalkOptions | null, c: TalkChoice | null): TalkChoice | null {
  const its = c && talkAgent(o, c);
  if (!c || !its || its.missing) return null;
  const model = c.model && its.models.includes(c.model) ? c.model : null;
  return { way: c.way, agent: c.agent, model, effort: c.effort && its.efforts.includes(c.effort) && !(its.effortInModel && model) ? c.effort : null };
}

/** What a way starts with when nothing was chosen in it: its first program that is there. */
export function firstOf(o: TalkOptions, way: TalkWay): TalkChoice | null {
  const its = o.agents.filter((a) => a.way === way);
  const agent = (its.find((a) => !a.missing) ?? its[0])?.agent;
  return agent ? { way, agent, model: null, effort: null } : null;
}
