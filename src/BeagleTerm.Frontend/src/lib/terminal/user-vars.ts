/**
 * iTerm2/WezTerm user variables: `OSC 1337 ; SetUserVar=<name>=<base64 value> ST`. Shell
 * integrations (wezterm's, starship's, many dotfiles) publish the current program, git branch or
 * hostname this way for the terminal to show.
 *
 * Kept per terminal, bounded, and treated as untrusted program output: the name must look like an
 * identifier, the value is decoded, stripped of control and bidi-override characters and clamped,
 * and nothing here ever runs, opens or links anything — it is data for whoever displays it. Only
 * `SetUserVar` is claimed; every other 1337 sub-command (an inline image's `File=`, which the image
 * addon draws) is left to the next handler.
 *
 * Program notifications and progress (OSC 9, 9;4, 777, 99) are NOT handled in the frontend: the
 * daemon reads them from the same stream (OscSignals.cs → `process:activity` / `process:notify`)
 * and that one path drives the dock card's progress bar and attention. A second reader here would
 * raise every notification twice and lose the daemon's bounds and its survival across reloads.
 */

export const MAX_USER_VARS = 32;
export const MAX_USER_VAR_NAME = 64;
export const MAX_USER_VAR_VALUE = 1024;
/** Longest payload looked at; base64 of the value cap with room for the name. */
export const MAX_USER_VAR_PAYLOAD = 4096;

const NAME = /^[A-Za-z_][A-Za-z0-9_.-]*$/;
// C0, DEL, C1, and the bidi embedding/override/isolate controls that can make text read backwards.
// eslint-disable-next-line no-control-regex
const UNSAFE = /[\u0000-\u001f\u007f-\u009f‎‏‪-‮⁦-⁩]/g;

/** Strips characters that could forge or hide text, and clamps the length. */
export function sanitizeTerminalText(text: string, max: number): string {
  const clean = text.replace(UNSAFE, '').trim();
  return clean.length > max ? clean.slice(0, max) : clean;
}

export interface UserVar {
  name: string;
  value: string;
}

/**
 * The user variable an OSC 1337 payload (after `1337;`) sets, or null when it is not a
 * well-formed SetUserVar. An empty value is a valid unset.
 */
export function parseSetUserVar(data: string): UserVar | null {
  if (data.length > MAX_USER_VAR_PAYLOAD || !data.startsWith('SetUserVar=')) return null;
  const rest = data.slice('SetUserVar='.length);
  const eq = rest.indexOf('=');
  if (eq <= 0) return null;
  const name = rest.slice(0, eq);
  if (name.length > MAX_USER_VAR_NAME || !NAME.test(name)) return null;
  const encoded = rest.slice(eq + 1);
  let value: string;
  try {
    const bytes = Uint8Array.from(atob(encoded), (c) => c.charCodeAt(0));
    value = new TextDecoder('utf-8', { fatal: true }).decode(bytes);
  } catch {
    return null; // not base64, or not UTF-8
  }
  return { name, value: sanitizeTerminalText(value, MAX_USER_VAR_VALUE) };
}

/**
 * One terminal's variables. A new name past the cap is refused rather than evicting an older one:
 * a program cannot push out what the shell integration set by spraying names.
 */
export function createUserVars() {
  const vars = new Map<string, string>();
  return {
    /** Applies a set (or an unset, for an empty value). True if anything changed. */
    apply(v: UserVar): boolean {
      if (v.value === '') return vars.delete(v.name);
      if (!vars.has(v.name) && vars.size >= MAX_USER_VARS) return false;
      if (vars.get(v.name) === v.value) return false;
      vars.set(v.name, v.value);
      return true;
    },
    get: (name: string) => vars.get(name),
    snapshot: (): Record<string, string> => Object.fromEntries(vars),
    clear: () => vars.clear()
  };
}
