/**
 * The "Connect to a host" box: what the backend's `connections:resolve` answered about the text
 * typed, and the few things the picker derives from that answer for display. The reading of the
 * text itself is the backend's (`HostInputResolver`) — nothing here parses a host, so what the box
 * shows is what the connect uses.
 */
import type { ConnectionProfile } from '$lib/types';

/** `connections:resolve`'s reply. */
export interface HostResolution {
  input?: string;
  /** Why the text cannot be connected to; absent when it can. */
  error?: string | null;
  kind?: 'workspace' | 'wsl' | 'psremote' | 'mosh' | null;
  uri?: string | null;
  host?: string | null;
  user?: string | null;
  userIsDefault?: boolean;
  port?: number;
  portIsDefault?: boolean;
  alias?: string | null;
  match?: 'alias' | 'hostname' | 'none' | 'uri';
  suggestedName?: string | null;
}

export function isConnectable(r: HostResolution | null | undefined): r is HostResolution & { uri: string } {
  return !!r && !r.error && typeof r.uri === 'string' && r.uri.length > 0;
}

/** One line saying what Enter will connect to: `beagle@10.0.0.7:2222`. */
export function resolutionTarget(r: HostResolution): string {
  if (r.kind === 'wsl' || r.kind === 'psremote') return r.uri ?? '';
  const scheme = r.kind === 'mosh' ? 'mosh://' : '';
  const host = r.host && r.host.includes(':') ? `[${r.host}]` : r.host ?? '';
  const port = r.port && r.port !== 22 ? `:${r.port}` : '';
  return `${scheme}${r.user ? `${r.user}@` : ''}${host}${port}`;
}

/** Where the answer came from, in words: the Host block it goes through, or that there is none. */
export function resolutionSource(r: HostResolution): string {
  switch (r.match) {
    case 'alias':
      return `~/.ssh/config Host ${r.alias}`;
    case 'hostname':
      return `matches ~/.ssh/config Host ${r.alias}`;
    case 'uri':
      return r.kind === 'wsl' ? 'WSL distro' : 'PowerShell remoting';
    default:
      return 'not in ~/.ssh/config';
  }
}

/**
 * Said only when nobody chose the user: ssh, too, would log in with this computer's user name,
 * and on a new box that is often not the account that exists there (root, ubuntu, pi).
 */
export function defaultUserNote(r: HostResolution): string | null {
  if ((r.kind !== 'workspace' && r.kind !== 'mosh') || !r.userIsDefault || !r.user) return null;
  return `as ${r.user}, your user name here; type name@${r.alias ?? r.host ?? 'host'} to log in as someone else`;
}

/** The profile "Save…" opens the editor with: named by the alias or the host, connected the same way. */
export function draftFromResolution(r: HostResolution): Partial<ConnectionProfile> | null {
  if (!isConnectable(r)) return null;
  if (r.kind === 'wsl') {
    const distro = r.host ?? '';
    return { name: distro || 'WSL', transportKind: 'wsl', distro };
  }
  if (r.kind !== 'workspace') return null;
  return {
    name: r.suggestedName ?? r.alias ?? r.host ?? '',
    transportKind: 'ssh',
    // An alias goes in the hostname field: the backend resolves it through ~/.ssh/config.
    hostname: r.alias ?? r.host ?? '',
    port: r.port ?? 22,
    // A user nobody chose is left out, so the profile keeps following the block / local default.
    username: r.userIsDefault ? undefined : r.user ?? undefined,
    authMethod: 'agent'
  };
}

/** The display name a typed connect's tab gets. */
export function tabName(r: HostResolution): string {
  return r.alias ?? r.suggestedName ?? r.host ?? r.uri ?? '';
}

/**
 * Whether text typed into the empty desktop's command box is plainly a host and not a command:
 * `user@host`, an IPv4 address, or `host:port`. A bare word could be either, so it is left to
 * the command line (an alias already shows up there as a listed connection).
 */
export function looksLikeHost(text: string): boolean {
  const t = text.trim();
  if (!t || /\s/.test(t)) return false;
  if (/^[^@\s]+@[^@\s]+$/.test(t)) return true;
  if (/^\d{1,3}(\.\d{1,3}){3}(:\d{1,5})?$/.test(t)) return true;
  if (/^\[[0-9a-fA-F:.]+\](:\d{1,5})?$/.test(t)) return true;
  return /^[A-Za-z0-9][A-Za-z0-9.-]*\.[A-Za-z0-9.-]+:\d{1,5}$/.test(t);
}
