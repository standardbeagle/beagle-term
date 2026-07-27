/**
 * Parse transfer slash commands (/download, /upload, /sync) into
 * typed message payloads ready to send to the backend.
 */

export interface TransferDownloadPayload {
  type: 'transfer:download';
  path: string;
  localPath?: string;
  sessionId?: string;
  recursive?: boolean;
}

export interface TransferUploadPayload {
  type: 'transfer:upload';
  localPath: string;
  remotePath?: string;
  sessionId?: string;
}

export type TransferCommandResult =
  | { ok: true; payload: TransferDownloadPayload | TransferUploadPayload }
  | { ok: false; error: string };

/**
 * Parse a transfer slash command string into a backend message payload.
 *
 * Supported commands:
 *   /download <remote-path> [local-path]
 *   /upload <local-path> [remote-path]
 *   /sync <direction> [path]
 *
 * Returns `null` if the command is not a transfer command.
 */
export function parseTransferCommand(
  command: string,
  sessionId: string | undefined,
): TransferCommandResult | null {
  const trimmed = command.trim();
  const parts = trimmed.split(/\s+/);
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
      if (!direction || (direction !== 'down' && direction !== 'up')) {
        return { ok: false, error: 'Usage: /sync <down|up> [path]' };
      }
      const path = parts[2] || '.';
      if (direction === 'down') {
        return {
          ok: true,
          payload: {
            type: 'transfer:download',
            path,
            sessionId,
            recursive: true,
          },
        };
      }
      return {
        ok: true,
        payload: {
          type: 'transfer:upload',
          localPath: path,
          sessionId,
        },
      };
    }

    default:
      return null;
  }
}
