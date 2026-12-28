// e2e: windows: drives WSL
/**
 * The file operations — download, single-file upload, view, edit — on every kind of host.
 *
 * `viewer.spec.ts` and `editor-file-safety.spec.ts` drive a LOCAL session only, and nothing
 * downloaded a file end to end on any host (the `/download` parser and the handler have unit
 * tests; the seam between them and a real daemon had none). This runs the same four operations
 * against local, WSL and SSH, with the HOST's own filesystem as the oracle:
 *
 *   local — node:fs
 *   WSL   — `wsl -d <distro> -- sh -c …`
 *   SSH   — `docker exec` into the fixture container the session is connected to
 *
 * Files are created and read on the host by base64 so that a bytes-level comparison is possible:
 * a download that "completed" but re-encoded the file would pass a text assertion and fail this
 * one. A host that is not available is a visible skip with a reason, never a silent pass.
 *
 * Transfers are driven with the messages the UI sends (`transfer:download`, `transfer:upload`)
 * on the app's own backend socket; the viewer and editor are driven through the real `/view` and
 * `/edit` commands and their overlays.
 */

import { test, expect, type Page } from '@playwright/test';
import { execSync } from 'child_process';
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync, readdirSync, existsSync, rmSync } from 'fs';
import { tmpdir } from 'os';
import { join } from 'path';
import {
  gotoApp,
  gotoAppWithConnection,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  checkSshFixture,
  textarea,
  fileEditor,
  editorSaveBtn,
  editorCloseBtn,
  cmEditor,
  cmContent,
} from '../fixtures';
import { installDbSocketCapture } from '../fixtures/database-capability';
import { e2eTmpdir } from '../fixtures/temp';

const SSH_URI = 'workspace://testuser@beagle-test-ssh';
const SSH_CONTAINER = 'beagleterm-ssh-fixture';
const docker = process.platform === 'win32' ? 'wsl docker' : 'docker';

/** Every byte value, twice, so any text re-encoding (UTF-8 replacement, newline folding) shows. */
const BINARY = Buffer.from([...Array(256).keys(), ...Array(256).keys()]);

interface Host {
  name: string;
  /** null when usable, else the reason to skip. */
  unavailable(): Promise<string | null>;
  open(page: Page): Promise<void>;
  /** A fresh directory on the host, as a path the HOST understands. */
  makeDir(): string;
  join(dir: string, name: string): string;
  write(path: string, bytes: Buffer): void;
  read(path: string): Buffer | null;
  cleanup(dir: string): void;
}

const active = '.desktop-content:not(.hidden) ';
const viewerLayer = (page: Page) => page.locator(`${active}.overlay-layer.viewer-layer`);
const treeContainer = (page: Page) => viewerLayer(page).locator('.tree-container');
const modifiedIndicator = (page: Page) => page.locator(`${active}.file-editor .modified-indicator`);

/** A host that runs commands through a shell prefix (WSL, docker exec). */
function shellHost(
  name: string,
  unavailable: () => Promise<string | null>,
  open: (page: Page) => Promise<void>,
  exec: (cmd: string) => string
): Host {
  return {
    name,
    unavailable,
    open,
    makeDir: () => {
      const dir = `/tmp/beagle-fileops-${Date.now()}-${Math.floor(Math.random() * 1e6)}`;
      exec(`mkdir -p ${dir}`);
      return dir;
    },
    join: (dir, file) => `${dir}/${file}`,
    write: (path, bytes) => {
      exec(`echo ${bytes.toString('base64')} | base64 -d > ${path}`);
    },
    // A missing file and a failed exec are different facts: exec THROWS, and a missing file is
    // reported by a sentinel, so a transient `wsl`/`docker` hiccup can never read as "no file".
    read: (path) => {
      const out = exec(`if [ -f ${path} ]; then base64 -w0 ${path}; else echo __MISSING__; fi`);
      return out === '__MISSING__' ? null : Buffer.from(out, 'base64');
    },
    cleanup: (dir) => { try { exec(`rm -rf ${dir}`); } catch { /* best-effort */ } },
  };
}

