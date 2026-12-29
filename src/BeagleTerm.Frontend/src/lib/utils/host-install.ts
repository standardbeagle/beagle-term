/**
 * "Install it for me": the command a host needs, in a terminal the user watches. It runs only after
 * a question that shows the exact command, on a new desktop of this computer, so `sudo` can ask for
 * a password there and nothing changes on the host unseen.
 */
import { desktopStore } from '$lib/stores/desktop.svelte';
import type { HostSetup } from '$lib/stores/connection.svelte';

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

/** The user's own `ssh` to a host, as a terminal of THIS computer on a desktop of its own: nothing is sent to the host. */
export function openPlainSsh(label: string, terminal: readonly string[]): void {
  const [program, ...args] = terminal;
  desktopStore.createPtyProcess(desktopStore.createDesktop(label), program, args, undefined, { name: label });
}

/** Where Mosh can't be had: the same host as an ordinary SSH connection, on a desktop of its own. */
export function openOverSsh(label: string, sshUri: string): void {
  desktopStore.createAndConnectProcess(desktopStore.createDesktop(label), 'ssh', sshUri, label, { byUser: true });
}

/**
 * What works on a Windows computer, on a desktop of its own: its login shell through `ssh`, as a terminal of THIS
 * computer (so closing the window does not end it), or a PowerShell remoting session.
 */
export function openWindowsHost(how: 'ssh' | 'psremote', label: string, setup: Pick<HostSetup, 'terminal' | 'psRemoteUri'>): void {
  if (how === 'ssh' && setup.terminal?.length) {
    openPlainSsh(label, setup.terminal);
  } else if (how === 'psremote' && setup.psRemoteUri) {
    desktopStore.createAndConnectProcess(desktopStore.createDesktop(label), 'psremote', setup.psRemoteUri, label, { byUser: true });
  }
}
