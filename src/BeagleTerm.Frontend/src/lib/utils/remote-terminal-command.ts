/**
 * `/ssh` and `/docker`: what each starts, as the argv of an ordinary terminal on the tab's host.
 *
 * They are the `ssh` and `docker` clients themselves. They used to carry a separate "host" beside an
 * empty command, and when terminals moved to `process:spawn` nothing read it: `/ssh box` opened a
 * shell on the tab's own host under the heading "/ssh box", and `/ssh box cmd` ran `cmd` there. An
 * argv cannot lose its host that way, and no shell on this side ever reads it. The target comes after
 * `--`, so neither it nor what follows can be taken for an option. If the client is missing the spawn
 * fails: the program is always named, and only an EMPTY one means "the default shell".
 */
import { parseCommandLine } from './command-line';

export interface RemoteTerminal {
  command: 'ssh' | 'docker';
  args: string[];
}
export type RemoteTerminalResult = RemoteTerminal | { error: string };

export const SSH_USAGE = 'Usage: /ssh [ssh options] <user@host> [command]';
export const DOCKER_USAGE = 'Usage: /docker [exec options] <container> [command]';

/** ssh(1)'s options: the ones that take a value, and the ones that do not. */
const SSH_VALUED = 'BbcDEeFIiJLlmOoPpQRSWw';
const SSH_FLAGS = '46AaCfGgKkMNnqsTtVvXxYy';

/** The container's own bash when it has one; every image with a shell at all has sh. */
const CONTAINER_SHELL = ['sh', '-c', 'command -v bash >/dev/null 2>&1 && exec bash || exec sh'];

interface Split {
  options: string[];
  target: string;
  /** Index of the target in the words. */
  at: number;
}

/** Splits ssh's words into its options, its target and the rest; null when there is no usable target. */
function splitSsh(words: readonly string[]): Split | null {
  let i = 0;
  while (i < words.length && words[i].startsWith('-') && words[i] !== '-') {
    if (words[i] === '--') {
      i++;
      break;
    }
    let valued = false;
    for (const [n, letter] of [...words[i].slice(1)].entries()) {
      if (SSH_VALUED.includes(letter)) {
        valued = n === words[i].length - 2; // `-p 22`; `-p22` carries its own
        break;
      }
      if (!SSH_FLAGS.includes(letter)) return null;
    }
    i += valued ? 2 : 1;
  }
  return targetAt(words, i);
}

const DOCKER_VALUED = new Set(['-e', '--env', '--env-file', '-u', '--user', '-w', '--workdir', '--detach-keys']);
const DOCKER_FLAGS = new Set(['-i', '-t', '-it', '-ti', '--interactive', '--tty', '--privileged']);

function splitDocker(words: readonly string[]): Split | null {
  let i = 0;
  while (i < words.length && words[i].startsWith('-')) {
    if (words[i] === '--') {
      i++;
      break;
    }
    const name = words[i].split('=')[0];
    if (DOCKER_VALUED.has(name)) i += words[i].includes('=') ? 1 : 2;
    else if (DOCKER_FLAGS.has(name)) i++;
    else return null;
  }
  return targetAt(words, i);
}

function targetAt(words: readonly string[], at: number): Split | null {
  const target = words[at];
  if (!target || target.startsWith('-')) return null;
  return { options: words.slice(0, at).filter((w) => w !== '--'), target, at };
}

function sshTerminal(rest: string): RemoteTerminalResult {
  const words = parseCommandLine(rest);
  const split = splitSsh(words);
  if (!split) return { error: SSH_USAGE };

  let { target } = split;
  const scheme = /^([a-z][a-z0-9+.-]*):\/\//i.exec(target)?.[1].toLowerCase();
  if (scheme === 'workspace') target = `ssh://${target.slice('workspace://'.length)}`;
  else if (scheme && scheme !== 'ssh') return { error: `/ssh cannot open ${scheme}:// addresses. ${SSH_USAGE}` };

  // The command goes as typed, in one piece: ssh hands it to the far shell, which reads the quotes.
  const typed = split.at === 0 ? /^\s*([^\s'"\\]+)\s+([\s\S]*\S)\s*$/.exec(rest) : null;
  const command = typed ? typed[2] : words.slice(split.at + 1).join(' ');
  return { command: 'ssh', args: ['-t', ...split.options, '--', target, ...(command ? [command] : [])] };
}

function dockerTerminal(rest: string): RemoteTerminalResult {
  const words = parseCommandLine(rest);
  const split = splitDocker(words);
  if (!split) return { error: DOCKER_USAGE };
  const command = words.slice(split.at + 1);
  return {
    command: 'docker',
    args: ['exec', '-it', ...split.options, '--', split.target, ...(command.length ? command : CONTAINER_SHELL)]
  };
}

/** The terminal a line opens, when it is one of these commands; null for any other line. */
export function remoteTerminalCommand(line: string): RemoteTerminalResult | null {
  const m = /^\/(ssh|docker)(?:\s+([\s\S]*))?$/.exec(line.trim());
  if (!m) return null;
  return m[1] === 'ssh' ? sshTerminal(m[2] ?? '') : dockerTerminal(m[2] ?? '');
}

/**
 * Where a terminal's program takes the user, read off its argv: `prod` for `ssh -t -- me@prod`, the
 * container for `docker exec`. A block's header names this, not the host the client runs on. Read from
 * the argv because that is what ran: it is right for `/ssh`, `/x ssh prod` and a restored terminal alike.
 */
export function remoteTargetOf(command: string | undefined, args: readonly string[] | undefined): { name: string; full: string } | null {
  const program = command?.split(/[\\/]/).pop()?.toLowerCase().replace(/\.exe$/, '');
  if (program === 'ssh') {
    const target = splitSsh(args ?? [])?.target;
    if (!target) return null;
    const host = target.replace(/^ssh:\/\//i, '').replace(/^[^@]*@/, '').replace(/:\d+\/?$/, '');
    return { name: host, full: target };
  }
  if (program === 'docker' && args?.[0] === 'exec') {
    const target = splitDocker(args.slice(1))?.target;
    return target ? { name: target, full: target } : null;
  }
  return null;
}
