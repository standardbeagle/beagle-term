/**
 * History follows the target (docs/features/cli.md, Decision 1): ↑/↓ recall only the effective target's commands,
 * and Ctrl+R searches every machine's, each marked with its machine. Read from the CLI's own list, which is one feed
 * across its machines (each row knows its machine).
 */
import type { Execution } from '../types/terminal';
import type { ConsoleMachine } from './console-target';

/** The commands the CLI ran on `hostKey`, oldest first, without repeats of the one before. */
export function targetHistory(executions: readonly Execution[], hostKey: string): string[] {
  const out: string[] = [];
  for (const e of executions) {
    if (e.hostKey !== hostKey || !e.command.trim()) continue;
    if (out.at(-1) !== e.command) out.push(e.command);
  }
  return out;
}

/** Every machine's commands, newest first, deduplicated per machine, filtered by `filter` (a substring). */
export function historyAcrossMachines(
  executions: readonly Execution[], machines: readonly ConsoleMachine[], filter: string
): { command: string; machine: string; hostKey: string }[] {
  const home = machines.find((m) => m.home);
  const f = filter.trim().toLowerCase();
  const seen = new Set<string>();
  const out: { command: string; machine: string; hostKey: string }[] = [];
  for (let i = executions.length - 1; i >= 0; i--) {
    const e = executions[i];
    const hostKey = e.hostKey ?? home?.hostKey ?? 'local';
    const key = `${hostKey}\u0000${e.command}`;
    if (!e.command.trim() || seen.has(key) || (f && !e.command.toLowerCase().includes(f))) continue;
    seen.add(key);
    out.push({ command: e.command, hostKey, machine: machines.find((m) => m.hostKey === hostKey)?.label ?? hostKey });
  }
  return out;
}
