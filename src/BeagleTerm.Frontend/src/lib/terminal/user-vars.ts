/**
 * iTerm2/WezTerm user variables (`OSC 1337 ; SetUserVar=<name>=<base64 value> ST`) — DISPLAY ONLY.
 *
 * The daemon parses them from the terminal stream (OscSignals.cs), keeps a bounded per-process map
 * (UserVarMap: 32 names, 64-char names, 256-char values, control and bidi characters stripped) and
 * sends it with the process's activity (`process:activity` → `userVars`). It outlives the window, so a
 * reload or a second window sees what the shell integration said without the program saying it again;
 * a parser here could only ever see what this page happened to receive. This module just renders what
 * the daemon sent, re-sanitized defensively: nothing here runs, opens or links anything.
 *
 * Program notifications and progress (OSC 9, 9;4, 777, 99) are likewise the daemon's
 * (`process:activity` / `process:notify`).
 */

export const MAX_USER_VARS = 32;
export const MAX_USER_VAR_NAME = 64;
export const MAX_USER_VAR_VALUE = 256;

const NAME = /^[A-Za-z_][A-Za-z0-9_.-]*$/;
// C0, DEL, C1, and the bidi marks and embedding/override/isolate controls that can make text read backwards.
// eslint-disable-next-line no-control-regex
const UNSAFE = /[\u0000-\u001f\u007f-\u009f‎‏؜‪-‮⁦-⁩]/g;

/** Strips characters that could forge or hide text, and clamps the length. */
export function sanitizeTerminalText(text: string, max: number): string {
  const clean = text.replace(UNSAFE, '').trim();
  return clean.length > max ? clean.slice(0, max) : clean;
}

/**
 * The user variables a wire payload carries, checked and bounded, or undefined when there are none.
 * The daemon already did this; a page must not trust that a payload came from a current daemon.
 */
export function readUserVars(raw: unknown): Record<string, string> | undefined {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return undefined;
  const out: Record<string, string> = {};
  let n = 0;
  for (const [name, value] of Object.entries(raw as Record<string, unknown>)) {
    if (n >= MAX_USER_VARS) break;
    if (typeof value !== 'string' || name.length > MAX_USER_VAR_NAME || !NAME.test(name)) continue;
    const clean = sanitizeTerminalText(value, MAX_USER_VAR_VALUE);
    if (!clean) continue;
    out[name] = clean;
    n++;
  }
  return n > 0 ? out : undefined;
}

/** Two variable sets say the same thing. */
export function sameUserVars(a?: Record<string, string>, b?: Record<string, string>): boolean {
  if (a === b) return true;
  const ak = a ? Object.keys(a) : [];
  const bk = b ? Object.keys(b) : [];
  if (ak.length !== bk.length) return false;
  return ak.every((k) => b![k] === a![k]);
}

/** `name: value` lines for a tooltip, sorted by name, at most `max` of them. */
export function formatUserVars(vars: Record<string, string> | undefined, max = 12): string[] {
  if (!vars) return [];
  const names = Object.keys(vars).sort();
  const lines = names.slice(0, max).map((k) => `${k}: ${vars[k]}`);
  if (names.length > max) lines.push(`… ${names.length - max} more`);
  return lines;
}
