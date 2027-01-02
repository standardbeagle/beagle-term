import { desktopStore } from '$lib/stores/desktop.svelte';
import { openPageOnHost } from '$lib/stores/console-add';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { cliOf } from '$lib/stores/console.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { connectionKindFromString } from '$lib/utils/connection';

/**
 * A page opened with `?auto-session`: it starts with a console (`?auto-session`), or on the host its value names
 * (`?auto-session=ssh://host`). Call during component initialization.
 */
export function startAutoSession(): { asked: boolean } {
  const autoSessionUri = typeof window !== 'undefined'
    ? new URLSearchParams(window.location.search).get('auto-session')
    : null;
  let autoSessionDone = false;
  if (autoSessionUri !== null) {
    $effect(() => {
      if (autoSessionDone) return;
      const did = desktopStore.activeDesktopId;
      if (did) {
        autoSessionDone = true;
        if (!autoSessionUri) {
          // One console per desktop (docs/features/cli.md): a desktop that has its console uses it instead of growing
          // a second shell beside it. Only a desktop with no console gets one.
          // With `?auto-session` the layout is not restored (no reconnects), so the console is connected here.
          const cli = cliOf(desktopStore.desktops.find((d) => d.id === did));
          if (!cli) {
            desktopStore.createPowerShellProcess(did);
          } else {
            // The front stays where the page left it (a reload keeps the tab the user had in front); the console is
            // only connected, so it is ready whenever it is in front.
            // One that cannot be connected says why and offers a retry, as after any restore.
            if (!cli.sessionManagerId) void desktopStore.rebindProcess(cli.id);
          }
        } else {
          // Derive the kind from the URI's own scheme through the shared helper, rather than
          // re-deciding it here. This used to map wsl:// to wsl and EVERYTHING else to ssh, so
          // `workspace://` and `docker://` both arrived labelled ssh — and `docker://` has
          // no session server (SmConnectHandler refuses it), so it can never produce a session at all.
          const scheme = /^([a-z]+):\/\//i.exec(autoSessionUri)?.[1]?.toLowerCase() ?? 'local';

          // An UNRECOGNISED scheme is refused, not quietly turned into a local shell.
          // connectionKindFromString maps anything it does not know to 'local', which is right
          // for its other callers (they pass a kind from a known list) and wrong for a URI
          // scheme: `ftp://host` would open a shell on THIS machine while naming a remote one.
          // That is the same silent degradation the ssh:// scheme is on record for, and the
          // failure it produces is the worst kind — commands run somewhere the user did not ask
          // for, with the address they typed still on screen.
          const KNOWN_SCHEMES = ['local', 'wsl', 'ssh', 'workspace', 'mosh', 'docker'];
          if (!KNOWN_SCHEMES.includes(scheme)) {
            notificationStore.showToast(
              'Could not open session',
              `${autoSessionUri}: unsupported connection scheme '${scheme}://'`,
              'error',
              { demand: 'Decide' }
            );
            return;
          }

          const kind = connectionKindFromString(scheme);

          // The host's own desktop, in front from the first frame as a "Connecting..." stub, so nothing typed
          // meanwhile runs on the session the restored layout had in front.
          if (kind !== 'local') {
            openPageOnHost(did, kind, autoSessionUri);
            return;
          }

          // Mint the process id up front so it can be the session key, exactly as the local
          // path does: this tab owns its own runspace and reattaches to it across a reload.
          // Connecting without a key joined whatever session already existed on that host.
          const pid = crypto.randomUUID();
          sessionManagerStore.createSessionManager(kind, autoSessionUri, undefined, pid).then((result) => {
            // The desktop was closed while the connect was out: createPowerShellProcess would
            // return without adding anything, leaving the new session running for nobody.
            if (!desktopStore.desktops.some((d) => d.id === did)) {
              sessionManagerStore.disconnect(result.sessionManagerId);
              return;
            }
            desktopStore.createPowerShellProcess(did, result.sessionManagerId, pid);
          }).catch((err: unknown) => {
            // Never silent. The backend answers a bad target immediately and precisely —
            // `docker://` returns "No bridge manager available for docker connections" in 9ms
            // — and swallowing it left the user back at the picker with no idea why nothing
            // happened, which is indistinguishable from the app ignoring them.
            const message = err instanceof Error ? err.message : String(err);
            notificationStore.showToast(
              'Could not open session',
              `${autoSessionUri}: ${message}`,
              'error',
              { demand: 'Decide' }
            );
          });
        }
      }
    });
  }
  return { asked: autoSessionUri !== null };
}
