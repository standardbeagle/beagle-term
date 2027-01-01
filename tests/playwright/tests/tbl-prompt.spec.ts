// e2e: linux
/**
 * `… | tbl` at a PowerShell prompt of the user's own (docs/features/tbl.md), end to end: the terminal BeagleTerm starts has
 * the command, the table opens beside it, and with -PassThru the ticked rows' own objects go back down the pipeline.
 *
 *   1. the table stands beside the prompt, sorts by a heading (numbers as numbers), and has no tick column without -PassThru;
 *   2. -PassThru: rows ticked with the keyboard, the page reloaded meanwhile, "Use ticked rows": the prompt gets the objects;
 *   3. × closes the table in one press, and the prompt gets nothing and says so;
 *   4. Ctrl+C at the prompt ends the wait at once, and the table no longer offers its button;
 *   5. pictures at two widths, light and dark, in `test-results/tbl-shots/`.
 *
 * The prompt is a user's, not one with -NoProfile (which BeagleTerm leaves alone), with an empty profile folder of its own
 * (fixtures/own-prompt.ts).
 *
 * On Linux a dev build has no bctl beside its session server, which a package always has: the spec builds it there.
 */
import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, rmSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { addDesktop, closeAllSessions, textarea } from '../fixtures';
import { ownPrompt, type OwnPrompt } from '../fixtures/own-prompt';

const active = '.desktop-content:not(.hidden)';
const repo = resolve(__dirname, '../../..');
const SHOTS = join(repo, 'test-results/tbl-shots');
/** Where the daemon run-e2e starts finds its tools. */
const daemonDir = join(repo, 'src/BeagleTerm.SessionServer/bin/Debug/net10.0');
const bctl = join(daemonDir, process.platform === 'win32' ? 'bctl.exe' : 'bctl');

const table = (page: Page) => page.locator(`${active} [data-testid="panel-host"] [data-testid="surface-tbl"]`);
const use = (page: Page) => table(page).getByTestId('use-ticked');
const tickOf = (page: Page, row: string) => table(page).getByRole('checkbox', { name: `Tick ${row}`, exact: true });

/** What the terminal shows, wrapped lines joined. */
const screen = (page: Page) => page.evaluate((selector) => [...document.querySelectorAll(selector)].map((el) => {
  const term = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number;
    getLine(i: number): { isWrapped: boolean; translateToString(trim?: boolean): string } | undefined } } } }).__beagleXterm;
  if (!term) return '';
  const b = term.buffer.active;
  return Array.from({ length: b.length }, (_, i) => b.getLine(i)).map((l) => (l?.isWrapped ? '' : '\n') + (l?.translateToString(true) ?? '')).join('');
}).join('\n'), `${active} .xterm`);

/** Terminals in front that are drawn wider than their pane: one that has just appeared follows its box only after a pause (docs/states/terminal-first-box.md). */
const widerThanPane = (page: Page) => page.evaluate((selector) => [...document.querySelectorAll(selector)].filter((el) => {
  const box = el.closest('.pty-container')?.getBoundingClientRect().width ?? 0;
  return box > 0 && (el.querySelector('.xterm-screen')?.getBoundingClientRect().width ?? 0) > box + 1;
}).length, `${active} .xterm`);

async function type(page: Page, line: string): Promise<void> {
  await page.locator(`${active} .xterm-helper-textarea`).last().focus();
  await page.keyboard.type(line);
  await page.keyboard.press('Enter');
}

