// e2e: linux
/**
 * The question panel sits beside the desktop's tiles when there is room, and above them at full width when the window
 * is narrow or portrait (`utils/notice-placement.ts`, NoticeFrame). One real terminal posts two questions with bctl and
 * waits for the answers; the window is resized across the boundary while the first is being answered.
 *
 *   1. Beside: choose, half-type an answer, make the window narrow. Above: the choice, the text, the caret and focus are
 *      still there, the terminal is the same one and was resized once.
 *   2. One sweep of the window's width down and up moves the panel once each way.
 *   3. The handle, above and beside, by keyboard and pointer; a window made wide during a drag moves the panel at its end.
 *   4. Answer the first above and the second beside: both reach the terminal, which still takes typing.
 *   5. A very small window: the question can be read and answered.
 *   6. A tall panel the terminal's program opens is a tab of its pane: under the question both it and the terminal keep
 *      their room, the terminal loses no rows, and going between the tabs does not resize it.
 *
 * Screenshots of each size are saved in the test's output directory. bctl is built from source (question-advance.spec.ts).
 */
import { test, expect, type Page, type Locator } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, isWindows } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';
import { clearQuestions } from '../fixtures/questions';

const active = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/bctl');
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const processRows = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const panelOf = (page: Page) => page.locator(`${active} [data-testid="notice-column"]`);

type XtermHost = HTMLElement & {
  __beagleXterm?: {
    cols: number; rows: number;
    onResize(cb: () => void): void;
    buffer: { active: { length: number; getLine(i: number): { translateToString(trim?: boolean): string } | undefined } };
  };
  __marked?: { resizes: number };
};

/**
 * The terminal's text, its size, and how often it was resized since it was marked (-1: not the one marked). A new tile
 * builds its terminal twice while its program starts; the first one, read as it goes, has no handle and no text.
 */
const terminalNow = (term: Locator) => term.evaluate((el) => {
  const host = el as XtermHost;
  const x = host.__beagleXterm;
  if (!x) return { text: '', cols: 0, rows: 0, resizes: -1 };
  const b = x.buffer.active;
  return {
    text: Array.from({ length: b.length }, (_, i) => b.getLine(i)?.translateToString(true) ?? '').join('\n'),
    cols: x.cols, rows: x.rows,
    resizes: host.__marked ? host.__marked.resizes : -1
  };
});

async function box(of: Locator) {
  return (await of.boundingBox())!;
}

