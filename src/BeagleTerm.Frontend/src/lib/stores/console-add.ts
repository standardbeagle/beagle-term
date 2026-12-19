/**
 * Adding a machine to the CURRENT desktop's console (docs/features/cli.md, Decision 7): the Connection picker, `/wsl`,
 * `/workspace` and the target dialog's *Other machines* all take this path. The machine's shell joins the desktop's
 * CLI, becomes its target, and connects in the background; its connecting / failed / cancelled states live on the
 * target button and the dialog's row, never on a tab.
 *
 * Programmatic paths that NAME a new desktop on a host (`?auto-session`, `beaglectl desktop new --host`, a host
 * row's "New desktop on …") keep making that desktop; they do not come here.
 */
import { desktopStore } from './desktop.svelte';
import { cliOf, consoleStore, type ConsoleRefusal, type MachineConnectHooks, type OtherMachine } from './console.svelte';
import type { DesktopProcess } from '../types/desktop';

/** The active desktop's CLI, when it can take machines (its daemon has console ops and has answered). */
export function activeConsoleCli(): DesktopProcess | undefined {
  const desktop = desktopStore.desktops.find((d) => d.id === desktopStore.activeDesktopId);
  const cli = cliOf(desktop);
  if (!cli || consoleStore.isUnsupported(cli.id) || !consoleStore.settingsOf(cli.id)) return undefined;
  return cli;
}

/**
 * Adds `other` to the active desktop's console and targets it. Null when there is no console that can take it (no
 * desktop, or an older daemon): the caller keeps its old path (a connected tab). Otherwise the daemon's answer —
 * the machine's key, or its refusal.
 */
export function addToActiveConsole(
  other: OtherMachine,
  opts: MachineConnectHooks = {}
): Promise<{ hostKey: string } | ConsoleRefusal> | null {
  const cli = activeConsoleCli();
  if (!cli) return null;
  return consoleStore.addMachine(cli, other, opts);
}
