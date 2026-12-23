/**
 * Enhanced commands (docs/features/enhanced-commands.md): `git status` opens the git panel, `git status --porcelain`
 * stays git's. The session's host decides which lines have an enhanced view and what each key does; the window only
 * asks and shows. This module is the two questions it asks and the edits of the stored rules.
 */
import { tryRequest } from './rpc';

/** What a typed line would do, as its host decided. Null: no rule, so the line runs as it always did. */
export interface EnhancedPreview {
  ruleId: string;
  title: string;
  view: boolean;
  enter: 'enhanced' | 'standard';
  other: 'enhanced' | 'standard';
  /** Why the view cannot open here: the standard command runs whichever key is pressed. */
  unavailable?: string | null;
}

/** Null for no rule, and for no answer: a host that cannot say (an older one, a busy one) runs the line as typed. */
export async function fetchEnhancedPreview(
  sessionManagerId: string | undefined,
  command: string,
  bashMode: boolean,
  options: { signal?: AbortSignal; timeoutMs?: number } = {}
): Promise<EnhancedPreview | null> {
  // Slash commands are the app's own.
  if (!sessionManagerId || !command.trim() || command.trimStart().startsWith('/')) return null;
  const reply = await tryRequest<{ match?: EnhancedPreview | null }>(
    'sm:enhance-preview', { sessionManagerId, command, bashMode }, { timeoutMs: 5_000, ...options });
  return reply.ok ? reply.value?.match ?? null : null;
}

export type EnhancedChoice = 'enhanced' | 'standard' | 'off';

/** One rule as the host reads it. */
export interface EnhancedRuleInfo {
  id: string;
  builtIn: boolean;
  match: string[];
  title: string;
  view?: string | null;
  run?: string | null;
  /** A carve-out: its lines always run the standard command. */
  standard?: boolean;
  /** Set only where the user chose; otherwise the rule follows the default. */
  choice?: EnhancedChoice | null;
}

export interface EnhancedRulesInfo {
  version: number;
  /** False when the stored text cannot be read: the built-in rules apply and nothing overwrites it but a reset. */
  readable: boolean;
  enter: 'enhanced' | 'standard';
  rules: EnhancedRuleInfo[];
  problems: { rule?: string | null; message: string }[];
  views: { id: string; title: string }[];
}

/** The rules in force for `rules` (the text being edited), or an error worth showing. */
export async function fetchEnhancedRules(
  sessionManagerId: string | undefined, rules: string | null
): Promise<{ info: EnhancedRulesInfo } | { error: string }> {
  const reply = await tryRequest<EnhancedRulesInfo>('sm:enhance-rules', { sessionManagerId, rules: rules ?? '' });
  return reply.ok ? { info: reply.value } : { error: reply.error.message };
}

/** A user-made rule. Exactly one of `view`, `run` and `standard` says what its lines do. */
export interface UserRule {
  id: string;
  match: string;
  view?: string;
  run?: string;
  standard?: true;
  choice?: EnhancedChoice;
}

/** Only what differs from the built-ins is stored, so a later built-in reaches everyone. */
interface StoredRules {
  version: 1;
  enter?: 'enhanced' | 'standard';
  choices?: Record<string, EnhancedChoice>;
  rules?: unknown[];
}

/** The stored text as an object to edit. Unknown fields and malformed rules are kept: the host reports them. */
function open(text: string | null): StoredRules {
  if (!text) return { version: 1 };
  return JSON.parse(text) as StoredRules;
}

/** Null when nothing differs from the built-ins. */
function close(stored: StoredRules): string | null {
  const { version, ...rest } = stored;
  const left = Object.entries(rest).filter(([, v]) =>
    v !== undefined && !(Array.isArray(v) ? v.length === 0 : typeof v === 'object' && v !== null && Object.keys(v).length === 0));
  return left.length ? JSON.stringify({ version, ...Object.fromEntries(left) }) : null;
}

const idOf = (rule: unknown) => (rule as { id?: unknown } | null)?.id;

export function withEnter(text: string | null, enter: 'enhanced' | 'standard'): string | null {
  return close({ ...open(text), enter: enter === 'enhanced' ? undefined : enter });
}

/** `choice` null puts the rule back on the default. */
export function withChoice(text: string | null, rule: { id: string; builtIn: boolean }, choice: EnhancedChoice | null): string | null {
  const stored = open(text);
  if (!rule.builtIn) {
    return close({ ...stored, rules: stored.rules?.map((r) => {
      if (idOf(r) !== rule.id) return r;
      const { choice: _, ...rest } = r as UserRule;
      return choice ? { ...rest, choice } : rest;
    }) });
  }
  const { [rule.id]: _, ...choices } = stored.choices ?? {};
  return close({ ...stored, choices: choice ? { ...choices, [rule.id]: choice } : choices });
}

/** Adds the rule, or replaces the one with its id. */
export function withRule(text: string | null, rule: UserRule): string | null {
  const stored = open(text);
  const rules = stored.rules ?? [];
  const at = rules.findIndex((r) => idOf(r) === rule.id);
  return close({ ...stored, rules: at < 0 ? [...rules, rule] : rules.map((r, i) => (i === at ? rule : r)) });
}

export function withoutRule(text: string | null, id: string): string | null {
  const stored = open(text);
  return close({ ...stored, rules: stored.rules?.filter((r) => idOf(r) !== id) });
}

/** An id no rule has: `my-1`, `my-2`, … */
export function nextRuleId(taken: Iterable<string>): string {
  const used = new Set(taken);
  let n = 1;
  while (used.has(`my-${n}`)) n++;
  return `my-${n}`;
}

/** Whether exactly one stored rule has this id, so removing it by id takes nothing else. */
export function hasOneRule(text: string | null, id: string): boolean {
  try {
    const { rules } = open(text);
    return Array.isArray(rules) && rules.filter((r) => idOf(r) === id).length === 1;
  } catch {
    return false;
  }
}
