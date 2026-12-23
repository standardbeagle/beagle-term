// e2e: windows: drives WSL
/**
 * A whole folder comes back from the session's host to this computer — by whatever the transport
 * does best (`transfer:downloadTree` → `ITreeDownloader`):
 *
 *   local — a recursive copy by the local bridge
 *   WSL   — `rsync -a` (or `cp -a`) run inside the distro onto its /mnt view of the staging folder
 *   SSH   — `tar czf -` on the host, streamed over the session's connection and unpacked safely here
 *
 * The local case is driven through the UI (`/sync down` typed at the prompt, the transfer tray's
 * "Open folder"); the others through the app's own backend socket with a `localDir` in a temp
 * directory, so nothing is written to the box user's real Downloads. Every case asserts the tree on
 * THIS computer's disk afterwards. The unpacking's safety rules are unit-tested in TreeDownloadTests
 * (C#). Fixture gates are visible skips, never silent passes.
 */

import { test, expect, type Page } from '@playwright/test';
import { execSync } from 'child_process';
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync, existsSync, rmSync, readdirSync, symlinkSync, lstatSync } from 'fs';
import { join } from 'path';
import {
  gotoApp,
  gotoAppWithConnection,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  checkSshFixture,
  textarea,
} from '../fixtures';
import { installDbSocketCapture } from '../fixtures/database-capability';
import { e2eTmpdir } from '../fixtures/temp';

const SSH_URI = 'workspace://testuser@beagle-test-ssh';
const SSH_CONTAINER = 'beagleterm-ssh-fixture';
const docker = process.platform === 'win32' ? 'wsl docker' : 'docker';

/** The shell commands that build the same tree on a POSIX host. */
const SEED_POSIX = (dir: string) =>
  `mkdir -p '${dir}/nested/deeper' '${dir}/empty' && printf alpha > '${dir}/a.txt' && ` +
  `printf charlie > '${dir}/nested/deeper/c.txt' && printf unicode > '${dir}/nested/ünï cødé.txt' && ` +
  `printf spaced > '${dir}/with space.txt' && ln -s ../a.txt '${dir}/nested/link'`;

/** The tree every case downloads, asserted where it landed. */
function expectTree(folder: string) {
  expect(readFileSync(join(folder, 'a.txt'), 'utf8')).toBe('alpha');
  expect(readFileSync(join(folder, 'nested', 'deeper', 'c.txt'), 'utf8')).toBe('charlie');
  expect(readFileSync(join(folder, 'nested', 'ünï cødé.txt'), 'utf8')).toBe('unicode');
  expect(readFileSync(join(folder, 'with space.txt'), 'utf8')).toBe('spaced');
  expect(existsSync(join(folder, 'empty'))).toBe(true);
  // Nothing half-written is left beside it.
  const parent = join(folder, '..');
  expect(readdirSync(parent).filter((n) => n.startsWith('.beagle-download-'))).toEqual([]);
}

/**
 * Sends `transfer:downloadTree` on the captured backend socket and resolves with the terminal
 * message (`transfer:complete` or `transfer:error`) carrying this request's correlation id.
 */
async function downloadTree(
  page: Page,
  args: { path: string; localDir: string; sessionManagerId?: string }
): Promise<{ type: string; payload: Record<string, any> }> {
  return page.evaluate(async (a) => {
    const socket = (window as any).__beagleBackendSocket as WebSocket | undefined;
    if (!socket) throw new Error('__beagleBackendSocket is not exposed');
    const correlationId = `dltree-e2e-${Date.now()}-${Math.random()}`;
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
      socket.send(JSON.stringify({ type: 'transfer:downloadTree', payload: { ...a, correlationId } }));
      setTimeout(() => { socket.removeEventListener('message', onMessage); reject(new Error('transfer:downloadTree timed out')); }, 120_000);
    });
  }, args);
}

async function activeSessionManagerId(page: Page): Promise<string> {
  const id = await page.evaluate(
    () => (window as any).__beagleDesktop?.activeSessionManagerId as string | undefined
  );
  expect(id, 'the active desktop has no session manager id — the hook or the session is missing').toBeTruthy();
  return id!;
}

