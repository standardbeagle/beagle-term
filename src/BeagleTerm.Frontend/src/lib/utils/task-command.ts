import { parseCommandLine } from './command-line';

/** What `/task` asks for: a title, an optional base ref, and the worker command to open in the worktree. */
export interface TaskCommand {
  title: string;
  /** Null means "the branch the main checkout is on". */
  base: string | null;
  /** argv of the worker; the default is an agent, since a task is isolation for one. */
  command: string;
  args: string[];
  /**
   * The worker's command line as typed (after `--`), for the host to expand (`launch.ts`): the
   * tokens above have lost which words were quoted, and `~`, `$VAR` and globs depend on it.
   */
  line: string;
}

export const DEFAULT_TASK_COMMAND = 'claude';

export const TASK_USAGE = 'Usage: /task <title> [--base <ref>] [-- <command> [args...]]';

/**
 * Parses `/task <title words> [--base ref] [-- cmd args]`. Returns null for anything that is not
 * `/task`, and a string for a `/task` that cannot run (so the caller can show the usage).
 *
 * Everything before `--` is the title (minus `--base`); everything after is the worker's argv,
 * tokenised as `/x` is. A `--base` value that looks like an option is refused here as well as in
 * the daemon: it is cheaper to say so before a round trip.
 */
export function parseTaskCommand(input: string): TaskCommand | string | null {
  const trimmed = input.trim();
  if (trimmed !== '/task' && !/^\/task\s/.test(trimmed)) return null;

  const tokens = parseCommandLine(trimmed.slice('/task'.length).trim());
  const split = tokens.indexOf('--');
  const head = split < 0 ? tokens : tokens.slice(0, split);
  const worker = split < 0 ? [] : tokens.slice(split + 1);

  let base: string | null = null;
  const words: string[] = [];
  for (let i = 0; i < head.length; i++) {
    if (head[i] === '--base') {
      const value = head[++i];
      if (!value || value.startsWith('-')) return TASK_USAGE;
      base = value;
    } else {
      words.push(head[i]);
    }
  }
  const title = words.join(' ').trim();
  if (!title) return TASK_USAGE;
  if (split >= 0 && worker.length === 0) return TASK_USAGE;

  if (worker.length === 0) return { title, base, command: DEFAULT_TASK_COMMAND, args: [], line: DEFAULT_TASK_COMMAND };
  // The raw text after the first standalone `--` (the tokenizer found one, so the text has one).
  const rest = trimmed.slice('/task'.length);
  const at = rest.search(/(^|\s)--(\s|$)/);
  const line = at < 0 ? worker.join(' ') : rest.slice(at).replace(/^\s*--\s*/, '');
  return { title, base, command: worker[0], args: worker.slice(1), line };
}
