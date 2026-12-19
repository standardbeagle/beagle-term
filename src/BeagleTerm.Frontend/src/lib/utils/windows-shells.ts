/**
 * The Windows shells a connected WSL host can open (`shell:list`, docs/features/windows-shells.md), as rows of the
 * "New session" picker. The host's daemon decides everything — what is installed, whose shell it would be, what is
 * refused and why — and this only lays the answer out. A row's `command` (`windows:pwsh`) is what a tile runs; the
 * daemon resolves it again at every start, a restart's included.
 */
import type { ConnectionKind } from '$lib/types/session-models';

export interface WindowsShell {
  command: string;
  name: string;
  /** The terminal's name: the shell, Windows, and the computer. */
  title: string;
  available: boolean;
  message?: string | null;
  fix?: string | null;
}

/** `shell:list`'s reply. `windows` is absent on a host that is not WSL. */
export interface ShellListing {
  windows?: {
    computer?: string | null;
    elevated?: boolean | null;
    message?: string | null;
    fix?: string | null;
    shells?: WindowsShell[];
  } | null;
}

/** A connected host to ask, through one of its session managers. */
export interface ShellHost {
  sessionManagerId: string;
  kind: ConnectionKind;
  uri: string;
  /** The host as the app names it. */
  label: string;
  /** Where the user is working on it: the folder a shell opens in. */
  cwd?: string;
}

/** What a picker row starts. */
export interface ShellChoice {
  command: string;
  title: string;
  host: ShellHost;
}

export interface ShellRow {
  kind: 'windows';
  name: string;
  /** Beside the name: the distro it runs through, or why it cannot be opened. */
  detail: string;
  disabled: boolean;
  shell: ShellChoice;
}

interface HostManager {
  id: string;
  connectionKind: ConnectionKind;
  connectionUri: string | null;
  connectionKey?: string;
  state: string;
  cwd?: string;
}

/** The connected hosts that could be WSL, each once: `wsl://`, or a session server reached over SSH. */
export function shellHosts(managers: Iterable<HostManager>, labelOf: (m: HostManager) => string): ShellHost[] {
  const seen = new Map<string, ShellHost>();
  for (const m of managers) {
    if (m.state !== 'connected' || !m.connectionUri || (m.connectionKind !== 'wsl' && m.connectionKind !== 'ssh')) continue;
    const key = m.connectionKey ?? m.connectionUri;
    if (!seen.has(key)) {
      seen.set(key, { sessionManagerId: m.id, kind: m.connectionKind, uri: m.connectionUri, label: labelOf(m), ...(m.cwd ? { cwd: m.cwd } : {}) });
    }
  }
  return [...seen.values()];
}

/** The connections with each host's shells right after its own row; shells of a host that has no row go last. */
export function withShells<C extends { uri?: string }>(connections: readonly C[], shells: Readonly<Record<string, readonly C[]>>): C[] {
  const placed = new Set<string>();
  const out = connections.flatMap((c) => {
    if (!c.uri || !shells[c.uri] || placed.has(c.uri)) return [c];
    placed.add(c.uri);
    return [c, ...shells[c.uri]];
  });
  return [...out, ...Object.keys(shells).filter((uri) => !placed.has(uri)).flatMap((uri) => shells[uri])];
}

const sentence = (...parts: (string | null | undefined)[]) => parts.filter(Boolean).join(' ');

/**
 * One host's rows and, when none of its shells can be opened for one shared reason, that reason once instead of a
 * dead row per shell.
 */
export function shellRows(host: ShellHost, listing: ShellListing): { rows: ShellRow[]; notice: string | null } {
  const windows = listing.windows;
  if (!windows) return { rows: [], notice: null };
  if (windows.message) {
    return { rows: [], notice: `Windows shells on ${windows.computer ?? host.label}: ${sentence(windows.message, windows.fix)}` };
  }
  return {
    notice: null,
    rows: (windows.shells ?? []).map((s) => ({
      kind: 'windows' as const,
      name: s.title,
      detail: s.available ? `through ${host.label}` : sentence(s.message, s.fix),
      disabled: !s.available,
      shell: { command: s.command, title: s.title, host }
    }))
  };
}