test.describe('folder download lands on this computer', () => {
  test.setTimeout(240_000);

  test('local: /sync down copies the tree, keeps the link a link, and offers Open folder', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
    const root = mkdtempSync(join(e2eTmpdir(), 'beagle-dltree-'));
    const source = join(root, 'host', 'proj');
    const dest = join(root, 'dest');
    mkdirSync(join(source, 'nested', 'deeper'), { recursive: true });
    mkdirSync(join(source, 'empty'));
    mkdirSync(dest);
    writeFileSync(join(source, 'a.txt'), 'alpha');
    writeFileSync(join(source, 'nested', 'deeper', 'c.txt'), 'charlie');
    writeFileSync(join(source, 'nested', 'ünï cødé.txt'), 'unicode');
    writeFileSync(join(source, 'with space.txt'), 'spaced');
    let hasLink = true;
    try { symlinkSync(join('..', 'a.txt'), join(source, 'nested', 'link'), 'file'); } catch { hasLink = false; }
    try {
      await installDbSocketCapture(page);
      await gotoApp(page);
      const fwd = (p: string) => p.replace(/\\/g, '/');
      await textarea(page).fill(`/sync down "${fwd(source)}" "${fwd(dest)}"`);
      await textarea(page).press('Enter');

      const tray = page.getByTestId('transfers-tray');
      await expect(tray.getByTestId('transfer-open-folder'), 'the finished folder download offers Open folder')
        .toBeVisible({ timeout: 60_000 });
      // The tray fits its row: the name, the summary, Open folder and the dismiss each have their
      // own space inside the card. A fixed-width card drew the button over the text and the ×
      // over the button.
      const item = tray.locator('[data-testid="transfers-tray-item"][data-status="complete"]').first();
      const boxes = await Promise.all([
        tray, item.getByTestId('transfer-name'), item.locator('.transfer-detail'),
        item.getByTestId('transfer-open-folder'), item.getByTestId('transfers-tray-dismiss')
      ].map(async (l) => (await l.boundingBox())!));
      const [card, ...parts] = boxes;
      const overlaps = (a: typeof card, b: typeof card) =>
        a.x < b.x + b.width - 0.5 && b.x < a.x + a.width - 0.5 && a.y < b.y + b.height - 0.5 && b.y < a.y + a.height - 0.5;
      for (let i = 0; i < parts.length; i++) {
        expect(parts[i].x, `part ${i} starts inside the card`).toBeGreaterThanOrEqual(card.x - 0.5);
        expect(parts[i].x + parts[i].width, `part ${i} ends inside the card`).toBeLessThanOrEqual(card.x + card.width + 0.5);
        for (let j = i + 1; j < parts.length; j++) expect(overlaps(parts[i], parts[j]), `parts ${i} and ${j} overlap`).toBe(false);
      }
      await expect(item.getByTestId('transfer-name')).toHaveAttribute('title', 'proj/');
      await expect(page.locator('.desktop-content:not(.hidden)').getByText(/Sync complete: proj\/ \(4 files/))
        .toBeVisible({ timeout: 10_000 });

      expectTree(join(dest, 'proj'));
      if (hasLink) expect(lstatSync(join(dest, 'proj', 'nested', 'link')).isSymbolicLink()).toBe(true);

      // The same folder again: a new name, never merged into the first.
      writeFileSync(join(dest, 'proj', 'a.txt'), 'edited');
      const sessionManagerId = await activeSessionManagerId(page);
      const again = await downloadTree(page, { path: fwd(source), localDir: dest, sessionManagerId });
      expect(again.type, `second download failed: ${JSON.stringify(again.payload)}`).toBe('transfer:complete');
      expect(again.payload.localPath).toBe(join(dest, 'proj (2)'));
      expectTree(join(dest, 'proj (2)'));
      expect(readFileSync(join(dest, 'proj', 'a.txt'), 'utf8')).toBe('edited');
    } finally {
      await context.close();
      rmSync(root, { recursive: true, force: true });
    }
  });

  test('WSL: the tree is copied by rsync (or cp) inside the distro, links kept', async ({ browser }) => {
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
    const remote = `/tmp/beagle-dltree-${Date.now()}/proj`;
    const dest = mkdtempSync(join(e2eTmpdir(), 'beagle-dltree-wsl-'));
    try {
      wslExec(SEED_POSIX(remote));
      await installDbSocketCapture(page);
      await gotoAppWithConnection(page, `wsl://${distro}`);
      const sessionManagerId = await activeSessionManagerId(page);

      const done = await downloadTree(page, { path: remote, localDir: dest, sessionManagerId });

      expect(done.type, `download failed: ${JSON.stringify(done.payload)}`).toBe('transfer:complete');
      expect(['rsync', 'cp']).toContain(done.payload.method);
      expectTree(join(dest, 'proj'));
      const linkOnHost = wslExec(`L="$(wslpath -u '${join(dest, 'proj', 'nested', 'link')}')"; test -L "$L" && readlink "$L"`);
      expect(linkOnHost, 'the symbolic link did not arrive as a link').toBe('../a.txt');
    } finally {
      await context.close();
      wslExec(`rm -rf '${remote.replace(/\/proj$/, '')}'`);
      rmSync(dest, { recursive: true, force: true });
    }
  });

  test('SSH: the tree streams as a tar and unpacks here, the link reported not created', async ({ browser }) => {
    const sshOk = await checkSshFixture();
    test.skip(!sshOk, 'SSH fixture not available');

    const dockerExec = (cmd: string) => {
      try {
        return execSync(`${docker} exec ${SSH_CONTAINER} sh -c ${JSON.stringify(cmd)}`, { encoding: 'utf8', stdio: 'pipe' }).trim();
      } catch { return ''; }
    };

    const context = await browser.newContext();
    const page = await context.newPage();
    const remote = `/tmp/beagle-dltree-${Date.now()}/proj`;
    const dest = mkdtempSync(join(e2eTmpdir(), 'beagle-dltree-ssh-'));
    try {
      // As the SSH user, so the session can read it.
      dockerExec(`su testuser -c ${JSON.stringify(SEED_POSIX(remote))} || (${SEED_POSIX(remote)}; chmod -R a+rX '${remote}/..')`);
      await installDbSocketCapture(page);
      await gotoAppWithConnection(page, SSH_URI);
      const sessionManagerId = await activeSessionManagerId(page);

      const done = await downloadTree(page, { path: remote, localDir: dest, sessionManagerId });

      expect(done.type, `download failed: ${JSON.stringify(done.payload)}`).toBe('transfer:complete');
      expect(done.payload.method).toBe('tar-ssh');
      expect(done.payload.filesTransferred).toBe(4);
      expect(done.payload.skippedLinks).toBe(1);
      expect(done.payload.skippedLinkPaths).toEqual(['nested/link']);
      expectTree(join(dest, 'proj'));
      expect(existsSync(join(dest, 'proj', 'nested', 'link'))).toBe(false);
    } finally {
      await context.close();
      dockerExec(`rm -rf '${remote.replace(/\/proj$/, '')}'`);
      rmSync(dest, { recursive: true, force: true });
    }
  });
});