const localHost: Host = {
  name: 'local',
  unavailable: async () => null,
  open: async (page) => { await gotoApp(page); },
  makeDir: () => mkdtempSync(join(e2eTmpdir(), 'beagle-fileops-')),
  join: (dir, file) => join(dir, file),
  write: (path, bytes) => writeFileSync(path, bytes),
  read: (path) => (existsSync(path) ? readFileSync(path) : null),
  cleanup: (dir) => rmSync(dir, { recursive: true, force: true }),
};

let wslDistro: string | null = null;
const wslExec = (cmd: string) =>
  execSync(`wsl -d ${wslDistro} -- sh -c ${JSON.stringify(cmd)}`, { encoding: 'utf8', stdio: 'pipe', timeout: 60_000 }).trim();
const wslHost = shellHost(
  'WSL',
  async () => {
    if (process.platform !== 'win32') return 'WSL only on Windows';
    if (!(await checkWslFixture())) return 'WSL fixture not available';
    if (!(await checkWslSessionServer())) return 'WSL session server not available';
    wslDistro = await getDefaultWslDistro();
    return wslDistro ? null : 'no WSL distro';
  },
  (page) => gotoAppWithConnection(page, `wsl://${wslDistro}`),
  wslExec
);

// As the user the session server runs as: a directory created as root is not writable by it,
// and an upload or save into it fails (correctly) with an access error.
const dockerExec = (cmd: string) =>
  execSync(`${docker} exec -u testuser ${SSH_CONTAINER} sh -c ${JSON.stringify(cmd)}`, { encoding: 'utf8', stdio: 'pipe', timeout: 60_000 }).trim();
const sshHost = shellHost(
  'SSH',
  async () => ((await checkSshFixture()) ? null : 'SSH fixture not available'),
  (page) => gotoAppWithConnection(page, SSH_URI),
  dockerExec
);

// ---- driving the app ----------------------------------------------------------------------

async function activeSessionManagerId(page: Page): Promise<string> {
  const id = await page.evaluate(
    () => (window as any).__beagleDesktop?.activeSessionManagerId as string | undefined
  );
  expect(id, 'the active desktop has no session manager id').toBeTruthy();
  return id!;
}

interface TransferOutcome { type: 'transfer:complete' | 'transfer:error'; payload: Record<string, any> }

/**
 * Sends a transfer request and resolves with its terminal message. `transfer:complete` does not
 * echo the request's ids, so the transfer is identified by the `transferId` that
 * `transfer:started` (which does) announces; `transfer:error` is matched either way.
 */
async function transfer(page: Page, type: string, payload: Record<string, unknown>): Promise<TransferOutcome> {
  return page.evaluate(async ({ type, payload }) => {
    const socket = (window as any).__beagleBackendSocket as WebSocket | undefined;
    if (!socket) throw new Error('__beagleBackendSocket is not exposed');
    const correlationId = `fileops-${Date.now()}-${Math.random()}`;
    return await new Promise<any>((resolve, reject) => {
      let transferId: string | undefined;
      const finish = (v: any) => { clearTimeout(timer); socket.removeEventListener('message', onMessage); resolve(v); };
      const timer = setTimeout(() => { socket.removeEventListener('message', onMessage); reject(new Error(`${type} timed out`)); }, 90_000);
      const onMessage = (event: MessageEvent) => {
        let msg: { type?: string; payload?: any };
        try { msg = JSON.parse(String(event.data)); } catch { return; }
        const p = msg.payload ?? {};
        if (msg.type === 'transfer:started' && p.correlationId === correlationId) transferId = p.transferId;
        else if (msg.type === 'transfer:complete' && transferId && p.transferId === transferId) finish({ type: msg.type, payload: p });
        else if (msg.type === 'transfer:error' && (p.correlationId === correlationId || (transferId && p.transferId === transferId)))
          finish({ type: msg.type, payload: p });
      };
      socket.addEventListener('message', onMessage);
      socket.send(JSON.stringify({ type, payload: { ...payload, correlationId } }));
    });
  }, { type, payload });
}

