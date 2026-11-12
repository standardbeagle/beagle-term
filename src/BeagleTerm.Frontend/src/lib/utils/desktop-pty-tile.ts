/**
 * A desktop-level PTY tile's command line.
 *
 * A tile is a desktop PROCESS whose whole content is one terminal. What it runs is recorded on the
 * desktop process as `command` + `args` (argv, persisted as a list), and every path that starts or
 * re-starts the tile's terminal reads it through {@link tileArgv}, so creation, reattach and a
 * restart after a daemon restart cannot disagree about what the tile runs.
 */
import { parseCommandLine, stripShellPrefix } from './command-line';

/** The fields of a desktop process that say what a tile runs. */
export interface TileCommandSource {
  command?: string | null;
  args?: readonly string[] | null;
}

/** What to spawn: `command` undefined means the host's default shell (as bare `/x`). */
export interface TileArgv {
  command: string | undefined;
  args: string[];
}

/**
 * The argv a tile runs.
 *
 * Recorded args win and are used verbatim. A record written before args were persisted has only a
 * command, which some older paths stored as a whole `/x ...` line; that legacy form is the one
 * place a split is still done, because there is nothing better to go on — with the tokenizer `/x`
 * itself uses, so `/x claude --append-system-prompt 'be terse'` keeps its quoted argument whole.
 */
export function tileArgv(tile: TileCommandSource): TileArgv {
  const command = tile.command?.trim() || undefined;
  if (tile.args) return { command, args: [...tile.args] };

  // Legacy fallback: no args recorded.
  const line = stripShellPrefix(command ?? '');
  const parts = line.length > 0 ? parseCommandLine(line) : [];
  return { command: parts[0], args: parts.slice(1) };
}

/** A readable label for a tile's terminal block: the command line as the user would type it. */
export function tileLabel(argv: TileArgv): string {
  return [argv.command, ...argv.args].filter((p) => p && p.length > 0).join(' ') || '(shell)';
}

/**
 * Parses `/tile [command] [args...]`, the producer of desktop-level PTY tiles.
 *
 * Tokenized exactly as `/x` is (the shared {@link parseCommandLine}), so quoting means the same
 * thing in both. A bare `/tile` leaves the command undefined — the host's default shell, as bare
 * `/x`. Returns null for anything that is not `/tile`.
 */
export function parseTileCommand(input: string): TileArgv | null {
  const trimmed = input.trim();
  if (trimmed !== '/tile' && !/^\/tile\s/.test(trimmed)) return null;
  const parts = parseCommandLine(trimmed.slice('/tile'.length).trim());
  return { command: parts[0], args: parts.slice(1) };
}
