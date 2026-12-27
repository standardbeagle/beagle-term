// e2e: linux
/**
 * A long paste reaches the program whole and unchanged, however long it is: over a link that works, and one made while the link to
 * BeagleTerm is away. It used to be refused then, all of it, past 16,384 characters. The program keeps what it reads in a file.
 */
import fs from 'node:fs';
import path from 'node:path';
import type { Page, WebSocketRoute } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { closeAllSessions, textarea, waitForSession } from '../fixtures';
import type { TestTempDir } from '../fixtures/temp';

const TEXT = Array.from({ length: 20_000 }, (_, i) => `line ${String(i).padStart(6, '0')} of a long text, with an é and a 😀 in it\n`).join('');

test.describe('a long paste arrives whole', () => {
  test.setTimeout(120_000);
  test.afterEach(async () => { await closeAllSessions().catch(() => {}); });

  /** Starts a program that writes all it reads to a file; the returned function reads that file. */
  async function recorder(page: Page, tempDir: TestTempDir): Promise<() => string> {
    await page.context().grantPermissions(['clipboard-read', 'clipboard-write']);
    await waitForSession(page, '/?auto-session');
    await page.evaluate((t) => navigator.clipboard.writeText(t), TEXT);
    const script = path.resolve(process.cwd(), 'fixtures/mock-key-recorder.cjs').replace(/\\/g, '/');
    const log = tempDir.file('keys.log').replace(/\\/g, '/');
    await textarea(page).fill(`/tile node "${script}" "${log}"`);
    await textarea(page).press('Enter');
    await expect(page.locator('.desktop-content:not(.hidden) .xterm-rows').last()).toContainText('recorder-up', { timeout: 30_000 });
    // Without the terminal's own reports (focus, cursor position), which are not typing.
    return () => fs.readFileSync(log, 'utf8').replace(/\x1b\[[0-9;?>]*[A-Za-z~]/g, '');
  }

  /** Not compared with toBe: a difference in a text this long would fill the report. */
  async function arrivesWhole(got: () => string): Promise<void> {
    const wanted = `<${TEXT.replace(/\n/g, '\r')}>`;
    await expect.poll(() => got().length, { timeout: 60_000, message: 'not all of the paste arrived' }).toBe(wanted.length);
    const text = got();
    const at = [...Array(wanted.length).keys()].find((i) => text[i] !== wanted[i]) ?? -1;
    expect(at, `it differs from character ${at}: ${JSON.stringify(text.slice(at, at + 40))}`).toBe(-1);
  }

  test('over a link that works', async ({ page, tempDir }) => {
    await closeAllSessions();
    const got = await recorder(page, tempDir);
    await page.keyboard.type('<');
    await page.keyboard.press('Control+V');
    await page.keyboard.type('>');
    await arrivesWhole(got);
  });

  test('made while the link is away', async ({ page, tempDir }) => {
    let away = false;
    const open = new Set<WebSocketRoute>();
    await page.routeWebSocket(/\/ws$/, (ws) => {
      if (away) return void ws.close();
      ws.connectToServer();
      open.add(ws);
    });
    await closeAllSessions();
    const got = await recorder(page, tempDir);
    await page.keyboard.type('<');
    await expect.poll(got).toBe('<');

    away = true;
    for (const ws of open) await ws.close();
    await page.keyboard.press('Control+V');
    await page.keyboard.type('>');
    const note = page.getByTestId('typing-note').first();
    await expect(note).toContainText('waiting to send', { timeout: 10_000 });
    expect(got(), 'something went out over a link that is away').toBe('<');

    away = false;
    await arrivesWhole(got);
  });
});
