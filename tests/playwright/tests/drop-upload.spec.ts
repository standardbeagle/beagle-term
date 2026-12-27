// e2e: windows: drives WSL
/**
 * Dropped files and folders land on the session's host — by whatever the transport does best.
 *
 * A real OS drag cannot be synthesized in Playwright (WebView2 attaches the OS path to the
 * dropped File; a scripted DataTransfer carries none), so these drive the message the drop
 * handlers send — `transfer:uploadTree` with real local paths — through the app's own backend
 * socket, and assert on the HOST's filesystem afterwards:
 *
 *   local — copied by the local bridge
 *   WSL   — `rsync -a` (or `cp -a`) run inside the distro from its wslpath view of the folder
 *   SSH   — a gzip tar streamed into `tar xzf -` over the session's SSH connection
 *
 * The frontend halves (folder detection from a DataTransfer, the listing's pinned directory)
 * are unit-tested in drop-upload.test.ts; the transport halves in TreeUploadTests (C#). This is
 * the seam between them, per host. Fixture gates are visible skips, never silent passes.
 */

import { test, expect, type Locator, type Page } from '@playwright/test';
import { execSync } from 'child_process';
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync, existsSync, rmSync } from 'fs';
import { tmpdir } from 'os';
import { join } from 'path';
import {
  gotoApp,
  gotoAppWithConnection,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  checkSshFixture,
  runCommand,
} from '../fixtures';
import { installDbSocketCapture } from '../fixtures/database-capability';
import { e2eTmpdir } from '../fixtures/temp';

const SSH_URI = 'workspace://testuser@beagle-test-ssh';
const SSH_CONTAINER = 'beagleterm-ssh-fixture';
const docker = process.platform === 'win32' ? 'wsl docker' : 'docker';

/** A small tree with a nested directory, an empty directory and a lone file beside it. */
function seedLocalTree(): { root: string; folder: string; lone: string } {
  const root = mkdtempSync(join(e2eTmpdir(), 'beagle-drop-'));
  const folder = join(root, 'proj');
  mkdirSync(join(folder, 'nested', 'deeper'), { recursive: true });
  mkdirSync(join(folder, 'empty'));
  writeFileSync(join(folder, 'a.txt'), 'alpha');
  writeFileSync(join(folder, 'nested', 'b.txt'), 'bravo');
  writeFileSync(join(folder, 'nested', 'deeper', 'c.txt'), 'charlie');
  const lone = join(root, 'lone.txt');
  writeFileSync(lone, 'lone');
  return { root, folder, lone };
}

/**
 * Sends `transfer:uploadTree` on the captured backend socket and resolves with the terminal
 * message (`transfer:complete` or `transfer:error`) carrying this request's correlation id.
 */
async function uploadTree(
  page: Page,
  args: { localPaths: string[]; targetDir: string; sessionManagerId?: string }
): Promise<{ type: string; payload: Record<string, any> }> {
  return page.evaluate(async (a) => {
    const socket = (window as any).__beagleBackendSocket as WebSocket | undefined;
    if (!socket) throw new Error('__beagleBackendSocket is not exposed');
    const correlationId = `drop-e2e-${Date.now()}-${Math.random()}`;
    return await new Promise<{ type: string; payload: Record<string, any> }>((resolve, reject) => {
      const onMessage = (event: MessageEvent) => {
        try {
          const msg = JSON.parse(String(event.data)) as { type?: string; payload?: any };
          if (msg.payload?.correlationId !== correlationId) return;
          if (msg.type === 'transfer:complete' || msg.type === 'transfer:error') {
            socket.removeEventListener('message', onMessage);
            resolve({ type: msg.type!, payload: msg.payload });
          }
        } catch { /* not ours */ }
      };
      socket.addEventListener('message', onMessage);
      socket.send(JSON.stringify({ type: 'transfer:uploadTree', payload: { ...a, correlationId } }));
      setTimeout(() => { socket.removeEventListener('message', onMessage); reject(new Error('transfer:uploadTree timed out')); }, 120_000);
    });
  }, args);
}

