/**
 * How a list of running programs says each one, on every surface that lists them (the dock's cards and icons, the
 * rail's rows): the project first, what it is about under it, and what it is doing with for how long.
 *
 * The project leads because it is how the user finds one: a dozen terminals run the same agent with the same command
 * line. What it is about is the name the user gave it, else the session's title, else the agent or the command
 * (`terminalLabel`). Two that would read the same are told apart by branch, else by number. Pure: facts in, words out.
 */
import type { ActivityState } from './activity-state';
import { AGE_NOW, estimateText, formatAge, whyAge, whyAgeAlarming, type ActivityWhy } from './activity-why';

export interface ProcessLine {
  /** The first thing to read: the project, or without one what it is about. */
  lead: string;
  leadIsProject: boolean;
  /** What it is about, when the project leads. */
  about: string | null;
  branch: string | null;
  /** What it is about is only which agent it is: its branch says more. */
  untitled?: boolean;
}

/** `machine`: said under a console, which leads with its own name. */
export function processLine(f: { title: string; project?: string | null; branch?: string | null }, machine?: string): ProcessLine {
  if (machine) return { lead: f.title, leadIsProject: false, about: machine, branch: null };
  const project = f.project?.trim() || null;
  if (!project || project === f.title) return { lead: project ?? f.title, leadIsProject: !!project, about: null, branch: f.branch || null };
  return { lead: project, leadIsProject: true, about: f.title, branch: f.branch || null };
}

/**
 * What each line that reads like another in the same list says beside it: its branch when that tells them apart, else
 * `#2`, `#3`. The first of a kind keeps its line bare unless its branch differs, so nothing is marked needlessly.
 */
export function tellApart(lines: ReadonlyArray<{ key: string; line: ProcessLine }>): Map<string, string> {
  const same = new Map<string, Array<{ key: string; line: ProcessLine }>>();
  for (const item of lines) {
    const k = `${item.line.lead}\u001f${item.line.about ?? ''}`;
    same.set(k, [...(same.get(k) ?? []), item]);
  }
  const out = new Map<string, string>();
  for (const twins of same.values()) {
    if (twins.length < 2) continue;
    const branches = twins.map((t) => t.line.branch);
    if (branches.every(Boolean) && new Set(branches).size === twins.length) for (const t of twins) out.set(t.key, t.line.branch!);
    else twins.forEach((t, i) => { if (i > 0) out.set(t.key, `#${i + 1}`); });
  }
  return out;
}

export type StateTone = 'needs' | 'warn' | 'err' | 'quiet';

export interface StateLine {
  /** `needs you`, `working`, `idle`, `disconnected`, … */
  word: string;
  /** How long: on this turn while working, since its last sign of life otherwise. Absent when not known. */
  age?: string;
  tone: StateTone;
  /** `starts in ~9m`: when what it waits on should move. */
  estimate?: string;
}

export interface StateFacts {
  state: ActivityState;
  now: number;
  why?: ActivityWhy;
  /** When its current turn began. */
  turnStartedAt?: number;
  /** When it came into this state, for one the daemon gives no time for. */
  since?: number;
  /** A loss's own words (`session lost`), which say more than the state. */
  interrupted?: string | null;
  suspended?: boolean;
  /** A program that is not an agent and reports nothing: it runs, and that is all there is to say. */
  silent?: boolean;
}

export function stateLine(f: StateFacts): StateLine {
  if (f.interrupted) return { word: f.interrupted, tone: 'warn' };
  const ago = whyAge(f.why, f.now) ?? (f.since !== undefined ? formatAge(f.now - f.since) : undefined);
  const aged = (word: string, tone: StateTone, age = ago): StateLine => ({ word, tone, ...(age && age !== AGE_NOW ? { age } : {}) });
  if (f.suspended) return aged('suspended', 'quiet');
  if (f.state === 'needs-input') return aged('needs you', 'needs');
  if (f.state === 'disconnected') return { word: 'disconnected', tone: 'warn' };
  // The daemon's word for a silence that may mean it is stuck, whichever state it is in.
  if (f.state === 'stalled' || (f.state === 'working' && whyAgeAlarming(f.why, f.now))) return aged('quiet', 'warn');
  if (f.state === 'working') {
    const estimate = estimateText(f.why?.estimate, f.now)?.replace(/^next run |^runs /, '');
    return { ...aged('working', 'quiet', f.turnStartedAt !== undefined ? formatAge(f.now - f.turnStartedAt) : ago), ...(estimate ? { estimate } : {}) };
  }
  return f.silent ? { word: 'running', tone: 'quiet' } : aged('idle', 'quiet');
}

/** `needs you 4m`, `working 12m`, `disconnected`. */
export function stateText(s: StateLine): string {
  return s.age ? `${s.word} ${s.age}` : s.word;
}

/** A branch that says something: the default one is where work normally is, and says nothing beside a project. */
export function branchWorthSaying(branch: string | null): string | null {
  return branch && !/^(main|master|trunk|develop)$/i.test(branch) ? branch : null;
}

/**
 * What a list says after the project: the title, with the branch or number that tells it from a twin; for a session with
 * no title its branch instead, since the agent's name beside a dozen of the same agent says nothing (its mark does).
 */
export function lineDetail(line: ProcessLine, twin?: string): { text: string | null; beside: string | null; isBranch: boolean } {
  if (line.untitled || !line.about) {
    const branch = twin && !twin.startsWith('#') ? twin : branchWorthSaying(line.branch);
    if (branch) return { text: branch, beside: twin && twin !== branch ? twin : null, isBranch: true };
  }
  return { text: line.about, beside: twin ?? null, isBranch: false };
}
