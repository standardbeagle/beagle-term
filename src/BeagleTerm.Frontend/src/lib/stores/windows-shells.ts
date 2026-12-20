/** The hosts whose Windows shells the "New session" picker offers (windows-shells.ts), and the tile a choice opens. */
import { desktopStore } from './desktop.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { hostLabelOf } from '$lib/utils/host-name';
import { shellHosts, type ShellChoice, type ShellHost } from '$lib/utils/windows-shells';

export function connectedShellHosts(): ShellHost[] {
  return shellHosts(sessionManagerStore.sessionManagers.values(), (m) => {
    const key = m.connectionKey;
    return key ? hostLabelOf(key) : (m.connectionUri ?? '');
  }).map((h) => ({ ...h, cwd: sessionManagerStore.getCwd(h.sessionManagerId) ?? h.cwd }));
}

export function openWindowsShell(desktopId: string, choice: ShellChoice): void {
  desktopStore.createPtyProcess(desktopId, choice.command, [], undefined, {
    name: choice.title,
    byUser: true,
    source: { kind: choice.host.kind, uri: choice.host.uri },
    ...(choice.host.cwd ? { cwd: choice.host.cwd } : {})
  });
}
