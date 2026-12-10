/**
 * The pure half of the help and assist features: which parameters to hint while typing, the empty-desktop tips, the
 * tour's steps, and the explain request. Nothing here decides what a command means — the daemon reads and binds the
 * line (`sm:form-explain`, `sm:command-help`); this only chooses what to show of it.
 */
import { tryRequest } from '$lib/stores/rpc';
import type { CommandHelpAtCursor, ParameterHelp, ParameterSetHelp } from '$lib/types/command-help';

export interface ParameterHint {
  name: string;
  type: string;
  mandatory: boolean;
  isSwitch: boolean;
}

/** The parameter names typed on the line (`-Na` counts for `-Name` when unambiguous within the set). */
export function typedParameters(line: string): string[] {
  const out: string[] = [];
  const re = /(?:^|\s)-([A-Za-z][\w]*)(?::|\s|$)/g;
  let m: RegExpExecArray | null;
  while ((m = re.exec(line)) !== null) out.push(m[1].toLowerCase());
  return out;
}

function covers(p: ParameterHelp, typed: string): boolean {
  const n = p.name.toLowerCase();
  return n === typed || n.startsWith(typed) || p.aliases.some(a => a.toLowerCase() === typed);
}

/** The set the typed parameters point at: the one that takes all of them, the default when they all do. */
export function likelySet(sets: ParameterSetHelp[], typed: string[]): ParameterSetHelp | undefined {
  const fitting = sets.filter(s => typed.every(t => s.parameters.some(p => covers(p, t))));
  const pool = fitting.length > 0 ? fitting : sets;
  return pool.find(s => s.isDefault) ?? pool[0];
}

/**
 * What to hint while a command is being typed: its still-missing mandatory parameters first, then up to a few it
 * takes, skipping what is typed. Positional mandatory parameters filled by a bare word are counted as given.
 */
export function parameterHints(help: CommandHelpAtCursor | null, line: string, max = 4): ParameterHint[] {
  const sets = help?.command?.parameterSets ?? [];
  if (sets.length === 0) return [];
  const typed = typedParameters(line);
  const set = likelySet(sets, typed);
  if (!set) return [];
  const remaining = set.parameters.filter(p => !typed.some(t => covers(p, t)));
  // Bare words after the command fill positions in order; a mandatory positional with one is given.
  const bareWords = countBareWords(set, line);
  const missing = remaining.filter(p => p.mandatory && !(p.position !== null && p.position < bareWords));
  const others = remaining.filter(p => !p.mandatory);
  return [...missing, ...others].slice(0, Math.max(missing.length, max)).map(p => ({
    name: p.name, type: p.type, mandatory: p.mandatory && missing.includes(p), isSwitch: p.isSwitch,
  }));
}

/** Words after the command that are not a parameter or a parameter's value: what binds by position. */
export function countBareWords(set: ParameterSetHelp, line: string): number {
  const tokens = line.trim().split(/\s+/).slice(1);
  let count = 0;
  for (let i = 0; i < tokens.length; i++) {
    const t = tokens[i];
    if (/^-[A-Za-z]/.test(t)) {
      if (!t.includes(':') && !isSwitch(set, t)) i++; // its value is the next word
    } else count++;
  }
  return count;
}

function isSwitch(set: ParameterSetHelp, token: string): boolean {
  const name = token.replace(/^-/, '').replace(/:.*$/, '').toLowerCase();
  return set.parameters.some(p => covers(p, name) && p.isSwitch);
}

/** The line with `-Name ` added at its end (a space between when needed). */
export function withParameter(line: string, name: string): string {
  const base = line.replace(/\s+$/, '');
  return `${base}${base ? ' ' : ''}-${name} `;
}

export const TIPS: readonly string[] = [
  'Results are grids: sort by a header, filter with Column:text, tick rows and they become $sel.',
  'Ctrl+Shift+F opens the command you are typing as a form, with a field per parameter.',
  'A pipeline shows what each stage passed on — click a stage in the strip above its result.',
  'Double-click a cell with a known Set- command (a service, a file name) to edit it; the exact command is shown first.',
  'Explain on a finished block says what each part of the line did, and which parameter each argument bound to.',
  'Hover a command in a finished block for its synopsis and examples; click an example to use it.',
  'Help and assists can be switched off one by one in Settings → Commands & widgets → Help & assist.',
  'Settings is at the bottom right of the status bar (or Ctrl+,); Exit… beside it reloads, exits, or closes everything.',
];

export function tipAt(index: number): string {
  return TIPS[((index % TIPS.length) + TIPS.length) % TIPS.length];
}

export interface TourStep {
  title: string;
  body: string;
}

export const TOUR_STEPS: readonly TourStep[] = [
  { title: 'Objects, not text', body: 'A command that returns objects shows a grid. Sort by clicking a header, filter with the box above it (Status:running), group by a column.' },
  { title: 'Take rows with you', body: 'Tick rows and they become $sel in the session. "Pipe to…" starts the next command with $sel | .' },
  { title: 'See inside a pipeline', body: 'A pipeline like Get-Process | Where CPU -gt 10 | Sort CPU shows a strip of its stages: how many objects each passed on, and which the next one dropped.' },
  { title: 'Any command as a form', body: 'Press Ctrl+Shift+F on a command (or Form on a block) for a field per parameter. The exact line is shown as you fill it in, and it runs like anything you type.' },
  { title: 'Ask what a line does', body: 'Explain on a block breaks the line into its commands and arguments, with each parameter\'s help. Hover a command for its synopsis and examples.' },
  { title: 'Yours to switch off', body: 'Every hint, card and tip has its own switch in Settings → Commands & widgets → Help & assist. Go to (Ctrl+Alt+G) and type "tour" to see this again.' },
];

/** The tour opens by itself only once, only when asked for, and never under automation (an E2E browser). */
export function shouldAutoStartTour(opts: { enabled: boolean; seen: boolean; loaded: boolean; automated: boolean }): boolean {
  return opts.enabled && opts.loaded && !opts.seen && !opts.automated;
}

export interface ExplainedArgument {
  parameter: string | null;
  text: string;
  positional: boolean;
  type: string | null;
  description: string | null;
}

export interface ExplainedStage {
  text: string;
  command: string | null;
  commandType: string | null;
  aliasOf: string | null;
  module: string | null;
  synopsis: string | null;
  pipelineInput: string | null;
  arguments: ExplainedArgument[];
}

export interface Explanation {
  stages: ExplainedStage[];
  errors: string[];
}

export async function explainLine(sessionManagerId: string | undefined, line: string, signal?: AbortSignal):
  Promise<{ ok: true; value: Explanation } | { ok: false; error: string }> {
  const outcome = await tryRequest<Partial<Explanation>>('sm:form-explain', { sessionManagerId, line }, { signal, timeoutMs: 15_000 });
  if (!outcome.ok) return { ok: false, error: outcome.error.message };
  return { ok: true, value: { stages: outcome.value?.stages ?? [], errors: outcome.value?.errors ?? [] } };
}
