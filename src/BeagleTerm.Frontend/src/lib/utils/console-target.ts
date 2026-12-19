/**
 * The CLI's target: which machine and which shell the next command runs in (docs/features/cli.md, Decision 1).
 * Pure rules only — the daemon owns the machines, numbers, target and shell (desktop:ensureConsole and friends);
 * these read what it said and what the user typed.
 */

/** The two shells the entry offers. `ps-bash` is bash syntax transpiled by PsBash onto the same runspace. */
export type ConsoleShell = 'pwsh' | 'ps-bash';

export const SHELL_NAMES: Record<ConsoleShell, { title: string; detail: string }> = {
  pwsh: { title: 'pwsh', detail: 'PowerShell' },
  'ps-bash': { title: 'ps-bash', detail: 'bash syntax, run by PowerShell (PsBash)' }
};

/** One of the CLI's machines, as the daemon numbered it. `processId` is absent for the home machine. */
export interface ConsoleHost {
  hostKey: string;
  number: number;
  processId?: string | null;
  closed?: boolean;
}

/** The CLI's settings as its row carries them (`console` on the CLI's process row). */
export interface ConsoleSettings {
  hosts: ConsoleHost[];
  target?: string | null;
  shell?: ConsoleShell | null;
}

/** A machine the entry can name, with the label the window shows for it. */
export interface ConsoleMachine {
  hostKey: string;
  number: number;
  label: string;
  /** The machine shell's process row (absent for home). */
  processId?: string;
  home: boolean;
}

export function isShell(v: unknown): v is ConsoleShell {
  return v === 'pwsh' || v === 'ps-bash';
}

/** The CLI's open machines, in number order (the dialog's and the header's order). */
export function openHosts(settings: ConsoleSettings | null | undefined): ConsoleHost[] {
  return (settings?.hosts ?? []).filter((h) => !h.closed).sort((a, b) => a.number - b.number);
}

/**
 * A label for the target button: at most `max` characters, middle-ellipsized so the distinguishing END survives
 * (`client-…site-b`). Short labels pass unchanged.
 */
export function buttonLabel(label: string, max = 14): string {
  const chars = [...label];
  if (chars.length <= max) return label;
  const keep = max - 1;
  const head = Math.ceil(keep / 2);
  const tail = keep - head;
  return chars.slice(0, head).join('') + '…' + chars.slice(chars.length - tail).join('');
}

/**
 * The button text of every machine: its label, ellipsized, with its number added when two distinct machines would
 * otherwise render the same (`build · 2`).
 */
export function displayLabels(machines: ConsoleMachine[], max = 14): Map<string, string> {
  const shown = new Map(machines.map((m) => [m.hostKey, buttonLabel(m.label, max)]));
  const counts = new Map<string, number>();
  for (const text of shown.values()) counts.set(text, (counts.get(text) ?? 0) + 1);
  for (const m of machines) {
    const text = shown.get(m.hostKey)!;
    if ((counts.get(text) ?? 0) > 1) shown.set(m.hostKey, `${text} · ${m.number}`);
  }
  return shown;
}

/**
 * What a typed line says about a one-shot machine (`@buildhost3 cmd`). Read only at the very start of the line:
 *
 * - `none`: the line does not start with a machine token (also `@(`, `@{`, `@'`, and `@"…"` not followed by a
 *   space: PowerShell arrays, hashtables, here-strings and splatting are never a machine).
 * - `pending`: `@bu` with no terminator yet; nothing happens on its own (a completion ghost may be offered).
 * - `token`: a complete token. `name` is the label as typed (quotes removed), or `number` for `@2`; `rest` is the
 *   command after the token's single separating space.
 */
export type OneShot =
  | { kind: 'none' }
  | { kind: 'pending'; partial: string }
  | { kind: 'token'; name: string; number?: number; tokenLength: number; rest: string };

