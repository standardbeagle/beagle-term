/**
 * What runs in the background, as items of the dock's lists: a terminal shown nowhere, a PowerShell job.
 * Pure: the stores collect the facts (stores/work-items.svelte.ts), this says what an item is called, how it is
 * said to be doing and in what order it comes.
 *
 * What kind of work a command is and whether it is best seen as a miniature or an icon is the session server's rule
 * (`WorkKindRule`), sent with the item. Nothing here reads a command line to guess it.
 */
import type { ActivityState } from './activity-state';
import { AGE_NOW, formatAge } from './activity-why';
import { stripAnsi } from './claude-pty';
import { programOf } from './dock-identity';
import type { OrbState } from '$lib/components/rail/StateOrb.svelte';

export const WORK_KINDS = ['agent', 'server', 'test', 'lint', 'build', 'script', 'monitor', 'job', 'terminal', 'command'] as const;
export type WorkKind = (typeof WORK_KINDS)[number];
export type WorkView = 'mini' | 'icon';

export const WORK_KIND_LABEL: Record<WorkKind, string> = {
  agent: 'agent', server: 'server', test: 'tests', lint: 'linter', build: 'build', script: 'script',
  monitor: 'monitor', job: 'PowerShell job', terminal: 'terminal', command: 'command'
};

/** The daemon's description of one piece of work. */
export interface WorkDescription {
  kind: WorkKind;
  view: WorkView;
  /** What a choice of view is remembered under: `htop`, `pnpm dev`. */
  commandKey: string | null;
}

export type WorkSource = 'terminal' | 'job';

export interface WorkItem extends WorkDescription {
  /** `<source>:<ref>`: unlike a docked process's id, so the two never meet in one list. */
  id: string;
  source: WorkSource;
  ref: string;
  /** What the user started, whole. */
  commandLine: string;
  /** Its name when it has one of its own (a job's, a pane title), else null: the command says it. */
  name: string | null;
  project: string | null;
  /** The host it runs on, when that is not this computer. */
  host: string | null;
  running: boolean;
  needsUser: boolean;
  /** What it asks, in the session server's words; null when it asks nothing or cannot say. */
  asks?: string | null;
  /** It ended, and not well: it stays until the user has seen it. */
  failed: boolean;
  /** The user has seen how it ended; kept with its record by who holds it. */
  seen: boolean;
  state: ActivityState;
  /** How it ended, in words; null while it runs. */
  ended: string | null;
  startedAt: number | null;
  endedAt: number | null;
  /** The agent CLI in it, when it is one. */
  agent: string | null;
}

/** A description off the wire; anything unknown (an older or a newer daemon) is a plain command, as an icon. */
export function parseWorkDescription(raw: unknown): WorkDescription {
  const r = (raw && typeof raw === 'object' ? raw : {}) as Record<string, unknown>;
  return {
    kind: (WORK_KINDS as readonly unknown[]).includes(r.kind) ? (r.kind as WorkKind) : 'command',
    view: r.view === 'mini' ? 'mini' : 'icon',
    commandKey: typeof r.commandKey === 'string' && r.commandKey ? r.commandKey : null
  };
}

const RUNNERS = new Set(['npx', 'bunx', 'pnpx', 'uvx', 'sudo', 'time', 'env']);

/** A command line short enough to read in a list: the program without its folder, a runner in front of it dropped. */
export function shortCommand(commandLine: string): string {
  const words = commandLine.trim().split(/\s+/);
  while (words.length > 1 && RUNNERS.has(programOf(words[0]))) words.shift();
  const first = words[0]?.replace(/^["']|["']$/g, '') ?? '';
  words[0] = first.replace(/\\/g, '/').split('/').pop() || first;
  return words.join(' ');
}

/** What it is, under its project: its own name, else its command (an icon has room for the short of it only). */
export function itemAbout(item: Pick<WorkItem, 'name' | 'commandLine' | 'commandKey' | 'kind'>, view: WorkView): string {
  if (item.name) return item.name;
  const short = shortCommand(item.commandLine);
  if (view === 'mini' || !item.commandKey) return short || WORK_KIND_LABEL[item.kind];
  return shortCommand(item.commandKey);
}

/** What it leads with: its project, else what it is. A line never says the same thing twice. */
export function itemLines(item: WorkItem, view: WorkView): { lead: string; about: string | null } {
  const about = itemAbout(item, view);
  return item.project && item.project !== about ? { lead: item.project, about } : { lead: about, about: null };
}

/** `running 24m`, `needs you`, `failed`. */
export function itemState(item: WorkItem, now: number): string {
  if (item.ended !== null) return item.ended;
  const age = item.startedAt === null ? AGE_NOW : formatAge(now - item.startedAt);
  if (item.needsUser) return 'needs you';
  if (item.state === 'disconnected') return 'disconnected';
  const word = item.agent && item.state === 'ready' ? 'idle' : 'running';
  return age === AGE_NOW ? word : `${word} ${age}`;
}

/** The corner badge: the shapes the docked cards use (rail/StateOrb.svelte). */
export function itemOrb(item: WorkItem): OrbState {
  if (item.ended !== null) return item.failed ? 'exit' : 'done';
  if (item.needsUser) return 'needs';
  if (item.state === 'disconnected') return 'off';
  if (item.agent) return item.state === 'working' ? 'working' : item.state === 'stalled' ? 'stalled' : 'idle';
  return 'running';
}

/** In the order they started: one that needs the user, or failed, is marked where it is. */
export function orderItems(items: readonly WorkItem[]): WorkItem[] {
  return [...items].sort((a, b) => (a.startedAt ?? 0) - (b.startedAt ?? 0) || (a.id < b.id ? -1 : 1));
}

/** The last lines of an output as a screen would leave them: colours dropped, a line rewritten in place shown as it ended. */
export function tailLines(text: string, count: number): string[] {
  const lines = stripAnsi(text).split('\n').map((line) => {
    const parts = line.replace(/\r+$/, '').split('\r');
    return parts[parts.length - 1].trimEnd();
  });
  while (lines.length && !lines[lines.length - 1]) lines.pop();
  return lines.slice(-count);
}

/** One thing a job wrote, as the user would read it. */
export const jobLine = (value: unknown): string => (typeof value === 'object' && value !== null ? JSON.stringify(value) : String(value));

/** The end of a job's output: what it wrote, then what went wrong. */
export function jobTail(o: { output: readonly unknown[]; errors: readonly string[] }, count: number): string[] {
  return tailLines([...o.output.slice(-count).map(jobLine), ...o.errors.slice(-count)].join('\n'), count);
}
