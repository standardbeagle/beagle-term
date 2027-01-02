/** What `/x`, `/claude`, `/acp` and `/edit` ask for, read off the typed line. */
import { parseAcpCommand } from '$lib/utils/acp-command';
import { parseClaudeCommand, type ResumeWanted } from '$lib/utils/claude-command';
import { parseCommandLine } from '$lib/utils/command-line';
import { parsePathArguments } from '$lib/utils/path-arguments';

// PTY command types for different modes
export type PtyCommandType = 'shell' | 'claude' | 'acp' | 'edit';

export interface ParsedPtyCommand {
  type: PtyCommandType;
  command?: string;
  args: string[];
  label?: string; // Display label for the PTY header
  initialPrompt?: string; // For /claude (and Ctrl+H's /acp chat)
  host?: string; // Remote host URI for /ssh, /docker, /wsl
  cwd?: string; // `--cwd <path>` for /claude and /acp, as typed (the host resolves it)
  cwdError?: string; // Why a `--cwd` could not be read
  addDirs?: string[]; // `/claude --add-dir <path>`, as typed (the host resolves them)
  resume?: ResumeWanted; // `/claude --resume` or `--continue`: the resume list, not a new chat; `/acp --resume`: a chat that opens its list
  refused?: string; // `/claude` with an option it does not know
}

export interface PtyRequestEvent {
  type: PtyCommandType;
  command?: string;
  args: string[];
  label?: string;
  initialPrompt?: string;
  host?: string;
  psSessionId?: string;
  sessionManagerId?: string;
  ownerProcessId?: string;
  /** A directory on the session's host the agent starts in (`--cwd`, resolved by the host). */
  cwd?: string;
  /** The resume list instead of a new chat. */
  resume?: ResumeWanted;
}

/**
 * Parse PTY-related slash commands.
 * /x           -> shell mode (default shell)
 * /x htop      -> shell mode with command
 * /claude      -> Claude CLI interactive mode
 * /claude -v   -> Claude CLI with verbose flag
 * /edit file   -> Edit file with $EDITOR or nano
 */
export function parsePtyCommand(input: string): ParsedPtyCommand | null {
  const trimmed = input.trim();

  // /x command - shell mode
  if (trimmed === '/x' || trimmed.match(/^\/x\s/)) {
    const afterCmd = trimmed.startsWith('/x ') ? trimmed.slice(3).trim() : '';
    const parts = afterCmd ? parseCommandLine(afterCmd) : [];
    return {
      type: 'shell',
      command: parts[0],
      args: parts.slice(1),
      label: parts[0] || '(shell)'
    };
  }

  // /claude command - Claude CLI interactive mode
  // Text after /claude becomes the initial prompt, not CLI args
  const claude = parseClaudeCommand(trimmed);
  if (claude) {
    // `/claude --cwd <path> [prompt]`, or `/claude <folder> [prompt]`: the agent starts there instead of the session's
    // directory (§6.3); a relative folder is the session's, and one that does not exist is an error.
    return {
      type: 'claude',
      command: 'claude',
      args: claude.kind === 'error' ? [] : claude.args ?? [],
      ...(claude.kind !== 'error' && claude.addDirs ? { addDirs: claude.addDirs } : {}),
      initialPrompt: claude.kind === 'chat' ? claude.prompt : undefined,
      label: 'Claude CLI',
      ...(claude.kind === 'error' ? { refused: claude.message } : claude.cwd ? { cwd: claude.cwd } : {}),
      ...(claude.kind === 'resume' ? { resume: claude.what } : {})
    };
  }

  // /acp <name> - an Agent Client Protocol agent named on the line (acp-command.ts). The host resolves the name
  // through its agent registry (copilot -> `--acp --stdio`, cursor -> `agent acp`, …) and runs an unknown name as
  // that CLI; arguments typed after it pass through verbatim. `/acp --cwd <path> <name>` starts it there instead
  // of the session's directory (§6.3). Bare `/acp` never gets here: it asks the host first (startBareAcp) and
  // opens the picker.
  const acp = parseAcpCommand(trimmed);
  if (acp?.kind === 'named') {
    return {
      type: 'acp',
      command: acp.command,
      args: acp.args,
      label: acp.label,
      ...(acp.cwd ? { cwd: acp.cwd } : {}),
      ...(acp.cwdError ? { cwdError: acp.cwdError } : {}),
      ...(acp.resume ? { resume: {} } : {})
    };
  }

  // /edit command - launch editor
  if (trimmed === '/edit' || trimmed.match(/^\/edit\s/)) {
    const afterCmd = trimmed.startsWith('/edit ') ? trimmed.slice(6).trim() : '';
    // Paths, not a command line: `C:\Users\me\a.txt` keeps its backslashes (path-arguments.ts).
    const read = afterCmd ? parsePathArguments(afterCmd) : null;
    const parts = read?.ok ? read.paths.filter((p) => p !== '') : [];

    if (parts.length === 0) {
      // No file specified - show error (handled in execute)
      return {
        type: 'edit',
        command: undefined,
        args: [],
        label: 'Editor'
      };
    }

    // Use $EDITOR, nano, vim, or vi (in that order)
    // The actual editor resolution happens on the backend
    return {
      type: 'edit',
      command: undefined, // Backend will resolve editor
      args: parts, // File path(s) to edit
      label: `Edit: ${parts[0]}`
    };
  }

  // /wsl and /workspace are handled in executeSessionCommand (PowerShell via workspace server)
  // Only PTY-specific commands remain here

  return null;
}
