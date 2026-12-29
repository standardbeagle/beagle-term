/**
 * What the lists and headers say of a desktop's console beside its name: the machine its next command runs on, and
 * whether that machine is still being connected. Only the daemon's `cli` row is one (`cliRole`): an extra shell, or a
 * machine added to the console, is not.
 */
import type { DesktopProcess } from '$lib/types/desktop';
import { consoleStore } from './console.svelte';

export function isConsole(process: DesktopProcess | undefined | null): boolean {
  return process?.cliRole === 'cli';
}

/** The machine a console points at: its connection key and the name the window shows for it. */
export function consoleMachine(process: DesktopProcess): { hostKey: string; label: string } | undefined {
  return consoleStore.targetOf(process);
}

export function consoleConnecting(process: DesktopProcess): boolean {
  return process.state !== 'exited' && consoleStore.statusOf(consoleStore.targetOf(process), process) === 'connecting';
}
