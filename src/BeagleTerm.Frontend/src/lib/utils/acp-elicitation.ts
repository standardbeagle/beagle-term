/**
 * An ACP agent's question mid-turn (`elicitation/create`, form mode): its `requestedSchema` read
 * into fields a card can render, and the card's values turned back into the `content` the agent
 * reads. The schema is the restricted JSON Schema ACP takes from MCP elicitation — a flat object
 * of primitives: strings (free text or one of a list), numbers, booleans, and arrays of choices.
 *
 * Real shapes (2026-12-12): codex-acp sends each question as a single-choice string (`oneOf` of
 * `{const, title, description}`), plus an optional free-text note field when "other" is allowed;
 * Antigravity sends `q1` with `oneOf` and an optional `q1_other`. Anything this does not recognise
 * is a free-text field, so a question is always answerable.
 */

import type { ToolCallEntry } from '$lib/stores/ai-chat.svelte';

export interface ElicitationChoice { value: string; label: string; description?: string }

/**
 * `ownWordsKey`, on a field with choices: the user may also write an answer, kept under that key. Either one answers
 * the field. An ACP agent's schema never sets it: it sends a text field of its own.
 */
export type ElicitationField = {
  /** What is given is masked while it is typed, where that can be, and never shown after. */
  secret?: boolean;
} & (
  | { kind: 'choice'; key: string; title: string; description?: string; required: boolean; choices: ElicitationChoice[]; ownWordsKey?: string; defaultValue?: string }
  | { kind: 'multi'; key: string; title: string; description?: string; required: boolean; choices: ElicitationChoice[]; ownWordsKey?: string; defaultValue?: string[] }
  | { kind: 'text'; key: string; title: string; description?: string; required: boolean; multiline: boolean; defaultValue?: string }
  | { kind: 'number'; key: string; title: string; description?: string; required: boolean; integer: boolean; minimum?: number; maximum?: number; defaultValue?: number }
  | { kind: 'boolean'; key: string; title: string; description?: string; required: boolean; defaultValue?: boolean }
);

export type ElicitationValue = string | string[] | number | boolean | undefined;

export interface AcpElicitation {
  mode: 'form' | 'url';
  message: string;
  requestedSchema?: unknown;
  /** The fields themselves, from an asker that has no schema (`/claude`). They come before `requestedSchema`. */
  fields?: ElicitationField[];
  url?: string;
  /** The web site the link goes to (the URL's host name), shown so the user knows where it leads. */
  site?: string;
}

type Obj = Record<string, unknown>;
const isObj = (v: unknown): v is Obj => typeof v === 'object' && v !== null && !Array.isArray(v);
const str = (v: unknown): string | undefined => (typeof v === 'string' ? v : undefined);

function choicesOf(schema: Obj): ElicitationChoice[] | null {
  const list = Array.isArray(schema.oneOf) ? schema.oneOf : Array.isArray(schema.anyOf) ? schema.anyOf : null;
  if (list) {
    const out: ElicitationChoice[] = [];
    for (const c of list) {
      if (!isObj(c)) continue;
      const value = c.const ?? (Array.isArray(c.enum) ? c.enum[0] : undefined);
      if (typeof value !== 'string' && typeof value !== 'number') continue;
      out.push({ value: String(value), label: str(c.title) ?? String(value), description: str(c.description) });
    }
    return out.length ? out : null;
  }
  if (Array.isArray(schema.enum)) {
    const names = Array.isArray(schema.enumNames) ? schema.enumNames : [];
    const out = schema.enum
      .filter((v): v is string | number => typeof v === 'string' || typeof v === 'number')
      .map((v, i) => ({ value: String(v), label: str(names[i]) ?? String(v) }));
    return out.length ? out : null;
  }
  return null;
}

/** The secret hint codex-acp sets on a question (`_meta.codex.isSecret`); shown masked. */
function isSecret(schema: Obj): boolean {
  const meta = isObj(schema._meta) ? schema._meta : null;
  const codex = meta && isObj(meta.codex) ? meta.codex : null;
  return codex?.isSecret === true || schema.format === 'password';
}

