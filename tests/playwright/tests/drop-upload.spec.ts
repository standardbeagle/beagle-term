// e2e: windows: drives WSL
/**
 * Dropped files and folders land on the session's host — by whatever the transport does best.
 *
 * Two ways. What is chosen in a dialog or named in `/sync up` has paths: the first tests send `transfer:uploadTree`
 * with real local paths through the app's own backend socket, and assert on the HOST's filesystem afterwards:
 *
 *   local — copied by the local bridge
 *   WSL   — `rsync -a` (or `cp -a`) run inside the distro from its wslpath view of the folder
 *   SSH   — a gzip tar streamed into `tar xzf -` over the session's SSH connection
 *
 * What is dropped has none: a page can only read it. Those tests drag files and folders onto a listing and a console, and the
 * host unpacks what the page sends (`file.placeTree`).
 *
 * The transport halves are TreeUploadTests, the unpacking is PlaceTreeTests (C#), the reading dropped-tree.test.ts. Fixture gates are visible skips, never silent passes.
 */

import { test, expect, type Page } from '@playwright/test';
import { execSync } from 'child_process';
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync, existsSync, rmSync, statSync } from 'fs';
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
import { dropPaths } from '../fixtures/file-table';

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

/** What is in a folder of a host, read there: each file's content, and null for a folder. */
type OnHost = (path: string) => string | null;

function expectTree(read: OnHost, isFolder: (path: string) => boolean, target: string): void {
  expect(read(`${target}/proj/a.txt`)).toBe('alpha');
  expect(read(`${target}/proj/nested/b.txt`)).toBe('bravo');
  expect(read(`${target}/proj/nested/deeper/c.txt`)).toBe('charlie');
  expect(read(`${target}/lone.txt`)).toBe('lone');
  expect(isFolder(`${target}/proj/empty`), 'the empty folder').toBe(true);
}

const readLocal: OnHost = (path) => (existsSync(path) ? readFileSync(path, 'utf8') : null);
const localFolder = (path: string) => existsSync(path) && statSync(path).isDirectory();
const inContainer = (command: string): string | null => {
  try {
    return execSync(`${docker} exec ${SSH_CONTAINER} sh -c ${JSON.stringify(command)}`, { encoding: 'utf8', stdio: 'pipe' });
  } catch { return null; }
};
const readSsh: OnHost = (path) => inContainer(`cat '${path}'`);
const sshFolder = (path: string) => inContainer(`test -d '${path}' && echo yes`)?.trim() === 'yes';

test.describe('drop upload on a listing shows what was sent', () => {
  test.setTimeout(240_000);

  /** A drag of the system's own kind: the page gets files it can read, and no path. */
  async function check(page: Page, target: string, folder: string, lone: string): Promise<void> {
    await runCommand(page, `Get-ChildItem '${target}'`);
    const listing = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) [data-testid="file-listing"]').last();
    await expect(listing).toContainText('there.txt', { timeout: 30_000 });
    await expect(listing).not.toContainText('lone.txt');
    await dropPaths(page, listing, [folder, lone]);
    await expect(listing).toContainText('lone.txt', { timeout: 60_000 });
    await expect(listing).toContainText('there.txt');
    await expect(listing).toContainText('proj');
    await expect(page.getByText(/Upload complete: 2 items/).first()).toBeVisible();
  }

  test('local', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
    const { root, folder, lone } = seedLocalTree();
    const target = join(root, 'dest');
    mkdirSync(target);
    writeFileSync(join(target, 'there.txt'), 'there');
    try {
      await gotoApp(page);
      await check(page, target, folder, lone);
      expectTree(readLocal, localFolder, target);
    } finally {
      await context.close();
      rmSync(root, { recursive: true, force: true });
    }
  });

  test('SSH', async ({ browser }) => {
    test.skip(!(await checkSshFixture()), 'SSH fixture not available');
    const context = await browser.newContext();
    const page = await context.newPage();
    const { root, folder, lone } = seedLocalTree();
    const target = `/tmp/beagle-list-${Date.now()}`;
    try {
      execSync(`${docker} exec -u testuser ${SSH_CONTAINER} sh -c "mkdir ${target} && echo there > ${target}/there.txt"`);
      await gotoAppWithConnection(page, SSH_URI);
      await check(page, target, folder, lone);
      expectTree(readSsh, sshFolder, target);
    } finally {
      await context.close();
      execSync(`${docker} exec ${SSH_CONTAINER} rm -rf ${target}`);
      rmSync(root, { recursive: true, force: true });
    }
  });
});

test.describe('a folder dropped on a console goes into its directory', () => {
  test.setTimeout(240_000);

  async function dropOnConsole(page: Page, target: string, folder: string, lone: string): Promise<void> {
    await runCommand(page, `Set-Location '${target}'`);
    await expect.poll(() => page.evaluate(async () => {
      const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { activeSessionManagerId: string } };
      const { sessionManagerStore } = (await import('/src/lib/stores/session-manager.svelte.ts' as string)) as
        { sessionManagerStore: { getCwd(id: string): string | undefined } };
      return sessionManagerStore.getCwd(desktopStore.activeSessionManagerId)?.replace(/[\\/]+$/, '').split(/[\\/]/).pop();
    }), { message: 'the console did not change its directory' }).toBe(target.split(/[\\/]/).pop());
    await dropPaths(page, page.locator('.desktop-content:not(.hidden) .output-container').first(), [folder, lone]);
    await expect(page.getByText(/Upload complete: 2 items/).first()).toBeVisible({ timeout: 60_000 });
  }

  test('local', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
    const { root, folder, lone } = seedLocalTree();
    const target = join(root, 'dest');
    mkdirSync(target);
    try {
      await gotoApp(page);
      await dropOnConsole(page, target, folder, lone);
      expectTree(readLocal, localFolder, target);
    } finally {
      await context.close();
      rmSync(root, { recursive: true, force: true });
    }
  });

  test('SSH', async ({ browser }) => {
    test.skip(!(await checkSshFixture()), 'SSH fixture not available');
    const context = await browser.newContext();
    const page = await context.newPage();
    const { root, folder, lone } = seedLocalTree();
    const target = `/tmp/beagle-console-${Date.now()}`;
    try {
      execSync(`${docker} exec -u testuser ${SSH_CONTAINER} mkdir ${target}`);
      await gotoAppWithConnection(page, SSH_URI);
      await dropOnConsole(page, target, folder, lone);
      expectTree(readSsh, sshFolder, target);
    } finally {
      await context.close();
      execSync(`${docker} exec ${SSH_CONTAINER} rm -rf ${target}`);
      rmSync(root, { recursive: true, force: true });
    }
  });
});
