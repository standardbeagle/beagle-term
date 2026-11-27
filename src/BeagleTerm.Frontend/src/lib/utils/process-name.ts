/**
 * What a process tile is called. The one rule every list that names a process reads (rail,
 * Inbox, dock cards, the process picker, the desktop overview, attention).
 *
 * A remote shell tab used to be named by copying its host at the moment it opened —
 * `uriHost(uri)`, so `beagle@buildhost2:22`, or the bare alias, or "Remote" — and that copy was saved
 * with the layout. The tab then disagreed with the rail's host name, and renaming the host could
 * never reach it. A name that is only the host's is now not a name at all: such a tile shows its
 * host's CURRENT name (`hostLabelOf`, renames included). A name the user gave the tile, or any
 * name that is not just the host, is kept as it is.
 */
import { hostLabelOf } from './host-name';
import { uriHost } from './source';

export interface NamedProcess {
  name: string;
  type?: string;
  source?: { kind?: string; uri?: string | null } | null;
}

/** The host part of `user@host:22` (or of a bare `host:22`), for comparing names to hosts. */
function hostPart(s: string): string {
  return s.replace(/^[^@]*@/, '').replace(/:\d+$/, '').toLowerCase();
}

/**
 * Whether `name` says nothing but which host the process runs on: empty, "Remote", or the
 * host itself in any of the spellings the page has written (`u@h:22`, `u@h`, `h`, the URI's
 * rest, the backend's key or label).
 */
export function isHostOnlyName(name: string, hostKey: string, hostLabel?: string | null, uri?: string | null): boolean {
  const n = name.trim();
  if (!n || n === 'Remote') return true;
  const candidates = [hostKey, hostLabel ?? '', uri ? uriHost(uri) : ''].filter(Boolean);
  const mine = hostPart(n);
  return candidates.some((c) => hostPart(c) === mine);
}

/**
 * The name to print for a process on the given host. Local processes, and any process whose
 * name is more than its host, keep their own name.
 */
export function processDisplayName(p: NamedProcess, host: { key: string; label?: string | null }): string {
  if (host.key === 'local' || p.type !== 'powershell') return p.name;
  return isHostOnlyName(p.name, host.key, host.label, p.source?.uri) ? hostLabelOf(host.key, host.label) : p.name;
}