/** The fields of a form question, in the agent's order. Empty when the schema has none. */
export function elicitationFields(requestedSchema: unknown): ElicitationField[] {
  if (!isObj(requestedSchema) || !isObj(requestedSchema.properties)) return [];
  const required = new Set(Array.isArray(requestedSchema.required) ? requestedSchema.required.filter((k) => typeof k === 'string') : []);
  // A box beside a secret choice (`q1_other`) is as secret as it: the daemon keeps neither.
  const secrets = Object.entries(requestedSchema.properties).filter(([, raw]) => isObj(raw) && isSecret(raw)).map(([key]) => key);
  const fields: ElicitationField[] = [];
  for (const [key, raw] of Object.entries(requestedSchema.properties)) {
    if (!isObj(raw)) continue;
    const base = { key, title: str(raw.title) ?? key, description: str(raw.description), required: required.has(key), ...(secrets.some((k) => key === k || key.startsWith(`${k}_`)) ? { secret: true } : {}) };
    const type = str(raw.type);
    if (type === 'boolean') {
      fields.push({ kind: 'boolean', ...base, defaultValue: typeof raw.default === 'boolean' ? raw.default : undefined });
    } else if (type === 'number' || type === 'integer') {
      fields.push({
        kind: 'number', ...base, integer: type === 'integer',
        minimum: typeof raw.minimum === 'number' ? raw.minimum : undefined,
        maximum: typeof raw.maximum === 'number' ? raw.maximum : undefined,
        defaultValue: typeof raw.default === 'number' ? raw.default : undefined
      });
    } else if (type === 'array' && isObj(raw.items) && choicesOf(raw.items)) {
      fields.push({
        kind: 'multi', ...base, choices: choicesOf(raw.items)!,
        defaultValue: Array.isArray(raw.default) ? raw.default.map(String) : undefined
      });
    } else if (choicesOf(raw)) {
      fields.push({ kind: 'choice', ...base, choices: choicesOf(raw)!, defaultValue: typeof raw.default === 'string' ? raw.default : undefined });
    } else {
      const maxLength = typeof raw.maxLength === 'number' ? raw.maxLength : undefined;
      fields.push({
        kind: 'text', ...base,
        multiline: maxLength === undefined || maxLength > 200,
        defaultValue: typeof raw.default === 'string' ? raw.default : undefined
      });
    }
  }
  return fields;
}

/** The fields a question's card shows. */
export const fieldsOf = (e: AcpElicitation): ElicitationField[] => e.fields ?? elicitationFields(e.requestedSchema);

/** What the user wrote beside a field's choices, trimmed; empty when nothing, or when the field takes none. */
export function ownWords(field: ElicitationField, values: Record<string, unknown>): string {
  const key = 'ownWordsKey' in field ? field.ownWordsKey : undefined;
  const text = key === undefined ? undefined : values[key];
  return typeof text === 'string' ? text.trim() : '';
}

/** Starting values: each field's default, else empty. */
export function initialValues(fields: ElicitationField[]): Record<string, ElicitationValue> {
  const values: Record<string, ElicitationValue> = {};
  for (const f of fields) values[f.key] = f.kind === 'multi' ? (f.defaultValue ?? []) : f.defaultValue;
  return values;
}

/** The first field that blocks Submit, with why; null when the form can be sent. */
export function firstProblem(fields: ElicitationField[], values: Record<string, ElicitationValue>): { key: string; message: string } | null {
  for (const f of fields) {
    const v = values[f.key];
    const empty = v === undefined || v === '' || (Array.isArray(v) && v.length === 0);
    if (f.kind === 'boolean') continue;
    if (empty) {
      if (ownWords(f, values)) continue;
      if (f.required) return { key: f.key, message: `${f.title}: an answer is needed` };
      continue;
    }
    if (f.kind === 'number') {
      const n = typeof v === 'number' ? v : Number(v);
      if (!Number.isFinite(n)) return { key: f.key, message: `${f.title}: not a number` };
      if (f.integer && !Number.isInteger(n)) return { key: f.key, message: `${f.title}: a whole number is needed` };
      if (f.minimum !== undefined && n < f.minimum) return { key: f.key, message: `${f.title}: at least ${f.minimum}` };
      if (f.maximum !== undefined && n > f.maximum) return { key: f.key, message: `${f.title}: at most ${f.maximum}` };
    }
  }
  return null;
}

