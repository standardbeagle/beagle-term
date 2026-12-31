/** What the panels beside a desktop (files, ports, modules) read: the machine and folder of the process in front. */
import type { DesktopProcess } from '$lib/types/desktop';
import { consoleStore } from './console.svelte';
import { environmentStore } from './environment.svelte';
import { daemonFolderOf } from './process-identity';
import { sessionManagerStore } from './session-manager.svelte';

/**
 * The session a panel beside a desktop reads (files, ports, modules): that of the machine a console's next command runs
 * on, else the process's own. None while that machine is not connected, never another machine's.
 */
export function panelSession(process: DesktopProcess | undefined): string | undefined {
  const elsewhere = consoleStore.shellAt(process);
  return elsewhere ? elsewhere.sessionManagerId : process?.sessionManagerId;
}

/**
 * The folder the file tree shows, on the machine of `panelSession`. A console's comes from that session alone: another
 * one's would be a path on the wrong machine. A terminal's is where its own daemon saw it (none after ssh to another host).
 */
export function panelFolder(process: DesktopProcess | undefined): string | undefined {
  if (process?.type === 'pty') return daemonFolderOf(process);
  if (process?.type !== 'powershell') return undefined;
  const elsewhere = consoleStore.shellAt(process);
  return elsewhere ? sessionManagerStore.getCwd(elsewhere.sessionManagerId) : environmentStore.getSessionInfo(process.sessionId)?.cwd;
}
