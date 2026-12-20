/**
 * History follows the target (docs/features/cli.md, Decision 1): ↑/↓ recall only the effective target's commands.
 * Read from the CLI's own list, which is one feed across its machines (each row knows its machine). Searching
 * (↑ with text typed, Ctrl+R) asks the target's session instead (history-search.ts).
 */
import type { Execution } from '../types/terminal';

/** The commands the CLI ran on `hostKey`, oldest first, without repeats of the one before. */
export function targetHistory(executions: readonly Execution[], hostKey: string): string[] {
  const out: string[] = [];
  for (const e of executions) {
    if (e.hostKey !== hostKey || !e.command.trim()) continue;
    if (out.at(-1) !== e.command) out.push(e.command);
  }
  return out;
}