async function openViewer(page: Page, path: string): Promise<void> {
  await textarea(page).fill(`/view ${path}`);
  await textarea(page).press('Enter');
  await expect(viewerLayer(page)).toBeVisible({ timeout: 15_000 });
  await expect(viewerLayer(page).locator('.loading-state')).toHaveCount(0, { timeout: 30_000 });
}

async function closeViewer(page: Page): Promise<void> {
  await page.keyboard.press('Escape');
  await expect(viewerLayer(page)).toHaveCount(0, { timeout: 10_000 });
}

async function openEditor(page: Page, path: string, expectContent: string): Promise<void> {
  await textarea(page).fill(`/edit ${path}`);
  await textarea(page).press('Enter');
  await expect(fileEditor(page)).toBeVisible({ timeout: 15_000 });
  await expect(cmEditor(page)).toBeVisible({ timeout: 10_000 });
  await expect(cmContent(page)).toContainText(expectContent, { timeout: 15_000 });
}

/** Closes with the button; Esc and Ctrl+Q / Ctrl+W close it too. */
async function closeEditor(page: Page): Promise<void> {
  await editorCloseBtn(page).click();
  await expect(fileEditor(page)).toHaveCount(0, { timeout: 10_000 });
  await expect(textarea(page)).toBeVisible({ timeout: 10_000 });
}

// ---- the operations, per host -------------------------------------------------------------

