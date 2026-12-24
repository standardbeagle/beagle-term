// e2e: linux
/**
 * The keyboard stays where the user is while a program's page is on screen (frame-focus.ts; model `frame-focus`).
 *
 * A program pins a page above its terminal, and the page focuses its own field on a timer. What the user types into the terminal
 * meanwhile never reaches the page, and the terminal has the focus. The page is still reached: by Tab, by its button, and by a press in it. Once
 * the user is back in the terminal, the page is as deaf as before.
 */
import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, textarea } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/bctl');
const SHOTS = resolve(__dirname, '../../../test-results/frame-focus-shots');
const EVERY_MS = 300;

const PAGE = `<h3>A page with a field</h3><p>tries: <b id="tries">0</b></p><p>heard: <b id="heard"></b></p><input id="field" aria-label="Field">
<script>
  let tries = 0;
  const field = document.getElementById('field');
  for (const type of ['keydown', 'input', 'beforeinput']) addEventListener(type, (e) => { document.getElementById('heard').textContent += (e.key || e.data || type) + ' '; }, true);
  setInterval(() => { document.getElementById('tries').textContent = ++tries; window.focus(); field.focus(); }, ${EVERY_MS});
</script>`;

/** The same page, which writes its own document anew: that drops every listener of the document before. */
const REWRITTEN = `<p style="height:220px">first</p><script>addEventListener('load', () => {
  document.open(); document.write(${JSON.stringify(PAGE).replaceAll('</', '<\\/')}); document.close();
}, { once: true })</script>`;

const focusedTag = (page: Page) => page.evaluate(() => document.activeElement?.tagName ?? '');

test.describe('a page and the keyboard', () => {
  test.setTimeout(240_000);

  for (const { title, html } of [{ title: 'a page that focuses itself', html: PAGE }, { title: 'one that wrote its document anew', html: REWRITTEN }])
  test(`${title} hears nothing of what is typed into the terminal, and is reached by Tab and by a press`, async ({ page }) => {
    mkdirSync(SHOTS, { recursive: true });
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-frame-focus-${token}-`));
    const bc = join(dir, 'bctl');
    execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
    writeFileSync(join(dir, 'page.json'), JSON.stringify({ html }));
    const typed = join(dir, 'typed');
    const fake = join(dir, 'poster');
    writeFileSync(fake, ['#!/bin/sh', 'stty -icanon', `'${bc}' surface post focus-${token} --kind frame --placement pinned --title "Field" --data - < '${dir}/page.json'`,
      `echo ready-${token}`, `exec cat > '${typed}'`, ''].join('\n'));
    chmodSync(fake, 0o755);
    const inTerminal = () => (existsSync(typed) ? readFileSync(typed, 'utf8') : '');

    await closeAllSessions();
    await page.setViewportSize({ width: 1400, height: 820 });
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    try {
      await runCommand(page, `/x ${fake}`);
      const card = page.locator(`${active} [data-testid="surface-focus-${token}"]`);
      await expect(card).toBeVisible({ timeout: 45_000 });
      const frame = card.locator('iframe');
      if (!(await frame.isVisible())) await card.getByTestId('surface-toggle').click();
      await expect(frame).toBeVisible();
      const inPage = card.frameLocator('iframe');
      const heard = inPage.locator('#heard');
      const tries = async () => Number(await inPage.locator('#tries').textContent());
      await expect(inPage.locator('#field')).toBeAttached();
      const terminal = page.locator(`${active} .exec-slot:not(.parked) .inline-pty:not(.exited) .xterm-helper-textarea`).last();
      const toTerminal = async () => { await terminal.focus(); await expect(terminal).toBeFocused(); };

      await test.step('typing into the terminal while the page tries', async () => {
        await toTerminal();
        const before = await tries();
        const text = 'the quick brown fox jumps over the lazy dog 0123456789 '.repeat(2);
        await page.keyboard.type(text, { delay: 50 });
        await page.screenshot({ path: join(SHOTS, html === PAGE ? 'typing.png' : 'typing-rewritten.png') });
        expect((await tries()) - before, 'the page did not try').toBeGreaterThan(5);
        await expect(heard, 'the page heard keys meant for the terminal').toHaveText('');
        await expect.poll(() => focusedTag(page), { message: 'the page kept the focus' }).not.toBe('IFRAME');
        await expect(terminal).toBeFocused();
        await page.waitForTimeout(500);
        const got = inTerminal().length;
        console.log(`frame-focus: ${got} of ${text.length} keys reached the terminal`);
        expect(got, 'the terminal lost what was typed').toBeGreaterThan(text.length * 0.9);
      });

      await test.step('Tab reaches the page, and it has the keyboard', async () => {
        await card.locator('header button').last().focus();
        for (let i = 0; i < 5 && (await focusedTag(page)) !== 'IFRAME'; i++) {
          await page.keyboard.press('Tab');
          await page.waitForTimeout(100);
        }
        expect(await focusedTag(page), 'Tab does not reach the page').toBe('IFRAME');
        await page.waitForTimeout(EVERY_MS * 3);
        expect(await focusedTag(page), 'the user was sent out of the page').toBe('IFRAME');
        await page.keyboard.type('tab');
        await expect(heard).toContainText('t');
        await expect(inPage.locator('#field')).toHaveValue('tab');
      });

      await test.step('the button before the page leads into it', async () => {
        await toTerminal();
        const goIn = card.getByRole('button', { name: 'Go into the page' });
        await goIn.focus();
        await page.screenshot({ path: join(SHOTS, 'go-in.png') });
        const box = (await goIn.boundingBox())!;
        expect(box.width, 'the button is not seen while it has the focus').toBeGreaterThan(40);
        await page.keyboard.press('Enter');
        await page.waitForTimeout(EVERY_MS * 3);
        expect(await focusedTag(page), 'the button did not lead into the page').toBe('IFRAME');
        await page.keyboard.type('button');
        await expect(inPage.locator('#field')).toHaveValue(/button/);
      });

      await test.step('back in the terminal, the page is deaf again', async () => {
        await toTerminal();
        const before = await heard.textContent();
        await page.keyboard.type('zzzzzzzzzzzzzzzzzzzz', { delay: 50 });
        expect(await heard.textContent()).toBe(before);
        await expect(terminal).toBeFocused();
      });

      await test.step('a press in the page reaches it', async () => {
        await inPage.locator('#field').click();
        await page.waitForTimeout(EVERY_MS * 3);
        await page.keyboard.type('press');
        await expect(inPage.locator('#field')).toHaveValue(/press/);
      });
    } finally {
      await closeAllSessions().catch(() => {});
    }
  });
});