/** Characters that end an unquoted machine name. */
const TERMINATORS = new Set([' ', '\t', ';', '|', '&', '(', ')', '{', '}', '"', "'", '<', '>']);

export function parseOneShot(line: string): OneShot {
  if (!line.startsWith('@')) return { kind: 'none' };
  const second = line[1];
  if (second === undefined) return { kind: 'pending', partial: '' };
  if (second === '(' || second === '{' || second === "'") return { kind: 'none' };
  if (second === '"') {
    const close = line.indexOf('"', 2);
    if (close < 0) return { kind: 'none' };
    // `@"…"` is a machine only when a space follows the closing quote (otherwise it is a here-string or a string).
    if (line[close + 1] !== ' ') return { kind: 'none' };
    const name = line.slice(2, close);
    if (!name.trim()) return { kind: 'none' };
    return { kind: 'token', name, tokenLength: close + 2, rest: line.slice(close + 2) };
  }
  let end = 1;
  while (end < line.length && !TERMINATORS.has(line[end])) end++;
  const name = line.slice(1, end);
  if (end >= line.length) return name ? { kind: 'pending', partial: name } : { kind: 'none' };
  // Only a space (or tab) ends a machine token; `@x|…` or `@x;…` is not one.
  if (line[end] !== ' ' && line[end] !== '\t') return { kind: 'none' };
  if (!name) return { kind: 'none' };
  const number = /^[1-9][0-9]*$/.test(name) ? Number(name) : undefined;
  return { kind: 'token', name, ...(number !== undefined ? { number } : {}), tokenLength: end + 1, rest: line.slice(end + 1) };
}

/** Which machine a token names: one, none, or several (a label shared by two machines asks which). */
export type MachineMatch =
  | { kind: 'one'; machine: ConsoleMachine }
  | { kind: 'none' }
  | { kind: 'ambiguous'; machines: ConsoleMachine[] };

/**
 * Resolves a one-shot token against the CLI's machines, then the other known machines: `@2` by number, otherwise the
 * label case-insensitively.
 */
export function matchMachine(token: { name: string; number?: number }, mine: ConsoleMachine[], others: ConsoleMachine[] = []): MachineMatch {
  if (token.number !== undefined) {
    const m = mine.find((x) => x.number === token.number);
    return m ? { kind: 'one', machine: m } : { kind: 'none' };
  }
  const wanted = token.name.toLowerCase();
  for (const pool of [mine, others]) {
    const hits = pool.filter((m) => m.label.toLowerCase() === wanted);
    if (hits.length === 1) return { kind: 'one', machine: hits[0] };
    if (hits.length > 1) return { kind: 'ambiguous', machines: hits };
  }
  return { kind: 'none' };
}

/** A completion for `@bu…` from two characters: the first machine whose label starts with it. */
export function completeMachine(partial: string, machines: ConsoleMachine[]): string | null {
  if (partial.length < 2) return null;
  const p = partial.toLowerCase();
  const hit = machines.find((m) => m.label.toLowerCase().startsWith(p) && m.label.length > partial.length);
  if (!hit) return null;
  return /[\s;|&(){}"'<>]/.test(hit.label) ? null : hit.label.slice(partial.length);
}

/** The machine a dialog number key or `Ctrl+Alt+N` names; only the first nine have one. */
export function machineByNumber(machines: ConsoleMachine[], n: number): ConsoleMachine | undefined {
  return machines.find((m) => m.number === n);
}

/**
 * Filtering the dialog's machine list: digits jump to a number only while the filter is EMPTY; once a letter is
 * typed, digits are filter text, so `buildhost3` and `Ubuntu-24.04` filter as expected.
 */
export function digitJumps(filter: string, key: string): boolean {
  return filter === '' && /^[1-9]$/.test(key);
}

export function filterMachines<T extends { label: string }>(machines: T[], filter: string): T[] {
  const f = filter.trim().toLowerCase();
  return f ? machines.filter((m) => m.label.toLowerCase().includes(f)) : machines;
}
