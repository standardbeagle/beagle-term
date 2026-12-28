/**
 * Where a line typed at the prompt runs: one machine's shell, and the folder that shell is in. Everything started from
 * the prompt reads it here, a typed command and `/claude`, `/acp`, `/x`, `/edit` or `/upload` alike, so what starts is
 * where the prompt says (docs/features/cli.md, "One place"). Pass the target captured at the keypress.
 */
import { desktopStore } from './desktop.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { hostLabelOf } from '$lib/utils/host-name';
import type { ExecutionTarget } from './execution-actions.svelte';
import type { DesktopProcess } from '$lib/types/desktop';

export interface PromptPlace {
  /** The tab the line was typed in: where what it starts is shown. Not where it runs. */
  process: DesktopProcess | undefined;
  /** The shell it runs in. Undefined: that machine is not connected, and nothing stands in for it. */
  sessionManagerId: string | undefined;
  /** The old session id of that shell. Only a tab's own shell has one. */
  sessionId: string | undefined;
  /** The process that shell is: whose files it opens. */
  ownerProcessId: string | undefined;
  /** The folder the shell is in, when it has said. */
  cwd: string | undefined;
  /** The WSL distro it is on, for what names one. */
  host: string | undefined;
}

export function promptPlace(target: ExecutionTarget | null | undefined): PromptPlace {
  const process = target ? desktopStore.resolveExecutionTarget(target) : undefined;
  const shell = target?.shell;
  const sessionManagerId = shell ? shell.sessionManagerId : process?.sessionManagerId;
  const sm = sessionManagerId ? sessionManagerStore.getSessionManager(sessionManagerId) : undefined;
  return {
    process,
    sessionManagerId,
    sessionId: shell ? undefined : process?.sessionId ?? undefined,
    ownerProcessId: shell ? shell.processId : process?.id,
    cwd: sessionManagerId ? sessionManagerStore.getCwd(sessionManagerId) ?? undefined : undefined,
    host: sm?.connectionKind === 'wsl' ? sm.connectionUri ?? undefined : undefined
  };
}

/** Why nothing can start at `target` yet, or null when it can. */
export function placeNotReady(target: ExecutionTarget | null | undefined): string | null {
  const shell = target?.shell;
  if (!shell || shell.sessionManagerId) return null;
  return `Not started: ${hostLabelOf(shell.hostKey)} is not connected yet. Run it again when it is.`;
}
