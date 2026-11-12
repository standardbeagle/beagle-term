import { expect, type Page } from '@playwright/test';
import { runCommand } from './index';

/**
 * Channels the SQLite capability must behave identically across:
 *   local     — the GUI host's own bridge
 *   wsl       — wsl://<distro>
 *   ssh-fd    — workspace://…@beagle-test-ssh          (port 2232, .NET present → FD binary)
 *   ssh-sc    — workspace://…@beagle-test-ssh-nodotnet (port 2229, no .NET   → SC binary)
 */
export type DbChannel = 'local' | 'wsl' | 'ssh-fd' | 'ssh-sc';

/** The bounded/truncated BLOB size: larger than the capability's 64 KiB blob cap. */
export const SEED_BLOB_BYTES = 70_000;
/** Lossless signed 64-bit max — survives only as an exact decimal string, never as a double. */
export const SEED_MAX_INT = '9223372036854775807';

/** Capture the app's own backend socket so RPCs share its per-connection session registry. */
export async function installDbSocketCapture(page: Page): Promise<void> {
  await page.addInitScript(() => {
    const NativeWebSocket = window.WebSocket;
    class CapturingWebSocket extends NativeWebSocket {
      constructor(url: string | URL, protocols?: string | string[]) {
        super(url, protocols);
        this.addEventListener('message', (event) => {
          try {
            const message = JSON.parse(String(event.data)) as { type?: string };
            if (message.type === 'config:trace') {
              (window as unknown as { __beagleBackendSocket?: WebSocket }).__beagleBackendSocket = this;
            }
          } catch {
            // Vite HMR traffic is not a Beagle message and must not claim the socket.
          }
        });
      }
    }
    window.WebSocket = CapturingWebSocket;
  });
}

/**
 * Seed a deterministic read-only SQLite database on the channel's own host via the sqlite3 CLI.
 * Covers every scalar the parity scenario asserts: NULL, lossless integer, text, and a BLOB past
 * the truncation cap, plus a table and a view for schema determinism.
 *
 * Returns the absolute host path, or null when sqlite3 is not installed on that host (the test
 * then skips visibly rather than silently passing).
 */
export async function seedSqliteDatabase(
  page: Page,
  channel: DbChannel,
  name = `beagle-db-e2e-${channel}.sqlite`,
): Promise<string | null> {
  const sql = [
    'CREATE TABLE parity(id INTEGER PRIMARY KEY, label TEXT NOT NULL, note TEXT, payload BLOB);',
    'CREATE VIEW parity_view AS SELECT id, label FROM parity;',
    `INSERT INTO parity VALUES(${SEED_MAX_INT}, ''parity-text'', NULL, randomblob(${SEED_BLOB_BYTES}));`,
    `INSERT INTO parity VALUES(2, ''second'', NULL, NULL);`,
  ].join(' ');
  const command = [
    `$db = Join-Path ([IO.Path]::GetTempPath()) '${name}'`,
    `if (Test-Path -LiteralPath $db) { Remove-Item -LiteralPath $db -Force }`,
    `if (-not (Get-Command sqlite3 -ErrorAction SilentlyContinue)) { Write-Output '__BEAGLE_NO_SQLITE3__'; return }`,
    `& sqlite3 $db '${sql}'`,
    `Write-Output ('__BEAGLE_DB__' + $db)`,
  ].join('; ');
  await runCommand(page, command);
  const output = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last();
  await expect(output).toContainText(/__BEAGLE_DB__|__BEAGLE_NO_SQLITE3__/);
  const text = await output.locator('.output-block').last().innerText();
  if (text.includes('__BEAGLE_NO_SQLITE3__')) return null;
  const marker = text.match(/__BEAGLE_DB__(.+)/);
  if (!marker) throw new Error(`Seed command did not return its database path: ${text}`);
  return marker[1].trim();
}

export async function cleanupSqliteDatabase(
  page: Page,
  channel: DbChannel,
  name = `beagle-db-e2e-${channel}.sqlite`,
): Promise<void> {
  await runCommand(page, [
    `$db = Join-Path ([IO.Path]::GetTempPath()) '${name}'`,
    `if (Test-Path -LiteralPath $db) { Remove-Item -LiteralPath $db -Force }`,
  ].join('; ')).catch(() => {});
}

/** Drive the same browser message client the database widgets use. */
export async function invokeDb<T extends Record<string, unknown>>(
  page: Page,
  requestType: string,
  responseType: string,
  payload: Record<string, unknown> = {},
): Promise<T> {
  return page.evaluate(async ({ requestType, responseType, payload }) => {
    const correlationId = `db-e2e-${Date.now()}-${Math.random().toString(16).slice(2)}`;
    return new Promise<T>((resolve, reject) => {
      const socket = (window as unknown as { __beagleBackendSocket?: WebSocket }).__beagleBackendSocket;
      if (!socket || socket.readyState !== WebSocket.OPEN) {
        reject(new Error('The app backend WebSocket is not open'));
        return;
      }
      const timer = window.setTimeout(() => {
        socket.removeEventListener('message', onMessage);
        reject(new Error(`Timed out waiting for ${responseType}`));
      }, 20_000);
      const onMessage = (event: MessageEvent) => {
        const message = JSON.parse(String(event.data)) as {
          type?: string;
          payload?: Record<string, unknown>;
        };
        if (message.type !== responseType || message.payload?.correlationId !== correlationId) return;
        window.clearTimeout(timer);
        socket.removeEventListener('message', onMessage);
        resolve(message.payload as T);
      };
      socket.addEventListener('message', onMessage);
      socket.send(JSON.stringify({
        type: requestType,
        payload: { ...payload, correlationId },
      }));
    });
  }, { requestType, responseType, payload });
}
