/**
 * The start page's words for what the session server found (`start.found`, docs/features/start-page.md). The server decides
 * what is listed and in what order; this only says it.
 */

export type StartSourceState = 'pending' | 'found' | 'nothing' | 'failed' | 'timedOut';

export interface StartSource {
  id: string;
  state: StartSourceState;
  reason?: string | null;
  truncated?: boolean;
}

/** One thing to start with: a computer (`uri`) or a line for the command bar (`command`). */
export interface StartEntry {
  id: string;
  source: string;
  name: string;
  version?: string | null;
  address?: string | null;
  uri?: string | null;
  command?: string | null;
}

export interface StartFound {
  runId: string;
  revision: number;
  /** The rows keep their places from here on; a new one joins at the end. */
  settled: boolean;
  /** Nothing is still being read. */
  complete: boolean;
  sources: StartSource[];
  entries: StartEntry[];
}

export interface StartNote {
  source: string;
  text: string;
  retry: boolean;
}

const SOURCE_NAMES: Record<string, string> = {
  powershell: 'PowerShell',
  wsl: 'WSL',
  ssh: 'SSH hosts',
  agents: 'coding agents'
};

const nameOf = (source: string): string => SOURCE_NAMES[source] ?? source;
const capital = (text: string): string => text.charAt(0).toUpperCase() + text.slice(1);

/** What a source has to say for itself; null when its rows say it all, or it is not worth a line. */
export function noteFor(source: StartSource): StartNote | null {
  const say = (text: string, retry = false): StartNote => ({ source: source.id, text, retry });
  switch (source.state) {
    case 'pending': return say(`Checking ${nameOf(source.id)}...`);
    case 'timedOut': return say(`${capital(nameOf(source.id))} did not answer in time.`, true);
    case 'failed': return say(`${capital(nameOf(source.id))} could not be read.`, true);
    case 'nothing':
      if (source.id === 'wsl' && source.reason === 'no-distro')
        return say('No WSL distro is installed. You can use Windows folders now, and distros appear here once you install them.');
      if (source.id === 'agents')
        return say('No coding agents found. BeagleTerm works with claude, codex, gemini, and others once installed, and installs none itself.');
      return null;
    case 'found':
      return source.truncated ? say(`More ${nameOf(source.id)} were found than are listed here.`) : null;
    default: return null;
  }
}

/** The faint text after a row's name. */
export function detailOf(entry: StartEntry): string {
  switch (entry.source) {
    case 'wsl': return 'WSL';
    case 'ssh': return entry.address ? `SSH · ${entry.address}` : 'SSH';
    case 'agents': return 'installed';
    default: return entry.version ?? '';
  }
}

/** The mark in front of a row. */
export function markOf(entry: StartEntry): string {
  switch (entry.source) {
    case 'powershell': return 'PS';
    case 'wsl': return 'WSL';
    case 'ssh': return 'SSH';
    default: return 'AI';
  }
}

/** The line that starts an entry from a command bar: the one a person would type for it. */
export function lineFor(entry: StartEntry): string {
  if (entry.command) return entry.command;
  const [scheme, address = ''] = (entry.uri ?? '').split('://');
  return `${scheme === 'wsl' ? '/wsl' : '/workspace'} ${address}`;
}
