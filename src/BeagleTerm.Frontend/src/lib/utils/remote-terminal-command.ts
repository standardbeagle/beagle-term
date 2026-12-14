/**
 * `/ssh` and `/docker`: what each starts, as the argv of an ordinary terminal on the tab's host.
 *
 * They are the `ssh` and `docker` clients themselves. They used to carry a separate "host" beside an
 * empty command, and when terminals moved to `process:spawn` nothing read it: `/ssh box` opened a
 * shell on THIS computer under the heading "/ssh box", and `/ssh box cmd` ran `cmd` here. An argv
 * cannot lose its host that way: if the client is missing or the host refuses, the terminal says so.
 */
import { parseCommandLine } from './command-line';

export type RemoteTerminal = { command: string; args: string[] } | { error: string };

export const SSH_USAGE = 'Usage: /ssh <user@host> [command]';
export const DOCKER_USAGE = 'Usage: /docker <container> [command]';

/** The container's own bash when it has one; every image with a shell at all has sh. */
const CONTAINER_SHELL = ['sh', '-c', 'command -v bash >/dev/null 2>&1 && exec bash || exec sh'];

/** @param rest the line after `/ssh`. */
export function sshTerminal(rest: string): RemoteTerminal {
  const words = parseCommandLine(rest);
  if (words.length === 0 || !words[0]) return { error: SSH_USAGE };

  // `/ssh -p 2222 box`: the options are ssh's own, and so is the order they are read in.
  if (words[0].startsWith('-')) return { command: 'ssh', args: ['-t', ...words] };

  let target = words[0];
  const scheme = /^([a-z][a-z0-9+.-]*):\/\//i.exec(target)?.[1].toLowerCase();
  if (scheme === 'workspace') target = `ssh://${target.slice('workspace://'.length)}`;
  else if (scheme && scheme !== 'ssh') return { error: `/ssh cannot open ${scheme}:// addresses. ${SSH_USAGE}` };

  // The command goes as typed, in one piece: ssh hands it to the far shell, which reads the quotes.
  const typed = /^\s*([^\s'"\\]+)\s+([\s\S]*\S)\s*$/.exec(rest);
  const command = typed ? typed[2] : words.slice(1).join(' ');
  return { command: 'ssh', args: ['-t', target, ...(command ? [command] : [])] };
}

/** @param rest the line after `/docker`. */
export function dockerTerminal(rest: string): RemoteTerminal {
  const words = parseCommandLine(rest);
  if (words.length === 0 || !words[0]) return { error: DOCKER_USAGE };
  if (words[0].startsWith('-')) return { command: 'docker', args: ['exec', '-it', ...words] };
  const [container, ...command] = words;
  return { command: 'docker', args: ['exec', '-it', container, ...(command.length ? command : CONTAINER_SHELL)] };
}

/** The terminal a line opens, when it is one of these commands; null for any other line. */
export function remoteTerminalCommand(line: string): RemoteTerminal | null {
  const m = /^\/(ssh|docker)(?:\s+([\s\S]*))?$/.exec(line.trim());
  if (!m) return null;
  return m[1] === 'ssh' ? sshTerminal(m[2] ?? '') : dockerTerminal(m[2] ?? '');
}
