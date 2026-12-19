/**
 * The pure half of a command form: which tab opens, which values a tab keeps, the positional values a dynamic
 * command is re-read with, and the requests. The command line itself is the daemon's to write
 * (`sm:form-build` → CommandLineBuilder); the form only sends what was filled in.
 */
import { tryRequest } from '$lib/stores/rpc';
import type { CommandFormParameter, CommandFormSchema, CommandFormSet, FormBuild, FormValue } from '$lib/types/command-form';

export type Values = Record<string, FormValue>;

export function isFilled(v: FormValue | undefined): boolean {
  if (v === undefined || v === null || v === '' || v === false) return false;
  if (Array.isArray(v)) return v.length > 0;
  if (typeof v === 'object' && '$expr' in v) return v.$expr.trim() !== '';
  return true;
}

/** The tab a form opens on: the one that takes every given value (the most of them), else the default. */
export function initialSet(form: CommandFormSchema, values: Values): CommandFormSet | undefined {
  const given = Object.keys(values).filter(k => isFilled(values[k])).map(k => k.toLowerCase());
  const sets = form.parameterSets;
  if (given.length === 0) return sets.find(s => s.isDefault) ?? sets[0];
  let best: CommandFormSet | undefined;
  let bestScore = -1;
  for (const s of sets) {
    const names = new Set(s.parameters.map(p => p.name.toLowerCase()));
    const score = given.filter(g => names.has(g)).length * 2 + (s.isDefault ? 1 : 0);
    if (score > bestScore) { best = s; bestScore = score; }
  }
  return best;
}

/**
 * The value holding a free-text command's arguments (CommandLineBuilder.ArgumentsKey): no parameter can be named
 * this, `$` is not part of a variable name.
 */
export const ARGUMENTS_KEY = '$args';

/** A command that takes free text after its name: a native program, or a function that reads `$args`. */
export function takesFreeText(form: Pick<CommandFormSchema, 'arguments'>): boolean {
  return form.arguments === 'free' || form.arguments === 'native';
}

/**
 * The values a tab can use: those its parameters take (a value from another tab would not bind), and the free-text
 * arguments when the command takes them (`freeText`).
 */
export function valuesFor(set: CommandFormSet | undefined, values: Values, freeText = false): Values {
  const out: Values = {};
  const args = values[ARGUMENTS_KEY];
  if (freeText && typeof args === 'string' && args.trim() !== '') out[ARGUMENTS_KEY] = args;
  if (!set) return out;
  for (const p of set.parameters) {
    const v = values[p.name] ?? values[Object.keys(values).find(k => k.toLowerCase() === p.name.toLowerCase()) ?? ''];
    if (isFilled(v)) out[p.name] = v as FormValue;
  }
  return out;
}

/** The values of filled positional parameters, by position: what a dynamic command is re-read with. */
export function positionalValues(set: CommandFormSet | undefined, values: Values): string[] {
  if (!set) return [];
  return set.parameters
    .filter(p => p.position !== null && typeof values[p.name] === 'string' && values[p.name] !== '')
    .sort((a, b) => (a.position ?? 0) - (b.position ?? 0))
    .map(p => values[p.name] as string);
}

export function takesPipeline(p: CommandFormParameter): boolean {
  return p.valueFromPipeline || p.valueFromPipelineByPropertyName;
}

/** Mandatory first, then by position, then as the command lists them — the order people fill a form in. */
export function orderedParameters(set: CommandFormSet | undefined): CommandFormParameter[] {
  if (!set) return [];
  return set.parameters
    .map((p, i) => ({ p, i }))
    .sort((a, b) =>
      Number(b.p.mandatory) - Number(a.p.mandatory)
      || (a.p.position ?? 999) - (b.p.position ?? 999)
      || a.i - b.i)
    .map(x => x.p);
}

/** What a parameter's field shows as its hint: its default, else its type. */
export function placeholderFor(p: CommandFormParameter): string {
  if (p.default) return `default: ${p.default}`;
  if (p.isArray) return `${p.type} — separate with commas`;
  return p.type;
}

/** Splits a comma-separated field into array items (quotes are the builder's, so none are needed here). */
export function splitList(text: string): string[] {
  return text.split(',').map(s => s.trim()).filter(Boolean);
}

export type FormReadOutcome =
  | { ok: true; form: CommandFormSchema | null; values: Values; fromSelection: boolean }
  | { ok: false; error: string };

export async function readForm(
  sessionManagerId: string | undefined,
  request: { command?: string; line?: string; positional?: string[] },
  signal?: AbortSignal
): Promise<FormReadOutcome> {
  const outcome = await tryRequest<{ form?: CommandFormSchema | null; values?: Values; fromSelection?: boolean }>(
    'sm:form-read', { sessionManagerId, ...request }, { signal, timeoutMs: 15_000 });
  if (!outcome.ok) return { ok: false, error: outcome.error.message };
  return { ok: true, form: outcome.value?.form ?? null, values: outcome.value?.values ?? {}, fromSelection: outcome.value?.fromSelection === true };
}

export async function buildLine(
  sessionManagerId: string | undefined, command: string, set: string | undefined, values: Values, signal?: AbortSignal
): Promise<{ ok: true; value: FormBuild } | { ok: false; error: string }> {
  const outcome = await tryRequest<FormBuild>('sm:form-build', { sessionManagerId, command, set, values }, { signal });
  if (!outcome.ok) return { ok: false, error: outcome.error.message };
  const v = outcome.value;
  return {
    ok: true,
    value: {
      commandLine: v?.commandLine ?? '',
      missing: v?.missing ?? [],
      problems: v?.problems ?? [],
      usesSelection: v?.usesSelection === true,
      ready: v?.ready === true,
    },
  };
}