test.describe('the question panel beside the terminals, or above them', () => {
  test.setTimeout(240_000);
  test.afterEach(async () => {
    await closeAllSessions().catch(() => {});
  });

  test('moves with the window while a question is being answered, and disturbs neither the answer nor the terminal', async ({ page }, testInfo) => {
    const token = randomUUID().slice(0, 6);
    const dir = mkdtempSync(join(e2eTmpdir(), 'beagle-qplace-'));
    const bc = join(dir, isWindows ? 'bctl.exe' : 'bctl');
    execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
    const shoot = (name: string) => page.screenshot({ path: testInfo.outputPath(`${name}.png`) });

    await page.setViewportSize({ width: 1600, height: 900 });
    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    // The panel goes on to the oldest question left, so the two below must be the only ones.
    await clearQuestions(page);

    const body = ['The importer needs a store before it can go on.', '', '| store | setup | speed |', '|---|---|---|',
      '| Alpha | none | good |', '| Bravo | a server | better |', '', 'Both keep the current file format, so this can be changed later.'].join('`n');
    const ask = (name: string) => `(& ${psQuote(bc)} notice post --kind action --key ${token}-${name} --title ${psQuote(`Which store for ${name} ${token}?`)}`
      + ` --summary ${psQuote('Alpha needs nothing installed')} --body "${body}" --option ${psQuote('a=Alpha:Nothing to install')} --option ${psQuote('b=Bravo:Faster, needs a server')} --recommend a --free-text | Select-Object -First 1)`;
    const script = [
      `$one = ${ask('one')}`, `$two = ${ask('two')}`, `Write-Host 'asked-${token}'`,
      `foreach ($q in $one, $two) { Write-Host ('answer-${token}=' + ((& ${psQuote(bc)} notice wait $q --timeout 4m --free-text) -join '|')) }`
    ].join('; ');
    const before = await processRows(page).count();
    await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
    await textarea(page).press('Enter');
    await expect.poll(() => processRows(page).count(), { timeout: 30_000 }).toBeGreaterThan(before);
    const term = page.locator(`${active} .inline-pty .xterm`).last();
    await expect(term).toBeVisible({ timeout: 30_000 });
    await expect.poll(async () => (await terminalNow(term)).text, { timeout: 60_000, message: 'the questions never went out' }).toContain(`asked-${token}`);

    // ---- beside ------------------------------------------------------------------------------------------------
    await page.locator(active).getByTestId('post-marker').first().click();
    const panel = panelOf(page);
    const tiles = page.locator(`${active} .desktop-main`);
    const card = panel.getByTestId('post-card');
    const reply = panel.getByTestId('post-reply');
    const send = panel.getByTestId('post-send');
    const handle = panel.getByRole('separator');
    await expect(card).toContainText(`Which store for one ${token}?`);
    await expect(panel).toHaveAttribute('data-placement', 'side');
    await expect(handle).toHaveAttribute('aria-orientation', 'vertical');
    const beside = async () => {
      const [p, t] = [await box(panel), await box(tiles)];
      expect(p.x, 'the panel is not on the right of the tiles').toBeGreaterThanOrEqual(t.x + t.width - 1);
      expect(Math.abs(p.height - t.height)).toBeLessThanOrEqual(1);
      expect(t.width, 'the tiles have no usable width').toBeGreaterThanOrEqual(540);
    };
    const above = async () => {
      const [p, t] = [await box(panel), await box(tiles)];
      expect(p.y + p.height, 'the panel is not above the tiles').toBeLessThanOrEqual(t.y + 1);
      expect(Math.abs(p.width - t.width), 'the panel is not as wide as the tiles').toBeLessThanOrEqual(1);
      // A question's share (notice-placement.ts); in a low window up to 420 px, as long as the tiles keep 180.
      const area = p.height + t.height;
      expect(p.height).toBeLessThanOrEqual(Math.max(260, area * 0.6, Math.min(420, area - 180)) + 1);
    };
    await beside();
    await expect(send).toBeInViewport({ ratio: 1 });
    // The markdown renderer loads on first use; until then a body shows as its source.
    await expect(card.locator('table')).toContainText('Bravo', { timeout: 15_000 });
    await shoot('1600x900-side');

    // Bravo, and half an answer with the caret in the middle of it.
    await card.locator('button[data-option="b"]').click();
    await reply.click();
    await page.keyboard.type('because of ');
    const focused = (p: Page) => p.evaluate(() => document.activeElement?.getAttribute('data-testid'));
    // From here the terminal must be this one, and its resizes are counted.
    await page.waitForTimeout(500);
    await term.evaluate((el) => {
      const host = el as XtermHost;
      host.__marked = { resizes: 0 };
      host.__beagleXterm!.onResize(() => host.__marked!.resizes++);
    });
    await reply.evaluate((el) => ((el as HTMLElement & { __marked?: boolean }).__marked = true));

    // ---- above -------------------------------------------------------------------------------------------------
    const wideCols = (await terminalNow(term)).cols;
    await page.setViewportSize({ width: 700, height: 900 });
    await expect(panel).toHaveAttribute('data-placement', 'top');
    await expect(handle).toHaveAttribute('aria-orientation', 'horizontal');
    await above();
    await expect(send).toBeInViewport({ ratio: 1 });
    expect(await focused(page)).toBe('post-reply');
    await expect(reply).toBeInViewport({ ratio: 1 });
    // Typed on, without a click: the same box, at the same caret.
    await page.keyboard.type('speed');
    await expect(reply).toHaveValue('because of speed');
    expect(await reply.evaluate((el) => (el as HTMLElement & { __marked?: boolean }).__marked)).toBe(true);
    await expect(card.locator('button[data-option="b"]')).toHaveAttribute('aria-pressed', 'true');
    await expect.poll(async () => (await terminalNow(term)).cols, { message: 'the terminal was not fitted to its new width' }).not.toBe(wideCols);
    await page.waitForTimeout(600);
    const moved = await terminalNow(term);
    expect(moved.resizes, 'one switch is one resize of the terminal').toBe(1);
    expect(moved.text).toContain(`asked-${token}`);
    await shoot('700x900-top');
    await page.setViewportSize({ width: 1000, height: 1400 });
    await expect(panel).toHaveAttribute('data-placement', 'top');
    await page.waitForTimeout(400);
    await above();
    await shoot('1000x1400-top');

    // ---- the boundary, once each way -----------------------------------------------------------------------------
    const sweep = async (from: number, to: number, step: number) => {
      const seen: string[] = [];
      for (let width = from; step > 0 ? width <= to : width >= to; width += step) {
        await page.setViewportSize({ width, height: 900 });
        // Two frames: the measurement and what it changed.
        await page.evaluate(() => new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r))));
        const now = (await panel.getAttribute('data-placement'))!;
        if (seen.at(-1) !== now) seen.push(now);
      }
      return seen;
    };
    expect(await sweep(900, 1600, 10)).toEqual(['top', 'side']);
    await beside();
    expect(await sweep(1600, 900, -10)).toEqual(['side', 'top']);

    // ---- the handle, above -----------------------------------------------------------------------------------------
    const height = async () => Math.round((await box(panel)).height);
    let was = await height();
    await handle.focus();
    await page.keyboard.press('ArrowUp');
    expect(await height()).toBe(was - 16);
    await page.keyboard.press('ArrowDown');
    expect(await height()).toBe(was);
    was = await height();
    let grip = await box(handle);
    await page.mouse.move(grip.x + grip.width / 2, grip.y + 2);
    await page.mouse.down();
    await page.mouse.move(grip.x + grip.width / 2 + 60, grip.y + 2 + 70, { steps: 6 });
    await page.mouse.up();
    expect(Math.abs((await height()) - (was + 70))).toBeLessThanOrEqual(2);
    await expect(send).toBeInViewport({ ratio: 1 });
    await handle.dblclick();
    expect(await height(), 'a double click did not fit it to its content again').toBe(was);

    // ---- and beside; a window that shrinks during a drag moves the panel at its end --------------------------------
    await page.setViewportSize({ width: 1600, height: 900 });
    await expect(panel).toHaveAttribute('data-placement', 'side');
    const width = async () => Math.round((await box(panel)).width);
    const wide = await width();
    await handle.focus();
    await page.keyboard.press('ArrowLeft');
    expect(await width()).toBe(wide + 16);
    await page.keyboard.press('ArrowRight');
    expect(await width()).toBe(wide);
    grip = await box(handle);
    await page.mouse.move(grip.x + 3, grip.y + 300);
    await page.mouse.down();
    await page.mouse.move(grip.x + 3 - 40, grip.y + 300, { steps: 4 });
    expect(Math.abs((await width()) - (wide + 40))).toBeLessThanOrEqual(2);
    await page.setViewportSize({ width: 700, height: 900 });
    await page.waitForTimeout(300);
    await expect(panel, 'the panel moved under the pointer').toHaveAttribute('data-placement', 'side');
    await page.mouse.up();
    await expect(panel).toHaveAttribute('data-placement', 'top');

    // ---- answered above, then beside -------------------------------------------------------------------------------
    await expect(reply).toHaveValue('because of speed');
    await send.click();
    await expect.poll(async () => (await terminalNow(term)).text.replace(/\n/g, ''), { timeout: 20_000, message: 'the answer given above never reached the terminal' })
      .toContain(`answer-${token}=b|because of speed`);
    await expect(card).toContainText(`Which store for two ${token}?`);
    await page.setViewportSize({ width: 1600, height: 900 });
    await expect(panel).toHaveAttribute('data-placement', 'side');
    // The recommended option is the one chosen to begin with; the other one is the user's.
    await expect(card.locator('button[data-option="a"]')).toHaveAttribute('aria-pressed', 'true');
    await card.locator('button[data-option="b"]').click();

    // ---- a very small window, and back --------------------------------------------------------------------------------
    await page.setViewportSize({ width: 560, height: 440 });
    await expect(panel).toHaveAttribute('data-placement', 'top');
    await expect(send).toBeInViewport({ ratio: 1 });
    const title = card.locator('.title');
    await title.scrollIntoViewIfNeeded();
    await expect(title).toBeInViewport({ ratio: 1 });
    await shoot('560x440-top');
    await page.setViewportSize({ width: 1600, height: 900 });
    await expect(panel).toHaveAttribute('data-placement', 'side');
    await expect(card.locator('button[data-option="b"]'), 'the choice was lost on the way').toHaveAttribute('aria-pressed', 'true');
    await send.click();
    await expect.poll(async () => (await terminalNow(term)).text.replace(/\n/g, ''), { timeout: 20_000, message: 'the answer given beside never reached the terminal' })
      .toMatch(new RegExp(`answer-${token}=b\\|because of speed.*answer-${token}=b(?!\\|because)`));
    await expect(panel.getByTestId('notice-column-caught-up')).toBeVisible();
    // Nothing left: it goes by itself (question-panel-close).
    await expect(panel).toHaveCount(0, { timeout: 10_000 });

    // ---- the terminal is the one from the start, and takes typing -------------------------------------------------------
    expect((await terminalNow(term)).resizes, 'the terminal was remounted').toBeGreaterThan(0);
    await term.click();
    await page.keyboard.type(`'typed-' + '${token}'`);
    await page.keyboard.press('Enter');
    await expect.poll(async () => (await terminalNow(term)).text, { timeout: 20_000 }).toContain(`typed-${token}`);

    // ---- a tall panel of the terminal's own, under the question: a tab of the pane, and the terminal keeps its rows ------
    // The panel went with the last answer, so a third question opens it again; it is withdrawn at the end.
    await page.keyboard.type(`${ask('three')} | Out-Null; Write-Host 'asked3-${token}'`);
    await page.keyboard.press('Enter');
    await expect.poll(async () => (await terminalNow(term)).text, { timeout: 30_000 }).toContain(`asked3-${token}`);
    await page.locator(active).getByTestId('post-marker').first().click();
    await expect(card).toContainText(`Which store for three ${token}?`, { timeout: 15_000 });
    await term.click();
    const untabbed = await terminalNow(term);
    const data = join(dir, 'tall.json');
    writeFileSync(data, JSON.stringify({ markdown: Array.from({ length: 60 }, (_, i) => `${i + 1}. step ${i + 1}`).join('\n') }));
    await page.keyboard.type(`Get-Content -Raw ${psQuote(data)} | & ${psQuote(bc)} surface post tall-${token} --kind markdown --title Steps --placement panel --data -`);
    await page.keyboard.press('Enter');
    const tab = (kind: 'cli' | 'surface') => page.locator(`${active} [data-testid="pane-tab"][data-tab-kind="${kind}"]`);
    const steps = page.locator(`${active} [data-testid="pane-panel-view"]`);
    await expect(tab('surface')).toContainText('Steps', { timeout: 30_000 });
    await expect(tab('surface')).toHaveAttribute('aria-selected', 'true');
    await expect(steps).toContainText('step 1');
    await page.waitForTimeout(400);
    // A terminal with a panel tab has the whole pane, no longer a card in a transcript: it may gain rows, never lose them.
    const behind = await terminalNow(term);
    expect(behind.rows, 'the panel took rows from the terminal').toBeGreaterThanOrEqual(untabbed.rows);
    // Going between the tabs leaves it as it is: its program sees no resize.
    await tab('cli').locator('.glyph.own').click();
    await expect(tab('cli')).toHaveAttribute('aria-selected', 'true');
    await expect(steps).toHaveCount(0);
    await page.waitForTimeout(400);
    const infront = await terminalNow(term);
    await tab('surface').getByText('Steps').click();
    await expect(steps).toContainText('step 1');
    await page.waitForTimeout(400);
    const again = await terminalNow(term);
    for (const [when, now] of [['in front', infront], ['behind again', again]] as const) {
      expect({ rows: now.rows, resizes: now.resizes }, `the terminal was resized by its tab (${when})`)
        .toEqual({ rows: behind.rows, resizes: behind.resizes });
    }
    await page.setViewportSize({ width: 700, height: 900 });
    await expect(panel).toHaveAttribute('data-placement', 'top');
    await page.waitForTimeout(400);
    await shoot('700x900-top-with-panel-tab');
    /** How much of `of` is inside the tiles' area, and how far it hangs out below it. */
    const roomOf = async (of: Locator) => {
      const [room, shown] = [await box(tiles), await box(of)];
      const bottom = room.y + room.height;
      return { height: Math.min(bottom, shown.y + shown.height) - Math.max(room.y, shown.y), over: shown.y + shown.height - bottom };
    };
    const panelRoom = await roomOf(steps);
    expect(panelRoom.height, 'the question left the panel no room').toBeGreaterThan(160);
    expect(panelRoom.over, 'the tall panel hangs out of its pane').toBeLessThanOrEqual(1);
    await tab('cli').locator('.glyph.own').click();
    await expect(tab('cli')).toHaveAttribute('aria-selected', 'true');
    await expect(steps).toHaveCount(0);
    await shoot('700x900-top-terminal-tab');
    expect((await roomOf(term)).height, 'the panel left the terminal no room').toBeGreaterThan(160);
    await term.click();
    await page.keyboard.type(`& ${psQuote(bc)} notice withdraw --key ${token}-three`);
    await page.keyboard.press('Enter');
  });
});