for (const host of [localHost, wslHost, sshHost]) {
  test.describe(`file operations — ${host.name}`, () => {
    test.describe.configure({ mode: 'serial' });
    test.setTimeout(240_000);

    let page: Page;
    let context: Awaited<ReturnType<import('@playwright/test').Browser['newContext']>>;
    let dir: string;
    let downloads: string;
    let sessionManagerId: string;

    test.beforeAll(async ({ browser }) => {
      const reason = await host.unavailable();
      test.skip(reason !== null, reason ?? '');
      context = await browser.newContext();
      page = await context.newPage();
      await installDbSocketCapture(page);
      await host.open(page);
      sessionManagerId = await activeSessionManagerId(page);
      dir = host.makeDir();
      downloads = mkdtempSync(join(e2eTmpdir(), 'beagle-fileops-dl-'));
    });

    test.afterAll(async () => {
      await context?.close();
      if (dir) host.cleanup(dir);
      if (downloads) rmSync(downloads, { recursive: true, force: true });
    });

    test('download: a binary file arrives byte for byte', async () => {
      const remote = host.join(dir, 'blob.bin');
      host.write(remote, BINARY);

      const done = await transfer(page, 'transfer:download', { path: remote, localPath: downloads, sessionManagerId });

      expect(done.type, `download failed: ${JSON.stringify(done.payload)}`).toBe('transfer:complete');
      expect(done.payload.totalSize).toBe(BINARY.length);
      const saved = readFileSync(done.payload.localPath);
      expect(saved.equals(BINARY), 'downloaded bytes differ from the host file').toBe(true);
    });

    test('download: the same file twice keeps both copies', async () => {
      const remote = host.join(dir, 'twice.txt');
      host.write(remote, Buffer.from('same name, two downloads'));
      const before = readdirSync(downloads).filter((f) => f.startsWith('twice')).length;

      const a = await transfer(page, 'transfer:download', { path: remote, localPath: downloads, sessionManagerId });
      const b = await transfer(page, 'transfer:download', { path: remote, localPath: downloads, sessionManagerId });

      expect(a.type).toBe('transfer:complete');
      expect(b.type).toBe('transfer:complete');
      expect(a.payload.localPath).not.toBe(b.payload.localPath);
      expect(readdirSync(downloads).filter((f) => f.startsWith('twice')).length - before).toBe(2);
      expect(readFileSync(b.payload.localPath, 'utf8')).toBe('same name, two downloads');
    });

    test('download: a missing file is an error, not an empty file', async () => {
      const missing = host.join(dir, 'never-created.bin');
      const before = readdirSync(downloads).length;

      const done = await transfer(page, 'transfer:download', { path: missing, localPath: downloads, sessionManagerId });

      expect(done.type).toBe('transfer:error');
      expect(done.payload.error).toBeTruthy();
      expect(readdirSync(downloads).length, 'a failed download left a file behind').toBe(before);
    });

    test('upload: a single file lands on the host byte for byte', async () => {
      const source = join(downloads, 'to-upload.bin');
      writeFileSync(source, BINARY);
      const remote = host.join(dir, 'uploaded.bin');

      const done = await transfer(page, 'transfer:upload', { localPath: source, remotePath: remote, sessionManagerId });

      expect(done.type, `upload failed: ${JSON.stringify(done.payload)}`).toBe('transfer:complete');
      const landed = host.read(remote);
      expect(landed, 'the uploaded file is not on the host').not.toBeNull();
      expect(landed!.equals(BINARY), 'uploaded bytes differ from the local file').toBe(true);
    });

    test('view: a JSON file renders its values; a missing one says not found', async () => {
      const json = host.join(dir, 'view.json');
      host.write(json, Buffer.from('{"alpha":1,"greeting":"héllo → 世界","tail":"fileops-view-marker"}', 'utf8'));

      await openViewer(page, json);
      await expect(treeContainer(page)).toContainText('{3 keys}', { timeout: 15_000 });
      // A tree opens fully expanded (6361febd): no click — a click on the root's toggle FOLDS it.
      await expect(treeContainer(page)).toContainText('héllo → 世界');
      await expect(treeContainer(page)).toContainText('fileops-view-marker');
      await closeViewer(page);

      const missing = host.join(dir, 'no-such-file.json');
      await textarea(page).fill(`/view ${missing}`);
      await textarea(page).press('Enter');
      const said = page.locator('.desktop-content:not(.hidden) .execution-block .error-message').last();
      await expect(said).toContainText(/^Not found on /, { timeout: 15_000 });
      await expect(said).toContainText(missing);
      await expect(viewerLayer(page)).toHaveCount(0);
    });

    test('edit: a change is saved to the host file, and only that file', async () => {
      const file = host.join(dir, 'edit-me.txt');
      const bystander = host.join(dir, 'bystander.txt');
      host.write(file, Buffer.from('original-content'));
      host.write(bystander, Buffer.from('untouched'));

      await openEditor(page, file, 'original-content');
      await cmContent(page).click();
      await page.keyboard.press('Control+A');
      await page.keyboard.type('edited-on-host-marker');
      await expect(modifiedIndicator(page)).toHaveCount(1, { timeout: 5_000 });
      await editorSaveBtn(page).click();
      await expect(modifiedIndicator(page)).toHaveCount(0, { timeout: 15_000 });

      await expect
        .poll(() => host.read(file)?.toString('utf8').trim(), { timeout: 15_000, message: 'the host file never changed' })
        .toBe('edited-on-host-marker');
      expect(host.read(bystander)?.toString('utf8')).toBe('untouched');
      await closeEditor(page);
    });

    test('edit: Esc closes over unsaved work without asking and keeps the draft; Ctrl+S saves; Ctrl+Q closes', async () => {
      const file = host.join(dir, 'keys.txt');
      host.write(file, Buffer.from('keys-original'));

      // Closing never asks (panel-close.ts): unsaved work is kept, so nothing is lost. Any dialog is
      // recorded and dismissed (an unanswered one would block the page), then fails the test below.
      const unexpected: string[] = [];
      const record = (d: { message(): string; dismiss(): Promise<void> }) => { unexpected.push(d.message()); void d.dismiss(); };
      page.on('dialog', record);
      try {
        await openEditor(page, file, 'keys-original');
        await cmContent(page).click();

        // Ctrl+H opens find; the first Esc closes only the panel and leaves the editor open.
        await page.keyboard.press('Control+H');
        await expect(page.locator(`${active}.file-editor .cm-search`)).toBeVisible({ timeout: 5_000 });
        await page.keyboard.press('Escape');
        await expect(page.locator(`${active}.file-editor .cm-search`)).toHaveCount(0);
        await expect(fileEditor(page)).toBeVisible();
        await cmContent(page).click();

        // Unsaved changes: one Esc closes, and the file on the host is untouched.
        await page.keyboard.press('Control+A');
        await page.keyboard.type('keys-saved-by-ctrl-s');
        await expect(modifiedIndicator(page)).toHaveCount(1, { timeout: 5_000 });
        await page.keyboard.press('Escape');
        await expect(fileEditor(page)).toHaveCount(0, { timeout: 10_000 });
        expect(host.read(file)?.toString('utf8')).toBe('keys-original');

        // Opening the file again hands the draft back, still unsaved; Ctrl+S writes it to the host.
        await openEditor(page, file, 'keys-saved-by-ctrl-s');
        await expect(modifiedIndicator(page)).toHaveCount(1);
        // The draft shows before the file has been read again, and Ctrl+S does nothing until it has.
        await expect(editorSaveBtn(page)).toBeEnabled({ timeout: 15_000 });
        await cmContent(page).click();
        await page.keyboard.press('Control+S');
        await expect(modifiedIndicator(page)).toHaveCount(0, { timeout: 15_000 });
        await expect
          .poll(() => host.read(file)?.toString('utf8').trim(), { timeout: 15_000 })
          .toBe('keys-saved-by-ctrl-s');

        // Clean buffer: Esc closes, and so does Ctrl+Q (Microsoft Edit's close). No draft is left behind:
        // the next open shows what the host has by then, not what was saved here.
        await page.keyboard.press('Escape');
        await expect(fileEditor(page)).toHaveCount(0, { timeout: 10_000 });
        host.write(file, Buffer.from('changed-on-the-host'));
        await openEditor(page, file, 'changed-on-the-host');
        await expect(modifiedIndicator(page)).toHaveCount(0);
        await cmContent(page).click();
        await page.keyboard.press('Control+Q');
        await expect(fileEditor(page)).toHaveCount(0, { timeout: 10_000 });
      } finally {
        page.off('dialog', record);
      }
      expect(unexpected).toEqual([]);
    });

    test('edit: a save over a file changed on the host is refused and keeps the draft', async () => {
      const file = host.join(dir, 'conflict.txt');
      host.write(file, Buffer.from('baseline-content'));

      await openEditor(page, file, 'baseline-content');
      await cmContent(page).click();
      await page.keyboard.press('Control+A');
      await page.keyboard.type('my-unsaved-draft');
      await expect(modifiedIndicator(page)).toHaveCount(1, { timeout: 5_000 });

      host.write(file, Buffer.from('changed-by-someone-else'));
      await editorSaveBtn(page).click();

      await expect(page.locator(`${active}.file-editor .editor-conflict`)).toBeVisible({ timeout: 15_000 });
      expect(host.read(file)?.toString('utf8').trim(), 'the refused save still overwrote the file').toBe('changed-by-someone-else');
      await expect(cmContent(page)).toContainText('my-unsaved-draft');

      // "Discard mine & reload" takes the host's copy and leaves the file as it was.
      await page.locator(`${active}.file-editor .editor-conflict .conflict-reload`).click();
      await expect(page.locator(`${active}.file-editor .editor-conflict`)).toHaveCount(0, { timeout: 15_000 });
      await expect(cmContent(page)).toContainText('changed-by-someone-else', { timeout: 15_000 });
      await expect(modifiedIndicator(page)).toHaveCount(0);
      expect(host.read(file)?.toString('utf8').trim()).toBe('changed-by-someone-else');
      await closeEditor(page);
    });
  });
}