/**
 * The session manager id of the active desktop's foreground process, read from the app's
 * read-only debug hook (`window.__beagleDesktop`, set by desktopStore.initialize). Required:
 * without it the backend resolves the LOCAL context, and a WSL or SSH case would silently copy
 * onto the wrong host and then fail its own host-side assertions for a misleading reason.
 */
async function activeSessionManagerId(page: Page): Promise<string> {
  const id = await page.evaluate(
    () => (window as any).__beagleDesktop?.activeSessionManagerId as string | undefined
  );
  expect(id, 'the active desktop has no session manager id — the hook or the session is missing').toBeTruthy();
  return id!;
}

test.describe('drop upload lands on the host', () => {
  test.setTimeout(240_000);

  test('local: a folder and a file are copied into the target directory', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
    const { root, folder, lone } = seedLocalTree();
    const target = join(root, 'dest');
    try {
      await installDbSocketCapture(page);
      await gotoApp(page);
      const sessionManagerId = await activeSessionManagerId(page);

      const done = await uploadTree(page, { localPaths: [folder, lone], targetDir: target, sessionManagerId });

      expect(done.type, `upload failed: ${JSON.stringify(done.payload)}`).toBe('transfer:complete');
      expect(done.payload.method).toBe('copy');
      expect(done.payload.filesTransferred).toBe(4);
      expect(readFileSync(join(target, 'proj', 'a.txt'), 'utf8')).toBe('alpha');
      expect(readFileSync(join(target, 'proj', 'nested', 'deeper', 'c.txt'), 'utf8')).toBe('charlie');
      expect(existsSync(join(target, 'proj', 'empty'))).toBe(true);
      expect(readFileSync(join(target, 'lone.txt'), 'utf8')).toBe('lone');
    } finally {
      await context.close();
      rmSync(root, { recursive: true, force: true });
    }
  });

  test('WSL: the tree is placed by rsync (or cp) inside the distro', async ({ browser }) => {
    test.skip(process.platform !== 'win32', 'WSL only on Windows');
    const wslOk = await checkWslFixture();
    const serverOk = wslOk && await checkWslSessionServer();
    const distro = wslOk ? await getDefaultWslDistro() : null;
    test.skip(!wslOk || !serverOk || !distro, 'WSL fixture or session server not available');

    const wslExec = (cmd: string) => {
      try {
        return execSync(`wsl -d ${distro} -- sh -c ${JSON.stringify(cmd)}`, { encoding: 'utf8', stdio: 'pipe' }).trim();
      } catch { return ''; }
    };

    const context = await browser.newContext();
    const page = await context.newPage();
    const { root, folder, lone } = seedLocalTree();
    const target = `/tmp/beagle-drop-${Date.now()}`;
    try {
      await installDbSocketCapture(page);
      await gotoAppWithConnection(page, `wsl://${distro}`);
      const sessionManagerId = await activeSessionManagerId(page);

      const done = await uploadTree(page, { localPaths: [folder, lone], targetDir: target, sessionManagerId });

      expect(done.type, `upload failed: ${JSON.stringify(done.payload)}`).toBe('transfer:complete');
      expect(['rsync', 'cp']).toContain(done.payload.method);
      expect(wslExec(`cat ${target}/proj/a.txt`)).toBe('alpha');
      expect(wslExec(`cat ${target}/proj/nested/deeper/c.txt`)).toBe('charlie');
      expect(wslExec(`test -d ${target}/proj/empty && echo yes`)).toBe('yes');
      expect(wslExec(`cat ${target}/lone.txt`)).toBe('lone');
    } finally {
      await context.close();
      wslExec(`rm -rf ${target}`);
      rmSync(root, { recursive: true, force: true });
    }
  });

  test('SSH: the tree is streamed as a tar into the remote directory', async ({ browser }) => {
    const sshOk = await checkSshFixture();
    test.skip(!sshOk, 'SSH fixture not available');

    const dockerExec = (cmd: string) => {
      try {
        return execSync(`${docker} exec ${SSH_CONTAINER} sh -c ${JSON.stringify(cmd)}`, { encoding: 'utf8', stdio: 'pipe' }).trim();
      } catch { return ''; }
    };

    const context = await browser.newContext();
    const page = await context.newPage();
    const { root, folder, lone } = seedLocalTree();
    const target = `/tmp/beagle-drop-${Date.now()}`;
    try {
      await installDbSocketCapture(page);
      await gotoAppWithConnection(page, SSH_URI);
      const sessionManagerId = await activeSessionManagerId(page);

      const done = await uploadTree(page, { localPaths: [folder, lone], targetDir: target, sessionManagerId });

      expect(done.type, `upload failed: ${JSON.stringify(done.payload)}`).toBe('transfer:complete');
      expect(done.payload.method).toBe('tar-ssh');
      expect(dockerExec(`cat ${target}/proj/a.txt`)).toBe('alpha');
      expect(dockerExec(`cat ${target}/proj/nested/deeper/c.txt`)).toBe('charlie');
      expect(dockerExec(`test -d ${target}/proj/empty && echo yes`)).toBe('yes');
      expect(dockerExec(`cat ${target}/lone.txt`)).toBe('lone');
    } finally {
      await context.close();
      dockerExec(`rm -rf ${target}`);
      rmSync(root, { recursive: true, force: true });
    }
  });
});

