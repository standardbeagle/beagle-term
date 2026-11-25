/**
 * Asks the host that owns a session for the help of the command under the caret
 * (`sm:command-help` → daemon `sm.commandHelp`). Asked at typing rate, so every call takes an
 * AbortSignal: the caller supersedes the previous one, and an abort travels to the daemon and
 * stops its pipeline (DispatchOrdering.IsCancellable). The daemon caches help per command
 * definition, so a repeat ask is a parse plus one `Get-Command`.
 *
 * Never throws: a busy runspace, a dropped transport or an unknown command all mean the same
 * thing to a popup — nothing to show.
 */
import { tryRequest } from '$lib/stores/rpc';
import type { CommandHelpAtCursor } from '$lib/types/command-help';

export async function fetchCommandHelp(
  sessionManagerId: string | undefined,
  input: string,
  cursorPosition: number,
  signal?: AbortSignal,
): Promise<CommandHelpAtCursor | null> {
  if (!input.trim()) return null;
  const outcome = await tryRequest<CommandHelpAtCursor>(
    'sm:command-help',
    { sessionManagerId, input, cursorPosition },
    { signal, timeoutMs: 10_000 },
  );
  if (!outcome.ok) return null;
  return outcome.value?.command ? outcome.value : null;
}
