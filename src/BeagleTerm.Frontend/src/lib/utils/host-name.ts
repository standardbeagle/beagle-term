/**
 * The host-name rule, on its own so that stores which must not reach `rpc.ts` (interruptions,
 * host recovery) can name a host the same way the rail does. `connection-summary.ts` re-exports it.
 */
import { hostRename } from '$lib/stores/host-names.svelte';

/** The local daemon's connection key (mirrors `LOCAL_CONNECTION_KEY`, which lives behind rpc). */
const LOCAL_CONNECTION_KEY = 'local';

/**
 * The host as a person names it — THE host-name rule; every surface ends here.
 *
 * 1. The user's own name for it (`hostNames.rename`, persisted).
 * 2. "This PC" for the local daemon.
 * 3. For an SSH key (`user@box:22`), the host part: the SSH-config alias when the user connected
 *    by one, which is what they typed. The backend's label is the resolved HostName, so an alias
 *    for a Tailscale address used to print as `100.64.0.10`. (An address in the key gives way to
 *    a label that is a name.)
 * 4. The backend's label (a WSL distro, a container).
 * 5. "WSL" for the default distro, else the key.
 */
export function hostLabelOf(key: string, label?: string | null): string {
  const renamed = hostRename(key);
  if (renamed) return renamed;
  if (key === LOCAL_CONNECTION_KEY) return 'This PC';
  const ssh = key.match(/^[^@]*@(.+?)(?::\d+)?$/);
  // Of the key's host and the label, the one that is a NAME: an address is the last resort.
  if (ssh) return isAddress(ssh[1]) && label && !isAddress(label) ? label : ssh[1];
  if (label) return label;
  if (key === 'default') return 'WSL';
  return key;
}

/** An IPv4 or bracketed/bare IPv6 literal, which names a host only when nothing else does. */
function isAddress(host: string): boolean {
  return /^\d{1,3}(\.\d{1,3}){3}$/.test(host) || /^\[?[0-9a-f:]+\]?$/i.test(host) && host.includes(':');
}