/** A desktop whose one pane is a PowerShell terminal at its prompt: opened by a shell beside it, which then leaves. */
async function openPrompt(page: Page, own: OwnPrompt): Promise<void> {
  await closeAllSessions();
  own.hold();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  await addDesktop(page);
  await textarea(page).fill('/tile bash --norc --noprofile');
  await textarea(page).press('Enter');
  await expect.poll(() => screen(page), { timeout: 30_000, message: 'the first shell did not come to its prompt' }).toMatch(/\$ *$/m);
  // The pane is named by the terminal's own id: TMUX_PANE is set only where the tmux shim is, which a Linux dev build lacks.
  await type(page, `TMUX_PANE=$BEAGLE_PROCESS_ID '${bctl}' term split --template ${own.template} --name Prompt && exit`);
  const rows = page.locator('.children[data-active] [data-testid="process-row"]');
  const row = rows.filter({ hasText: 'Prompt' });
  await expect(row, 'the terminal was not opened').toHaveCount(1, { timeout: 30_000 });
  await row.click();
  await expect.poll(() => screen(page), { timeout: 30_000, message: 'the window does not show the new terminal' }).toContain(own.waiting);
  // The first shell ends well meanwhile, and its row is dismissed if it has not left by itself.
  await expect(async () => {
    const dismiss = page.locator('.children[data-active] [data-testid="ended-tile-dismiss"]');
    if (await dismiss.count()) await dismiss.first().click({ timeout: 2_000 });
    await expect(rows.filter({ hasText: 'bash' })).toHaveCount(0, { timeout: 1_000 });
  }, 'the first shell is still there').toPass({ timeout: 30_000 });
  await expect(page.locator(`${active} .xterm`), 'the prompt is not alone in front').toHaveCount(1, { timeout: 15_000 });
  await expect(page.locator(`${active} .xterm`)).toBeVisible();
  own.release();
  // Before PowerShell reads the terminal itself, Enter arrives as a line feed, which only adds a line.
  await expect.poll(() => screen(page), { timeout: 30_000, message: 'PowerShell did not come to an empty prompt' }).toMatch(/^PS .*> *$/m);
  await type(page, "function prompt { 'PS> ' }; 'pro' + 'file=' + $PROFILE; 'rea' + 'dy=' + (Get-Command tbl -ErrorAction Ignore).ResolvedCommandName");
  await expect.poll(() => screen(page), { timeout: 30_000, message: 'the prompt has no tbl command' }).toContain('ready=Show-BeagleTable');
  expect(await screen(page), 'the terminal does not have the empty profile folder').toContain(`profile=${own.profileFolder}/`);
}

const ITEMS = "10,9,30 | % { [pscustomobject]@{ Name = \"item$_\"; Size = $_ } }";

test.use({ actionTimeout: 20_000, screenshot: 'only-on-failure' });

