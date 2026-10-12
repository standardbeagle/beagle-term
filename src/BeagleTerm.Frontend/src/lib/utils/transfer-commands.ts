/**
 * Parse transfer slash commands (/download, /upload, /sync) into
 * typed message payloads ready to send to the backend.
 */

export interface TransferDownloadPayload {
  type: 'transfer:download';
  path: string;
  localPath?: string;
  sessionId?: string;
}

export interface TransferUploadPayload {
  type: 'transfer:upload';
  localPath: string;
  remotePath?: string;
  sessionId?: string;
}

/** A whole directory tree, moved by the session transport's own means (`ITreeUploader`). */
export interface TransferUploadTreePayload {
  type: 'transfer:uploadTree';
  localPaths: string[];
  targetDir: string;
  sessionManagerId?: string;
  sessionId?: string;
}

export type TransferCommandResult =
  | { ok: true; payload: TransferDownloadPayload | TransferUploadPayload | TransferUploadTreePayload }
  | { ok: false; error: string };

/** What a transfer command needs to know about the session it was typed into. */
export interface TransferCommandContext {
  sessionManagerId?: string;
  /** The session's working directory on its host — the default remote target. */
  cwd?: string;
}

const SYNC_USAGE = 'Usage: /sync up <local-folder> [remote-dir]';

/**
 * Splits a command line into arguments, keeping a quoted path whole.
 *
 * Double or single quotes group (and may sit mid-word: `C:\"My Files"\a.txt`); outside quotes a
 * backslash before a space keeps that space (`/tmp/my\ file`). Every other backslash is literal,
 * because these are Windows paths as often as not — `C:\Users\me` must survive untouched, which
 * rules out shell-style escaping. A name containing one kind of quote goes inside the other kind.
 *
 * Returns `null` for an unterminated quote: guessing where it was meant to end would send the
 * transfer to a path the user did not type.
 */
export function tokenizeTransferCommand(command: string): string[] | null {
  const tokens: string[] = [];
  let current = '';
  let started = false;
  let quote: '"' | "'" | null = null;

  for (let i = 0; i < command.length; i++) {
    const ch = command[i];
    if (quote) {
      if (ch === quote) quote = null;
      else current += ch;
    } else if (ch === '"' || ch === "'") {
      quote = ch;
      started = true; // "" is an argument, an empty one
    } else if (ch === '\\' && command[i + 1] === ' ') {
      current += ' ';
      started = true;
      i++;
    } else if (/\s/.test(ch)) {
      if (started) tokens.push(current);
      current = '';
      started = false;
    } else {
      current += ch;
      started = true;
    }
  }

  if (quote) return null;
  if (started) tokens.push(current);
  return tokens;
}

/**
 * Parse a transfer slash command string into a backend message payload.
 *
 * Supported commands:
 *   /download <remote-path> [local-path]
 *   /upload <local-path> [remote-path]
 *   /sync up <local-folder> [remote-dir]
 *
 * Returns `null` if the command is not a transfer command.
 */
export function parseTransferCommand(
  command: string,
  sessionId: string | undefined,
  context: TransferCommandContext = {},
): TransferCommandResult | null {
  const parts = tokenizeTransferCommand(command);
  if (!parts) {
    // Only a transfer command gets to complain about its quoting.
    return /^\s*\/(download|upload|sync)(\s|$)/i.test(command)
      ? { ok: false, error: 'Unterminated quote. Put a path that contains \' inside double quotes.' }
      : null;
  }
  const cmd = parts[0]?.toLowerCase();

  switch (cmd) {
    case '/download': {
      const remotePath = parts[1];
      if (!remotePath) {
        return { ok: false, error: 'Usage: /download <remote-path> [local-path]' };
      }
      const localPath = parts[2] || undefined;
      return {
        ok: true,
        payload: {
          type: 'transfer:download',
          path: remotePath,
          localPath,
          sessionId,
        },
      };
    }

    case '/upload': {
      const localPath = parts[1];
      if (!localPath) {
        return { ok: false, error: 'Usage: /upload <local-path> [remote-path]' };
      }
      const remotePath = parts[2] || undefined;
      return {
        ok: true,
        payload: {
          type: 'transfer:upload',
          localPath,
          remotePath,
          sessionId,
        },
      };
    }

    case '/sync': {
      const direction = parts[1]?.toLowerCase();
      if (direction === 'down') {
        // There is no directory download on any transport. This used to send a single-file
        // download with a `recursive` flag nothing read, which fetched one file (or failed) and
        // called it a sync.
        return {
          ok: false,
          error: '/sync down is not available: directories cannot be downloaded yet. ' +
            'Use /download <remote-file> for a single file.',
        };
      }
      if (direction !== 'up') {
        return { ok: false, error: SYNC_USAGE };
      }
      // A folder on THIS machine: there is no local working directory to default to.
      const localPath = parts[2];
      if (!localPath) {
        return { ok: false, error: SYNC_USAGE };
      }
      const targetDir = parts[3] || context.cwd;
      if (!targetDir) {
        return {
          ok: false,
          error: "The session's working directory is not known yet. " + SYNC_USAGE,
        };
      }
      return {
        ok: true,
        payload: {
          type: 'transfer:uploadTree',
          localPaths: [localPath],
          targetDir,
          sessionManagerId: context.sessionManagerId,
          sessionId,
        },
      };
    }

    default:
      return null;
  }
}
