/**
 * What the lists and headers say of a desktop's console beside its name: the machine its next command runs on, and
 * whether that machine is connected. Only the daemon's `cli` row is one (`cliRole`): a machine's shell, or a
 * machine added to the console, is not.
 */
import type { DesktopProcess } from '$lib/types/desktop';
import type { ConsoleMachine } from '$lib/utils/console-target';
import { consoleStore, type ShellStatus } from './console.svelte';

export function isConsole(process: DesktopProcess | undefined | null): boolean {
  return process?.cliRole === 'cli';
}

/** The machine a console points at: its connection key and the name the window shows for it. */
export function consoleMachine(process: DesktopProcess): ConsoleMachine | undefined {
  return consoleStore.targetOf(process);
}

/** Whether that machine is connected. An ended console says only that it ended. */
export function consoleLink(process: DesktopProcess): ShellStatus {
  return process.state === 'exited' ? 'ready' : consoleStore.statusOf(consoleStore.targetOf(process), process);
}

/** The same in the words of a list's state line; null when it is connected. */
export function consoleLinkWord(process: DesktopProcess): string | null {
  const link = consoleLink(process);
  return link === 'ready' ? null : link === 'connecting' ? 'connecting' : 'not connected';
}