/**
 * The `content` of an accept: each answered field by its key, typed as its schema says. A field
 * left empty is left out, so an optional note the user did not write is not sent as "".
 */
export function elicitationContent(fields: ElicitationField[], values: Record<string, ElicitationValue>): Record<string, unknown> {
  const content: Record<string, unknown> = {};
  for (const f of fields) {
    const v = values[f.key];
    if (f.kind === 'boolean') { content[f.key] = v === true; continue; }
    const own = ownWords(f, values);
    if (own && 'ownWordsKey' in f) content[f.ownWordsKey!] = own;
    if (v === undefined || v === '' || (Array.isArray(v) && v.length === 0)) continue;
    content[f.key] = f.kind === 'number' ? Number(v) : v;
  }
  return content;
}

/** The elicitation a permission request carries, when it is a question rather than a permission. */
export function readElicitation(req: { kind?: unknown; elicitation?: unknown }): AcpElicitation | null {
  if (req.kind !== 'elicitation' || !isObj(req.elicitation)) return null;
  const e = req.elicitation;
  const mode = e.mode === 'url' ? 'url' : e.mode === 'form' ? 'form' : null;
  if (!mode) return null;
  return {
    mode,
    message: str(e.message) ?? 'The agent has a question.',
    requestedSchema: e.requestedSchema,
    url: str(e.url),
    site: str(e.site)
  };
}

/** A question and what was said to it, as the chat keeps it: the entry `/claude` has for the same. */
export function questionEntry(requestId: string, asked: AcpElicitation, answer: { action?: unknown; content?: unknown } | null): Omit<ToolCallEntry, 'timestamp'> {
  const fields = fieldsOf(asked);
  // agy's box for other words is a field of its own, `q1_other` beside `q1`: one question to the user.
  const isOther = (o: ElicitationField, f: ElicitationField) => o.key === `${f.key}_other`;
  const asks = fields.filter((o) => !fields.some((f) => isOther(o, f)));
  const accepted = answer?.action === 'accept';
  const content = isObj(answer?.content) ? answer.content : {};
  const answers = !accepted ? [] : fields.length === 0 ? [{ question: asked.message, answer: 'Done' }]
    : asks.flatMap((f) => {
      const other = fields.find((o) => isOther(o, f));
      const said = [...new Set([inWords(f, content), other ? inWords(other, content) : ''])].filter(Boolean).join(', ');
      return said ? [{ question: f.title, answer: said }] : [];
    });
  return {
    id: `asked:${requestId}`, role: 'tool', name: 'AskUserQuestion', state: accepted ? 'done' : 'denied', content: '',
    input: { questions: asks.length ? asks.map((f) => ({ question: f.title })) : [{ question: asked.message }] },
    ...(accepted ? { answers: answers.length ? answers : [{ question: asked.message, answer: 'No answer given' }] } : {}),
    size: asked.message.length + answers.reduce((n, a) => n + a.question.length + a.answer.length, 0)
  };
}

/** The answer a field was given, by the names its choices have on the card. */
function inWords(field: ElicitationField, content: Obj): string {
  const value = content[field.key];
  const own = ownWords(field, content);
  if (field.secret) return own || (value !== undefined && value !== null && value !== '') ? 'Given, not shown' : '';
  if (field.kind === 'boolean') return value === true ? 'Yes' : value === false ? 'No' : '';
  const label = (v: unknown) => ('choices' in field ? field.choices.find((c) => c.value === String(v))?.label : undefined) ?? String(v);
  const chosen = value === undefined || value === null ? [] : (Array.isArray(value) ? value : [value]).map(label);
  return [...chosen, ...(own ? [own] : [])].join(', ');
}
