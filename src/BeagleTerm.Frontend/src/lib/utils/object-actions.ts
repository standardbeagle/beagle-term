import type { ObjectActionDef, ObjectData } from '$lib/types';

/**
 * Row actions of an object listing: turning a backend action definition plus a row into
 * something to run, and finding the session the listing came from to run it on.
 */

/**
 * One PowerShell single-quoted literal. Nothing inside one is evaluated — no `$(...)`, no
 * variables, no backtick escapes — and a quote is written by doubling it. PowerShell also closes
 * a single-quoted string on the typographic quotes (U+2018, U+2019, U+201A, U+201B), so those
 * are doubled too; a file named `a’; calc; ’` would otherwise end the literal.
 */
export function quotePowerShellLiteral(value: string): string {
  return `'${value.replace(/['\u2018\u2019\u201A\u201B]/g, (quote) => quote + quote)}'`;
}

export type ActionCommand = { ok: true; command: string } | { ok: false; reason: string };

/**
 * The command an `execute` action runs for a row: the action's fixed text, then each named
 * property as a literal argument.
 *
 * Row data — a file name, a branch name, a service name — is never spliced into command text.
 * It used to be: `Invoke-Item "{FullName}"` with the path substituted between the quotes, so
 * clicking Open on a file named `$(...)` evaluated the expression. A definition that still
 * carries a `{Placeholder}` (a session server older than this build) is refused rather than
 * substituted the old way.
 */
export function buildActionCommand(action: ObjectActionDef, obj: ObjectData): ActionCommand {
  const head = action.value.trim();
  if (!head) return { ok: false, reason: 'This action has no command.' };
  if (/\{\w+\}/.test(head)) {
    return {
      ok: false,
      reason: 'This action comes from an older session server that builds its command from the row\'s text. Reconnect the session to update it.'
    };
  }

  const args: string[] = [];
  for (const name of action.arguments ?? []) {
    const raw = obj.properties?.[name];
    const scalar = typeof raw === 'string' || typeof raw === 'number' || typeof raw === 'boolean';
    if (!scalar || String(raw) === '') return { ok: false, reason: `This row has no ${name}.` };
    args.push(quotePowerShellLiteral(String(raw)));
  }
  return { ok: true, command: [head, ...args].join(' ') };
}

/**
 * Resolves `{PropertyName}` placeholders for an action whose value is USED, not run — a path to
 * open in an overlay, text for the clipboard.
 */
export function resolveActionValue(template: string, obj: ObjectData): string {
  return template.replace(/\{(\w+)\}/g, (_, key) => {
    const val = obj.properties?.[key];
    return val != null ? String(val) : obj.displayName ?? '';
  });
}

interface ProcessLike { id: string; sessionManagerId?: string }
interface DesktopLike { id: string; processes: ProcessLike[] }

/**
 * The process that holds session manager `sessionManagerId` — on `preferredDesktopId` first, as
 * the same host can be open on several desktops. Null when no process holds it any more: the
 * session that produced a listing has gone, and its rows' actions have nowhere to run.
 */
export function findSessionProcess(
  desktops: readonly DesktopLike[],
  preferredDesktopId: string | null | undefined,
  sessionManagerId: string
): { desktopId: string; processId: string } | null {
  const ordered = [...desktops].sort(
    (a, b) => Number(b.id === preferredDesktopId) - Number(a.id === preferredDesktopId)
  );
  for (const desktop of ordered) {
    const proc = desktop.processes.find((p) => p.sessionManagerId === sessionManagerId);
    if (proc) return { desktopId: desktop.id, processId: proc.id };
  }
  return null;
}

/** The process id of a process row, whichever shape produced it (`Get-Process`, `ps`). */
export function processIdOf(obj: ObjectData): number | null {
  const raw = obj.properties?.Id ?? obj.properties?.ProcessId ?? obj.properties?.PID;
  const pid = typeof raw === 'number' ? raw : parseInt(String(raw), 10);
  return Number.isInteger(pid) && pid >= 0 ? pid : null;
}