/**
 * A drop on a listing, as the window's web view hands it over: each file with its path on this computer. The event is made by hand
 * (see above); everything behind it is the product.
 */
async function dropOnListing(listing: Locator, paths: string[]): Promise<void> {
  await listing.evaluate((el, dropped) => {
    const files = dropped.map((path) => ({ path, name: path.split(/[\\/]/).pop()!, size: 1 }));
    const event = new Event('drop', { bubbles: true, cancelable: true });
    Object.defineProperty(event, 'dataTransfer', { value: { files, types: ['Files'], items: [] } });
    el.dispatchEvent(event);
  }, paths);
}

test.describe('drop upload on a listing shows what was sent', () => {
  test.setTimeout(240_000);

  async function check(page: Page, target: string, lone: string): Promise<void> {
    await runCommand(page, `Get-ChildItem '${target}'`);
    const listing = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) [data-testid="file-listing"]').last();
    await expect(listing).toContainText('there.txt', { timeout: 30_000 });
    await expect(listing).not.toContainText('lone.txt');
    await dropOnListing(listing, [lone]);
    await expect(listing).toContainText('lone.txt', { timeout: 60_000 });
    await expect(listing).toContainText('there.txt');
    await expect(page.getByText(/Upload complete: lone\.txt/).first()).toBeVisible();
  }

  test('local', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
    const { root, lone } = seedLocalTree();
    const target = join(root, 'dest');
    mkdirSync(target);
    writeFileSync(join(target, 'there.txt'), 'there');
    try {
      await gotoApp(page);
      await check(page, target, lone);
      expect(readFileSync(join(target, 'lone.txt'), 'utf8')).toBe('lone');
    } finally {
      await context.close();
      rmSync(root, { recursive: true, force: true });
    }
  });

  test('SSH', async ({ browser }) => {
    test.skip(!(await checkSshFixture()), 'SSH fixture not available');
    const context = await browser.newContext();
    const page = await context.newPage();
    const { root, lone } = seedLocalTree();
    const target = `/tmp/beagle-list-${Date.now()}`;
    try {
      execSync(`${docker} exec -u testuser ${SSH_CONTAINER} sh -c "mkdir ${target} && echo there > ${target}/there.txt"`);
      await gotoAppWithConnection(page, SSH_URI);
      await check(page, target, lone);
    } finally {
      await context.close();
      execSync(`${docker} exec ${SSH_CONTAINER} rm -rf ${target}`);
      rmSync(root, { recursive: true, force: true });
    }
  });
});
