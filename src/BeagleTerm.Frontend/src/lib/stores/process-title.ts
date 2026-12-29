/**
 * A process's display name, resolved against the stores. A terminal the daemon has named (`TerminalNaming`,
 * docs/design/terminal-names.md) is called by THAT name, here and therefore on every surface that calls this (the
 * dock, the picker, the overview, kill and close confirmations, the status bar); the rest follow the one naming rule
 * (`processDisplayName`), except that a desktop's console is always "Console": its host's connection key and label, so a tile named after its host follows the host's
 * current name — renames included. Components call this instead of reading `process.name`.
 */
import type { DesktopProcess } from '$lib/types/desktop';
import { processConnectionKey } from '$lib/stores/connection.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { processActivity } from '$lib/stores/process-activity.svelte';
import { processDisplayName } from '$lib/utils/process-name';
import { CONSOLE_NAME } from '$lib/utils/console-face';

/** The daemon's name for a terminal process, when it has given one. */
export function daemonTerminalName(p: Pick<DesktopProcess, 'type' | 'daemonProcessId'>): string | undefined {
  if (p.type !== 'pty' || !p.daemonProcessId) return undefined;
  return processActivity.nameOf(p.daemonProcessId)?.name;
}

export function processTitle(p: DesktopProcess): string {
  if (p.cliRole === 'cli') return CONSOLE_NAME;
  const named = daemonTerminalName(p);
  if (named) return named;
  const key = processConnectionKey(p);
  const sm = p.sessionManagerId ? sessionManagerStore.getSessionManager(p.sessionManagerId) : undefined;
  return processDisplayName(p, { key, label: sm?.hostLabel ?? null });
}
