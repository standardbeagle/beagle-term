/**
 * How a typed line that needs a terminal gets one. Whether it does is the host's to say, in the same `sm:exec` (`routePty`);
 * a line sent without a handler is never asked about and runs inside the shell session, where a program has no terminal of
 * its own: no identity, none of what a terminal's environment gives an agent, and the session waits until it ends.
 */
import { desktopStore } from './desktop.svelte';
import { promptPlace } from './prompt-place';
import { parseCommandLine } from '$lib/utils/command-line';
import type { ExecutionTarget, PtyRouteHandler } from './execution-actions.svelte';

/** Opens a terminal block for `command` on the tab it was typed in, at the place the prompt names. Null when that tab is gone. */
export function openInlineTerminal(
  command: string,
  params: { command?: string; args: string[]; psSessionId?: string; attachSessionId?: string; cwd?: string },
  target: ExecutionTarget
): string | null {
  const place = promptPlace(target);
  return desktopStore.createPtyExecutionOn(target, command, {
    ...params,
    psSessionId: params.psSessionId ?? place.sessionId,
    sessionManagerId: place.sessionManagerId
  });
}

/**
 * How a command the host routed to a terminal (`sm:exec:routed`) is opened: inline, on the tab it was typed into. The route can
 * be decided behind a running command (up to 30s), so this acts on that tab and never on whichever is in front by then.
 *
 * It starts what the command RESOLVES to: an alias or wrapper function exists only inside the PowerShell runspace, and a
 * terminal runs the program with no shell to expand it. The label keeps the user's own text. `argv` is the host's expansion
 * (`~`, `$VAR`, globs too); the line's own words only for a daemon too old to send one, or a line that needs a shell.
 */
export function ptyRouteFor(command: string, target: ExecutionTarget): PtyRouteHandler {
  return (resolvedCommand, argv) => {
    const [executable, ...args] = argv && argv.length > 0 ? argv : parseCommandLine(resolvedCommand ?? command);
    return openInlineTerminal(command, { command: executable, args }, target);
  };
}

/** Runs a line typed before its tab had a shell (the start page's box), as the command bar would have. */
export function runTypedLine(target: ExecutionTarget, command: string): boolean {
  return desktopStore.executeOn(target, command, true, undefined, ptyRouteFor(command, target));
}
