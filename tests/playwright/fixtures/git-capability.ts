import { expect, type Page } from '@playwright/test';
import { runCommand } from './index';

export type GitChannel = 'local' | 'wsl' | 'ssh';

/** Capture the app's own backend socket so RPCs share its per-connection session registry. */
export async function installGitSocketCapture(page: Page): Promise<void> {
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

export async function seedGitRepository(page: Page, channel: GitChannel): Promise<string> {
  const name = `beagle-git-e2e-${channel}`;
  const command = [
    `$repo = Join-Path ([IO.Path]::GetTempPath()) '${name}'`,
    `if (Test-Path -LiteralPath $repo) { Remove-Item -LiteralPath $repo -Recurse -Force }`,
    `New-Item -ItemType Directory -Path $repo | Out-Null`,
    `Set-Location -LiteralPath $repo`,
    `git init --quiet --initial-branch=main`,
    `git config user.name 'Beagle E2E'`,
    `git config user.email 'beagle-e2e@example.invalid'`,
    `[IO.File]::WriteAllText((Join-Path $repo 'tracked.txt'), ('seed' + [Environment]::NewLine), [Text.UTF8Encoding]::new($false))`,
    `git add -- tracked.txt`,
    `git commit --quiet -m seed`,
    `[IO.File]::AppendAllText((Join-Path $repo 'tracked.txt'), ('changed' + [Environment]::NewLine), [Text.UTF8Encoding]::new($false))`,
    `[IO.File]::WriteAllText((Join-Path $repo 'untracked.txt'), ('new' + [Environment]::NewLine), [Text.UTF8Encoding]::new($false))`,
    `Write-Output ('__BEAGLE_CWD__' + $repo)`,
  ].join('; ');
  await runCommand(page, command);
  const output = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last();
  await expect(output).toContainText(`__BEAGLE_CWD__`);
  const text = await output.locator('.output-block').last().innerText();
  const marker = text.match(/__BEAGLE_CWD__(.+)/);
  if (!marker) throw new Error(`Seed command did not return its working directory: ${text}`);
  return marker[1].trim();
}

export async function cleanupGitRepository(page: Page, channel: GitChannel): Promise<void> {
  const name = `beagle-git-e2e-${channel}`;
  await runCommand(page, [
    `$temp = [IO.Path]::GetTempPath()`,
    `Set-Location -LiteralPath $temp`,
    `$repo = Join-Path $temp '${name}'`,
    `if (Test-Path -LiteralPath $repo) { Remove-Item -LiteralPath $repo -Recurse -Force }`,
  ].join('; '));
}

/** Drive the same browser message client used by the Git widgets. */
export async function invokeGit<T extends Record<string, unknown>>(
  page: Page,
  requestType: string,
  responseType: string,
  payload: Record<string, unknown> = {},
): Promise<T> {
  return page.evaluate(async ({ requestType, responseType, payload }) => {
    const correlationId = `git-e2e-${Date.now()}-${Math.random().toString(16).slice(2)}`;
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

export function field<T>(value: Record<string, unknown>, name: string): T {
  return (value[name] ?? value[name[0].toUpperCase() + name.slice(1)]) as T;
}