test.describe('tbl at the user\'s own PowerShell prompt', () => {
  test.setTimeout(300_000);
  let built = false;
  let own: OwnPrompt;

  test.beforeAll(() => {
    test.setTimeout(240_000);
    if (!existsSync(bctl)) {
      execFileSync('go', ['build', '-o', bctl, '.'], { cwd: join(repo, 'tools/bctl'), timeout: 180_000, stdio: 'pipe' });
      built = true;
    }
    own = ownPrompt();
  });
  test.afterAll(() => {
    own?.dispose();
    if (built) rmSync(bctl, { force: true });
  });
  test.afterEach(async () => { await closeAllSessions().catch(() => {}); });

  test('a table beside the prompt; ticked rows return their objects; × and Ctrl+C return nothing', async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await openPrompt(page, own);

    // ---- 1. beside the prompt, sorted by a heading ---------------------------------------------------------------
    await type(page, `${ITEMS} | tbl`);
    await expect(table(page), 'the table did not open beside the prompt').toBeVisible({ timeout: 30_000 });
    await expect(page.locator(`${active} .xterm`).last(), 'the table covers the prompt').toBeVisible();
    // Its share of a laptop's window is narrower than the size at which another pane becomes a glance; a panel's glance is empty.
    await page.setViewportSize({ width: 1280, height: 800 });
    await expect.poll(() => table(page).evaluate((el) => el.closest('[data-testid="layout-pane"]')?.getAttribute('data-pane-mode')),
      { message: 'the table is an empty glance beside the prompt' }).toBe('live');
    await expect(table(page)).toBeVisible();
    await page.setViewportSize({ width: 1440, height: 900 });
    await expect(table(page).getByRole('checkbox')).toHaveCount(0);
    await expect(use(page)).toHaveCount(0);
    const names = () => table(page).locator('tbody tr').evaluateAll((rows) => rows.map((r) => r.querySelector('td:not(.tick)')!.textContent!.trim()));
    expect(await names()).toEqual(['item10', 'item9', 'item30']);
    await table(page).getByRole('button', { name: 'Size' }).click();
    await expect.poll(names, { message: 'the numbers did not sort as numbers' }).toEqual(['item9', 'item10', 'item30']);

    // ---- 2. -PassThru: the keyboard ticks, a reload, and the objects come back ------------------------------------
    await type(page, `$got = ${ITEMS} | tbl -PassThru; 'GOT=' + ($got.Name -join ',') + ' SUM=' + ($got.Size | Measure-Object -Sum).Sum`);
    await expect(use(page), 'the table does not wait for ticks').toBeDisabled({ timeout: 30_000 });
    await page.reload();
    await expect(use(page), 'the wait did not survive the reload').toBeDisabled({ timeout: 60_000 });
    await tickOf(page, 'item10').focus();
    await page.keyboard.press('Space');
    await page.keyboard.press('End');
    await expect(tickOf(page, 'item30')).toBeFocused();
    await page.keyboard.press('Space');
    await expect(table(page).getByTestId('table-pick')).toContainText('2 of 3 ticked');
    await page.keyboard.press('Tab');
    await expect(use(page), 'the button is not one Tab away from the ticks').toBeFocused();
    await page.keyboard.press('Enter');
    await expect.poll(() => screen(page), { timeout: 30_000, message: 'the objects did not come back' }).toContain('GOT=item10,item30 SUM=40');
    await expect(table(page).getByTestId('table-pick')).toHaveAttribute('data-state', 'returned');
    await expect(use(page)).toBeDisabled();

    // ---- 3. × in one press ---------------------------------------------------------------------------------------
    await type(page, `$got = ${ITEMS} | tbl -PassThru; 'CLOSED=' + @($got).Where({ $_ }).Count`);
    await expect(table(page).getByTestId('table-pick')).toHaveAttribute('data-state', 'waiting', { timeout: 30_000 });
    await page.locator(`${active} [data-testid="panel-host"]`).locator('[data-panel-close]').first().click();
    await expect(table(page)).toHaveCount(0);
    await expect.poll(() => screen(page), { timeout: 30_000, message: 'the prompt still waits on a closed table' }).toContain('CLOSED=0');
    expect(await screen(page)).toContain('The table was closed.');

    // ---- 4. Ctrl+C -----------------------------------------------------------------------------------------------
    await type(page, `${ITEMS} | tbl -PassThru`);
    await expect(table(page).getByTestId('table-pick')).toHaveAttribute('data-state', 'waiting', { timeout: 30_000 });
    await page.locator(`${active} .xterm-helper-textarea`).last().focus();
    await page.keyboard.press('Control+c');
    await expect(table(page).getByTestId('table-pick'), 'the table still offers its rows').toHaveAttribute('data-state', 'cancelled', { timeout: 15_000 });
    await type(page, "'pro' + 'mpt works'");
    await expect.poll(() => screen(page), { timeout: 15_000, message: 'Ctrl+C did not give the prompt back' }).toContain('prompt works');
  });

  for (const colorScheme of ['light', 'dark'] as const) {
    for (const width of [1440, 820]) {
      test(`pictures at ${width}, ${colorScheme}`, async ({ browser, baseURL }, testInfo) => {
        mkdirSync(SHOTS, { recursive: true });
        const context = await browser.newContext({ baseURL, colorScheme, viewport: { width: 1440, height: 900 } });
        const page = await context.newPage();
        const shoot = async (name: string) => {
          const path = join(SHOTS, `${name}-${width}-${colorScheme}.png`);
          await expect.poll(() => widerThanPane(page), { timeout: 10_000, message: 'the terminal stays wider than its pane' }).toBe(0);
          await page.screenshot({ path });
          await testInfo.attach(name, { path, contentType: 'image/png' });
        };
        try {
          await openPrompt(page, own);
          await page.setViewportSize({ width, height: width === 820 ? 720 : 900 });
          await type(page, 'Clear-Host');
          await type(page, 'Get-Process | Sort-Object WS -Descending | tbl -PassThru | Select-Object Id, ProcessName');
          // At 820 the pane has no room for both, so the table is its tab, in front.
          const shown = page.locator(`${active} [data-testid="surface-tbl"]`);
          await expect(shown.getByTestId('use-ticked')).toBeVisible({ timeout: 30_000 });
          await shoot('1-table');
          const ticks = shown.locator('tbody input[type="checkbox"]');
          await ticks.nth(0).click();
          await ticks.nth(2).click();
          await expect(shown.getByTestId('table-pick')).toContainText('2 of ');
          await shoot('2-ticked');
          await shown.getByTestId('use-ticked').click();
          await expect(shown.getByTestId('table-pick')).toHaveAttribute('data-state', 'returned', { timeout: 15_000 });
          await expect.poll(() => screen(page), { timeout: 15_000 }).toContain('2 objects returned to your prompt.');
          await shoot('3-returned');
        } finally { await context.close(); }
      });
    }
  }
});
