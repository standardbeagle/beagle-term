/**
 * "Install it for me": the command a host needs, in a terminal the user watches. It runs only after
 * a question that shows the exact command, on a new desktop of this computer, so `sudo` can ask for
 * a password there and nothing changes on the host unseen.
 */
import { desktopStore } from '$lib/stores/desktop.svelte';

export function installQuestion(label: string, command: string): string {
  return `Run this on ${label}?\n\n${command}\n\nIt opens in a new terminal, which may ask for your password on ${label}.`;
}

/** Returns whether a terminal was opened. */
export function installOnHost(
  label: string,
  command: string | null | undefined,
  terminal: readonly string[] | null | undefined,
  ask: (message: string) => boolean = (m) => window.confirm(m)
): boolean {
  if (!command || !terminal?.length || !ask(installQuestion(label, command))) return false;
  const desktopId = desktopStore.createDesktop(`Set up ${label}`);
  const [program, ...args] = terminal;
  desktopStore.createPtyProcess(desktopId, program, args, undefined, { name: `Set up ${label}` });
  return true;
}
