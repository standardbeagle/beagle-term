/**
 * The table of docs/design/file-transfer.md, section 10: what is pasted into or dropped on a terminal, in each place a terminal can be
 * shown, on each kind of host. Shared by file-table.spec.ts and its WSL half.
 *
 * A drop is a real browser drag (Input.dispatchDragEvent takes paths, as the system's own drag does), so the page decides from what is
 * under the pointer. What arrived is read on the terminal's own host, through the product.
 */
import { writeFileSync, mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import type { Locator, Page } from '@playwright/test';
import { expect, type test as base } from './shared';
import { isWindows, closeAllSessions, readXtermContentIn, textarea, unfoldActiveDesktop, waitForSession } from './index';
import { installBackendSocketSeam } from './layout-signals';
import { dockFromHeader } from './dock-acts';
import { dockCards, unfoldDock } from './dock';

const ACTIVE = '.desktop-content:not(.hidden)';
export const inFront = (page: Page) => page.locator(`${ACTIVE} .exec-slot:not(.parked)`);

/** The session manager of what is in front. Read before a chat is: a chat names none. */
export async function hostInFront(page: Page): Promise<string> {
  const read = () => page.evaluate(() =>
    (window as unknown as { __beagleDesktop?: { activeSessionManagerId?: string } }).__beagleDesktop?.activeSessionManagerId ?? '');
  await expect.poll(read).not.toBe('');
  return read();
}

/** The process of what is in front: a pane is known by it, also after its terminal was drawn anew. */
export async function processInFront(page: Page): Promise<string> {
  const id = await page.evaluate(async () => {
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as
      { desktopStore: { activeForegroundProcess: { id: string } | null } };
    return desktopStore.activeForegroundProcess?.id;
  });
  expect(id, 'nothing is in front').toBeTruthy();
  return id!;
}

export async function readOnHost(page: Page, sessionManagerId: string, path: string): Promise<string> {
  const base64 = await page.evaluate(async ({ sessionManagerId, path }) => {
    const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as { tryRequest: unknown };
    const t = (await import('/src/lib/utils/host-file-transfer.ts' as string)) as {
      downloadFromHost(p: string, r: Record<string, unknown>, tr: unknown, o: { maxBytes: number }): Promise<{ blob: Blob }>;
      bytesToBase64(bytes: Uint8Array): string;
    };
    const { blob } = await t.downloadFromHost(path, { sessionManagerId }, rpc.tryRequest, { maxBytes: 8_000_000 });
    return t.bytesToBase64(new Uint8Array(await blob.arrayBuffer()));
  }, { sessionManagerId, path });
  return Buffer.from(base64, 'base64').toString('utf8');
}

/** Puts a file on the host and returns its path there. */
export async function putOnHost(page: Page, sessionManagerId: string, name: string, content: Buffer | string): Promise<string> {
  // The page fetches it: a program of some megabytes is too long for an argument.
  const url = `**/file-table/${name}`;
  await page.route(url, (r) => r.fulfill({ body: Buffer.from(content), contentType: 'application/octet-stream' }));
  try {
    return await page.evaluate(async ({ sessionManagerId, name }) => {
      const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as { tryRequest: unknown };
      const t = (await import('/src/lib/utils/host-file-transfer.ts' as string)) as {
        attachToHost(f: Blob, n: string, r: Record<string, unknown>, tr: unknown): Promise<{ path: string }>;
      };
      return (await t.attachToHost(await (await fetch(`/file-table/${name}`)).blob(), name, { sessionManagerId }, rpc.tryRequest)).path;
    }, { sessionManagerId, name });
  } finally {
    await page.unroute(url);
  }
}

/** Keeps every byte it is sent beside itself, and asks for bracketed pastes as an agent does. `full`: on the alternate screen. */
const RECORDER_SH = `stty raw -echo
[ "$1" = full ] && printf '\\033[?1049h'
printf '\\033[?2004hrecorder-%s-up\\r\\n' "$2"
exec cat > "$0.log"
`;
const RECORDER_JS = `const fs = require('fs');
const [full, token] = process.argv.slice(2);
process.stdin.setRawMode(true);
fs.writeFileSync(__filename + '.log', '');
process.stdin.on('data', (d) => fs.appendFileSync(__filename + '.log', d));
process.stdout.write((full === 'full' ? '\\x1b[?1049h' : '') + '\\x1b[?2004hrecorder-' + token + '-up\\r\\n');
`;

export interface Recorder {
  xterm: Locator;
  /** What the program was sent since `next`, without the terminal's own reports. */
  got(): Promise<string>;
  /** What came so far is done with. */
  next(): Promise<void>;
}

/** Starts the recorder in front: in a terminal of its own, or (`tile` false) from the console's prompt. */
export async function startRecorder(page: Page, sessionManagerId: string, posix: boolean, full = false, tile = true): Promise<Recorder> {
  const token = randomUUID().slice(0, 8);
  const path = await putOnHost(page, sessionManagerId, posix ? 'recorder.sh' : 'recorder.cjs', posix ? RECORDER_SH : RECORDER_JS);
  await textarea(page).fill(`${tile ? '/tile' : '/x'} ${posix ? 'sh' : 'node'} '${path}' ${full ? 'full' : 'plain'} ${token}`);
  await textarea(page).press('Enter');
  await expect.poll(() => readXtermContentIn(inFront(page)), { timeout: 60_000, message: 'the program did not start' }).toContain(`recorder-${token}-up`);
  const id = `recorder-${token}`;
  await inFront(page).locator('.xterm').first().evaluate((el, id) => el.setAttribute('data-recorder', id), id);
  let seen = 0;
  const log = async (): Promise<string> => {
    for (;;) {
      try {
        return await readOnHost(page, sessionManagerId, `${path}.log`);
      } catch (e) {
        // The program is still writing it. Whatever else goes wrong is a fault.
        if (!String(e).includes('changed while it was read')) throw e;
        await page.waitForTimeout(100);
      }
    }
  };
  const all = async () => (await log()).replace(/\x1b\[(?!20[01]~)[0-9;?>]*[A-Za-z~]/g, '');
  return {
    xterm: page.locator(`[data-recorder="${id}"]`),
    got: async () => (await all()).slice(seen),
    next: async () => { seen = (await all()).length; }
  };
}

/**
 * Drags these paths of this computer to the middle of `target` and lets go. A terminal is only as tall as what it shows, so the middle
 * of one that printed a line is the empty pane below it, and the pane hands the files on; on a full-screen program it is the terminal.
 */
export async function dropPaths(page: Page, target: Locator, paths: string[]): Promise<void> {
  const box = (await target.boundingBox())!;
  const at = { x: box.x + box.width / 2, y: box.y + box.height / 2 };
  const cdp = await page.context().newCDPSession(page);
  // What was under the pointer, for a drop that ends in the wrong place.
  await page.evaluate(() => {
    const w = window as unknown as { __droppedOn?: string };
    w.__droppedOn = 'nothing: the page got no drop';
    addEventListener('drop', (e) => {
      w.__droppedOn = e.composedPath().slice(0, 12).map((n) => (n instanceof Element ? `${n.tagName}.${n.getAttribute('class') ?? ''}` : '')).join(' < ');
    }, { capture: true, once: true });
  });
  try {
    for (const type of ['dragEnter', 'dragOver', 'dragOver', 'drop'] as const) {
      await cdp.send('Input.dispatchDragEvent', { type, ...at, data: { items: [], files: paths, dragOperationsMask: 1 } });
    }
    console.log(`[file-table] ${paths.length} dropped on ${await page.evaluate(() => (window as unknown as { __droppedOn?: string }).__droppedOn)}`);
  } finally {
    await cdp.detach();
  }
}

export interface Clip { text?: string; files?: { name: string; type: string; content: string }[] }

/** A paste as the browser sends it for a clipboard that holds this. */
export async function paste(terminal: Locator, clip: Clip): Promise<void> {
  await terminal.locator('.xterm-helper-textarea').evaluate((el, clip) => {
    const data = new DataTransfer();
    if (clip.text) data.setData('text/plain', clip.text);
    for (const f of clip.files ?? []) data.items.add(new File([f.content], f.name, { type: f.type }));
    el.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
  }, clip);
}

const PASTE = /\x1b\[200~([\s\S]*?)\x1b\[201~/g;
const pastes = (got: string) => [...got.matchAll(PASTE)].map((m) => m[1]);

/** The paths in what a prompt was given, each bare or quoted for the host's shell. */
function pathsIn(typed: string): string[] {
  return [...typed.matchAll(/'((?:[^']|'\\'')*)'|"([^"]*)"|(\S+)/g)].map((m) => m[1]?.replace(/'\\''/g, "'") ?? m[2] ?? m[3]);
}

/** The program got one paste of these files' paths, and each holds, on its own host, what was sent. */
export async function expectFiles(page: Page, sessionManagerId: string, recorder: Recorder, contents: string[], what: string): Promise<void> {
  await expect.poll(async () => pathsIn(pastes(await recorder.got()).join(' ')).length,
    { timeout: 60_000, message: `${what}: not every path was typed` }).toBe(contents.length);
  const got = await recorder.got();
  expect(pastes(got), `${what}: one paste`).toHaveLength(1);
  for (const [i, path] of pathsIn(pastes(got).join(' ')).entries()) {
    expect(path, what).toContain('pasted-files');
    expect((await readOnHost(page, sessionManagerId, path)) === contents[i], `${what}: ${path} is not what was sent`).toBe(true);
  }
  expect(got.replace(PASTE, '').trim(), `${what}: something else was typed`).toBe('');
  await recorder.next();
}

/** Every kind of content, one after the other, into one terminal on screen. */
export async function everyContent(page: Page, sessionManagerId: string, recorder: Recorder, dir: string): Promise<void> {
  const token = randomUUID().slice(0, 8);
  const xterm = recorder.xterm;
  mkdirSync(dir, { recursive: true });
  const local = (name: string, content: string) => { const p = join(dir, name); writeFileSync(p, content); return p; };

  await paste(xterm, { text: 'short' });
  await expect.poll(async () => pastes(await recorder.got()), { message: 'a short text' }).toEqual(['short']);
  await recorder.next();

  const lines = Array.from({ length: 4_000 }, (_, i) => `line ${i} é 図`).join('\n');
  await paste(xterm, { text: lines });
  await expect.poll(async () => (await recorder.got()).length, { timeout: 60_000, message: 'many lines' }).toBe(lines.length + 12);
  expect(pastes(await recorder.got()).map((t) => t.replace(/\r/g, '\n') === lines), 'many lines: one paste, unchanged').toEqual([true]);
  await recorder.next();

  await paste(xterm, { files: [{ name: 'image.png', type: 'image/png', content: `shot ${token}` }] });
  await expectFiles(page, sessionManagerId, recorder, [`shot ${token}`], 'a screenshot');

  const one = `${token} `.repeat(60_000);
  await dropPaths(page, xterm, [local(`it's "one" 図 ${token}.txt`.replace(isWindows ? /"/g : /$^/, ''), one)]);
  await expectFiles(page, sessionManagerId, recorder, [one], 'one file, dropped');

  const several = ['a', 'b', 'c'].map((n) => `${n} ${token}`);
  await dropPaths(page, xterm, several.map((c, i) => local(`several-${i}.txt`, c)));
  await expectFiles(page, sessionManagerId, recorder, several, 'several files, dropped');

  await paste(xterm, { files: several.map((content, i) => ({ name: 'same.txt', type: 'text/plain', content: `${content} ${i}` })) });
  await expectFiles(page, sessionManagerId, recorder, several.map((c, i) => `${c} ${i}`), 'files of one name, copied in the file manager');

  // A picture copied out of a page: its text is pasted, and the picture is offered.
  await paste(xterm, { text: 'https://example.com/cat.png', files: [{ name: 'image.png', type: 'image/png', content: `cat ${token}` }] });
  const offer = page.locator(ACTIVE).getByTestId('pty-files').getByTestId('chat-attachment-offer');
  await expect(offer).toBeVisible();
  await expect.poll(async () => pastes(await recorder.got())).toEqual(['https://example.com/cat.png']);
  await recorder.next();
  await offer.getByRole('button', { name: 'Attach', exact: true }).click();
  await expectFiles(page, sessionManagerId, recorder, [`cat ${token}`], 'a picture copied out of a page');

  // A terminal's program takes no folder: the user is told, and nothing is typed.
  const folder = join(dir, `folder-${token}`);
  mkdirSync(folder, { recursive: true });
  writeFileSync(join(folder, 'inside.txt'), 'inside');
  // The word of an earlier place stays for ten seconds.
  const refused = page.locator('.toast', { hasText: 'Folders are not attached' });
  await expect(refused).toHaveCount(0, { timeout: 15_000 });
  await dropPaths(page, xterm, [folder]);
  await expect(refused).toBeVisible({ timeout: 10_000 });
  expect(await recorder.got(), 'a folder typed something').toBe('');
}

/** A terminal in front, the same one back from the dock, one with a full-screen program, and that one in a split: all contents in each. */
export function terminalTable(test: typeof base, name: string, uri: string, unavailable: () => Promise<string | null>): void {
  test(`every content, in every place a terminal can be, on ${name}`, async ({ page, tempDir }) => {
    test.setTimeout(420_000);
    const why = await unavailable();
    test.skip(!!why, why ?? '');
    const posix = !!uri || !isWindows;
    await closeAllSessions();
    await installBackendSocketSeam(page);
    await page.setViewportSize({ width: 1600, height: 900 });
    await waitForSession(page, `/?auto-session${uri ? `=${encodeURIComponent(uri)}` : ''}`);
    const host = await hostInFront(page);
    const files = (place: string) => tempDir.file(place);

    const start = async (full: boolean) => {
      // A terminal in front has no command input: start from the console.
      if (!(await textarea(page).isEnabled())) {
        await unfoldActiveDesktop(page);
        await page.locator('.children[data-active] [data-testid="process-row"][data-process-type="powershell"]').first().click();
        await expect(textarea(page)).toBeEnabled({ timeout: 15_000 });
      }
      return startRecorder(page, host, posix, full);
    };

    const plain = await start(false);
    await test.step('in front', () => everyContent(page, host, plain, files('front')));

    await test.step('back from the dock', async () => {
      await dockFromHeader(inFront(page));
      await expect(dockCards(page)).toHaveCount(1);
      await unfoldDock(page);
      // The card's name: its button lies under what the card shows, and takes the keyboard only.
      await dockCards(page).first().locator('.dock-name').click({ timeout: 15_000 });
      await expect(plain.xterm).toBeVisible({ timeout: 15_000 });
      await everyContent(page, host, plain, files('dock'));
    });

    const full = await start(true);
    await test.step('a full-screen program', () => everyContent(page, host, full, files('full')));

    await test.step('in a split', async () => {
      const process = await processInFront(page);
      await inFront(page).getByTestId('pane-more').click();
      await page.getByTestId('pane-menu-split-right').click();
      await expect(page.getByTestId('split-panes')).toHaveAttribute('data-pane-count', '2', { timeout: 30_000 });
      // The split draws every terminal anew, so the pane is found by its process.
      const mine = page.locator(`[data-testid="layout-pane"][data-process-id="${process}"]`);
      const other = page.locator(`[data-testid="layout-pane"]:not([data-process-id="${process}"])`);
      const split: Recorder = { ...full, xterm: mine.locator('.xterm') };
      await expect(other.locator('.pane')).toHaveClass(/focused/, { timeout: 15_000 });
      // Not in front, whichever way it is drawn then: the pane under the pointer gets the file, never the one in front.
      // Drawn small, its terminal is not under the pointer: the pane itself has to know whose file it is.
      await expect(mine).toHaveAttribute('data-pane-mode', /^(?!live$)/, { timeout: 30_000 });
      const content = `for this pane ${randomUUID()}`;
      const path = files('beside.txt');
      writeFileSync(path, content);
      await dropPaths(page, mine, [path]);
      await expectFiles(page, host, split, [content], 'a file dropped on the pane that is not in front');
      await expect(other, 'the other pane got it too').not.toContainText('pasted-files');
      await mine.click({ position: { x: 40, y: 60 } });
      await expect(split.xterm).toBeVisible({ timeout: 15_000 });
      await everyContent(page, host, split, files('split'));
    });
    await closeAllSessions();
  });
}
