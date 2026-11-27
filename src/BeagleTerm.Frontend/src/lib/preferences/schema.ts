/**
 * Contributed preferences — the schema half (pure, no state).
 *
 * Modelled on VS Code's `contributes.configuration`: a command or widget DECLARES the settings it
 * reads, next to its own code, and the Settings screen renders every declaration generically. No
 * central list of settings exists to fall out of step with the features that own them.
 *
 * A declaration is the single source of truth for its setting: the type, the default, the allowed
 * values and their descriptions. Values are validated against it on the way in from storage and on
 * the way in from a caller, so a stale or hand-edited stored value can never reach a consumer as
 * something its type does not allow — it reads as the default instead.
 */

export type PreferenceType = 'enum' | 'boolean' | 'number' | 'string';
export type PreferenceValue = string | number | boolean;

interface PreferenceSchemaBase {
  /** Dotted id, owner first: `fileListing.defaultView`. Also the storage key (`pref.<id>`). */
  id: string;
  /** Short name shown as the setting's heading. */
  title: string;
  /** Plain text: what it does, and anything the user should know before changing it. */
  description: string;
  /** The group it is listed under in Settings, e.g. "File listing (ls)". */
  section: string;
  /** Position within its section; lower first, then by title. */
  order?: number;
  /**
   * The Settings page that draws this setting itself (e.g. `'general'`). The "Commands & widgets"
   * list leaves it out, so one setting is never shown twice in two places that each look like its
   * home — "Open web pages in" was on General and again under a "Browser" section here.
   */
  shownOn?: string;
}

export interface EnumPreferenceValue<V extends string = string> {
  value: V;
  /** What the control shows; the value itself when absent. */
  label?: string;
  /** Shown for the selected value, like VS Code's `enumDescriptions`. */
  description?: string;
}

export interface EnumPreferenceSchema<V extends string = string> extends PreferenceSchemaBase {
  type: 'enum';
  default: V;
  values: readonly EnumPreferenceValue<V>[];
}

export interface BooleanPreferenceSchema extends PreferenceSchemaBase {
  type: 'boolean';
  default: boolean;
}

export interface NumberPreferenceSchema extends PreferenceSchemaBase {
  type: 'number';
  default: number;
  min?: number;
  max?: number;
  step?: number;
  /** Whole numbers only. */
  integer?: boolean;
}

export interface StringPreferenceSchema extends PreferenceSchemaBase {
  type: 'string';
  default: string;
  maxLength?: number;
  placeholder?: string;
}

export type PreferenceSchema =
  | EnumPreferenceSchema
  | BooleanPreferenceSchema
  | NumberPreferenceSchema
  | StringPreferenceSchema;

/** The value type a schema declares. */
export type PreferenceValueOf<S> =
  S extends EnumPreferenceSchema<infer V> ? V
  : S extends BooleanPreferenceSchema ? boolean
  : S extends NumberPreferenceSchema ? number
  : S extends StringPreferenceSchema ? string
  : never;

/** Hard cap on a string preference, whatever the schema says: storage is a settings table. */
const STRING_CAP = 4096;

/**
 * The value as the schema allows it, or `undefined` when it cannot be made to fit. Numbers are
 * clamped into range and rounded when `integer`; everything else is accepted or refused as is.
 */
export function validatePreference(schema: PreferenceSchema, value: unknown): PreferenceValue | undefined {
  switch (schema.type) {
    case 'enum':
      return typeof value === 'string' && schema.values.some((v) => v.value === value) ? value : undefined;
    case 'boolean':
      return typeof value === 'boolean' ? value : undefined;
    case 'number': {
      if (typeof value !== 'number' || !Number.isFinite(value)) return undefined;
      let n = schema.integer ? Math.round(value) : value;
      if (schema.min !== undefined) n = Math.max(schema.min, n);
      if (schema.max !== undefined) n = Math.min(schema.max, n);
      return n;
    }
    case 'string': {
      if (typeof value !== 'string') return undefined;
      return value.length > Math.min(schema.maxLength ?? STRING_CAP, STRING_CAP) ? undefined : value;
    }
  }
}

/**
 * Stored form: JSON, so `"long"`, `true`, `3` and `""` are all distinct. The empty string is
 * reserved for "not set" — the backend channel has no delete, so a reset writes it.
 */
export function encodePreference(value: PreferenceValue): string {
  return JSON.stringify(value);
}

/** The stored value if it is set and valid for the schema; `undefined` means "use the default". */
export function decodePreference(schema: PreferenceSchema, raw: string | null | undefined): PreferenceValue | undefined {
  if (raw == null || raw === '') return undefined;
  let parsed: unknown;
  try {
    parsed = JSON.parse(raw);
  } catch {
    return undefined;
  }
  // A number that had to be clamped was not a valid stored value: it reads as the default rather
  // than as a different number than the one written.
  const valid = validatePreference(schema, parsed);
  return valid === parsed ? valid : undefined;
}

/** Same rule as validatePreference, applied to text typed into a control. */
export function parsePreferenceInput(schema: PreferenceSchema, text: string): PreferenceValue | undefined {
  switch (schema.type) {
    case 'number': {
      if (text.trim() === '') return undefined;
      const n = Number(text);
      return Number.isFinite(n) ? validatePreference(schema, n) : undefined;
    }
    case 'boolean':
      return text === 'true' ? true : text === 'false' ? false : undefined;
    default:
      return validatePreference(schema, text);
  }
}

/** The label a control shows for an enum value. */
export function enumLabel(schema: EnumPreferenceSchema, value: string): string {
  return schema.values.find((v) => v.value === value)?.label ?? value;
}

/**
 * Settings search, VS Code style: every whitespace-separated term must appear somewhere in the
 * id, title, description, section or an enum value's label / description (case-insensitive).
 * `@modified` keeps only settings that differ from their default.
 */
export function matchesPreferenceQuery(schema: PreferenceSchema, query: string, modified: boolean): boolean {
  const terms = query.toLowerCase().split(/\s+/).filter(Boolean);
  if (terms.length === 0) return true;
  const haystack = [
    schema.id, schema.title, schema.description, schema.section,
    ...(schema.type === 'enum' ? schema.values.flatMap((v) => [v.value, v.label ?? '', v.description ?? '']) : [])
  ].join('\n').toLowerCase();
  return terms.every((t) => (t === '@modified' ? modified : haystack.includes(t)));
}

/** The contributions the "Commands & widgets" list shows: every one no other page draws itself. */
export function listedPreferences<S extends PreferenceSchema>(schemas: readonly S[]): S[] {
  return schemas.filter((s) => !s.shownOn);
}

/** Contributions grouped by section (alphabetical), each sorted by `order` then title. */
export function groupPreferences<S extends PreferenceSchema>(schemas: readonly S[]): { section: string; items: S[] }[] {
  const bySection = new Map<string, S[]>();
  for (const s of schemas) {
    const list = bySection.get(s.section);
    if (list) list.push(s);
    else bySection.set(s.section, [s]);
  }
  return [...bySection.entries()]
    .sort(([a], [b]) => a.localeCompare(b))
    .map(([section, items]) => ({
      section,
      items: items.sort((a, b) => (a.order ?? 0) - (b.order ?? 0) || a.title.localeCompare(b.title))
    }));
}
