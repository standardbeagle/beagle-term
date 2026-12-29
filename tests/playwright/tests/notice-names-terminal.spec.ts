// e2e: linux
/**
 * A notice about another terminal than its author's says so, and "Go to terminal" leads there. It led to the author's,
 * and a press while the user was there already showed nothing at all.
 *
 * Desktop 1 holds the terminal a key is wanted in ("neon"), desktop 2 the agent that posts, with bctl:
 *
 *   1. A terminal nobody has is an error to the author, and nothing is posted.
 *   2. The card's button names the terminal. Pressed on desktop 2 it opens desktop 1 and marks the terminal's frame.
 *   3. Pressed again, there already: the frame is marked again.
 *   4. A button of the notice's own (open-terminal) goes there too.
 *   5. Desktop 1 is detached: the press brings it back as a tab, and marks the terminal.
 */
import { test, expect, type Locator, type Page } from '@playwright/test';
import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { join } from 'node:path';
import { activeTab, addDesktop, closeAllSessions, desktopSidebar, selectSessionsLens, tabs, textarea, unfoldActiveDesktop } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';
import { clearQuestions, dismissQuestions } from '../fixtures/questions';
import { testTempDir, type TestTempDir } from '../fixtures/temp';

const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const processRows = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');

/** A tile that runs, as itself, each line dropped into its folder. */
async function tile(page: Page, dir: string): Promise<{ id: string; run(line: string): Promise<string> }> {
  mkdirSync(dir);
  const file = join(dir, 'agent.ps1');
  writeFileSync(file, [
    `$d = ${psQuote(dir)}`,
    `[IO.File]::WriteAllText("$d/id", $env:BEAGLE_PROCESS_ID)`,
    `Write-Host 'ready'`,
    `while ($true) { foreach ($f in (Get-ChildItem $d -Filter *.do | Sort-Object Name)) {`
      + ` $o = (& ([scriptblock]::Create([IO.File]::ReadAllText($f.FullName))) *>&1 | Out-String);`
      + ` Remove-Item $f.FullName; [IO.File]::WriteAllText($f.FullName + '.tmp', $o); Move-Item ($f.FullName + '.tmp') ($f.FullName + 'ne') };`
      + ` Start-Sleep -Milliseconds 150 }`
  ].join('; '));
  const before = await processRows(page).count();
  await textarea(page).fill(`/tile pwsh -NoProfile -File ${file}`);
  await textarea(page).press('Enter');
  await expect.poll(() => existsSync(join(dir, 'id')) && readFileSync(join(dir, 'id'), 'utf8').trim(), { timeout: 60_000, message: 'the tile never ran' }).toBeTruthy();
  await expect.poll(() => processRows(page).count(), { timeout: 30_000 }).toBeGreaterThan(before);
  let n = 0;
  return {
    id: readFileSync(join(dir, 'id'), 'utf8').trim(),
    async run(line) {
      const base = join(dir, `${String(++n).padStart(3, '0')}.do`);
      writeFileSync(`${base}.new`, line);
      renameSync(`${base}.new`, base);
      await expect.poll(() => existsSync(`${base}ne`), { timeout: 60_000, message: `never finished: ${line}` }).toBe(true);
      return readFileSync(`${base}ne`, 'utf8');
    }
  };
}

/** The mark lasts 1.4 s, so it is looked for from before the press. */
async function pressAndSeeTheMark(page: Page, button: Locator, processId: string): Promise<{ x: number; y: number; width: number; height: number }> {
  const mark = page.locator(`[data-testid="terminal-flash"][data-process-id="${processId}"]`);
  await expect(mark).toHaveCount(0, { timeout: 5_000 });
  const seen = mark.waitFor({ state: 'visible', timeout: 15_000 });
  await button.click();
  await seen;
  const box = await mark.boundingBox();
  expect(box, 'the mark went before it could be measured').not.toBeNull();
  return box!;
}

test.describe('a notice that names a terminal', () => {
  test.setTimeout(240_000);
  let tmp: TestTempDir | undefined;
  test.afterEach(async ({ page }) => {
    // The notice outlives its terminal, and a later spec's window would open the panel for it and have less room.
    await dismissQuestions(page).catch(() => {});
    await closeAllSessions().catch(() => {});
    try { tmp?.dispose(); } catch { /* a tile still exiting holds it; the run's root goes with the run */ }
    tmp = undefined;
  });

  test('its button says which and goes there, from another desktop, when there already, and when it is detached', async ({ page }, testInfo) => {
    const token = randomUUID().slice(0, 6);
    const neonName = `neon-${token}`;
    tmp = testTempDir('names-terminal');
    const project = join(tmp.path, `names-${token}`);
    mkdirSync(project);
    const ctl = (...args: string[]) => `& ${[buildBctl(), ...args].map(psQuote).join(' ')}`;
    const shoot = (name: string) => page.screenshot({ path: testInfo.outputPath(`${name}.png`) });

    await page.setViewportSize({ width: 1600, height: 900 });
    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    await clearQuestions(page);
    await selectSessionsLens(page);
    await unfoldActiveDesktop(page);
    const neon = await tile(page, join(tmp.path, 'neon'));
    expect(await neon.run(`${ctl('term', 'rename', neon.id, neonName)}; "exit=$LASTEXITCODE"`)).toContain('exit=0');
    const neonTab = (await tabs(page).nth(0).getAttribute('data-row-key'))!;
    await addDesktop(page);
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    const asker = await tile(page, join(tmp.path, 'asker'));
    const post = (terminal: string) => asker.run(`${ctl('notice', 'post', '--project', project, '--kind', 'action', '--key', token,
      '--title', `Press a key there ${token}`, '--terminal', terminal, '--action', `go=Take me:open-terminal:${neonName}`)}; "exit=$LASTEXITCODE"`);

    // ---- 1. a terminal nobody has ----------------------------------------------------------------------------------
    expect(await post(`nobody-${token}`)).not.toContain('exit=0');
    expect(await asker.run(ctl('notice', 'list', '--project', project)), 'the refused notice was posted').not.toContain(token);

    // ---- 2. from the agent's desktop ---------------------------------------------------------------------------------
    expect(await post(neonName)).toContain('exit=0');
    const card = page.getByTestId('notice-column').getByTestId('post-card');
    const go = card.getByTestId('post-owner-link');
    const open = async () => {
      await desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="inbox"]').click();
      const row = desktopSidebar(page).locator('[data-inbox-key^="project-notice:"]').filter({ hasText: token });
      await expect(row).toBeVisible({ timeout: 45_000 });
      await row.click();
      await expect(card).toContainText(`Press a key there ${token}`, { timeout: 15_000 });
    };
    await open();
    await expect(go).toHaveText(`Go to ${neonName}`);
    await shoot('button');
    await pressAndSeeTheMark(page, go, neon.id);
    await shoot('there');
    await selectSessionsLens(page);
    const neonIsInFront = () => expect(activeTab(page), 'it did not open the terminal’s desktop').toHaveAttribute('data-row-key', neonTab, { timeout: 10_000 });
    await neonIsInFront();

    // ---- 3. there already --------------------------------------------------------------------------------------------
    await open();
    const box = await pressAndSeeTheMark(page, go, neon.id);
    expect(Math.min(box.width, box.height), 'the mark is not around a terminal').toBeGreaterThan(100);
    await selectSessionsLens(page);
    await neonIsInFront();

    // ---- 4. the notice's own button -----------------------------------------------------------------------------------
    await tabs(page).nth(1).click();
    await open();
    await pressAndSeeTheMark(page, card.getByRole('button', { name: 'Take me', exact: true }), neon.id);
    await selectSessionsLens(page);
    await neonIsInFront();

    // ---- 5. its desktop is detached ------------------------------------------------------------------------------------
    expect(await post(neonName)).toContain('exit=0');
    await tabs(page).nth(1).click();
    const away = page.locator(`[data-row-key="${neonTab}"]`);
    await away.hover();
    await away.locator('.tab-close').click({ force: true });
    await expect(tabs(page)).toHaveCount(1, { timeout: 10_000 });
    await open();
    await expect(go).toHaveText(`Go to ${neonName}`);
    await pressAndSeeTheMark(page, go, neon.id);
    await shoot('back-as-a-tab');
    await selectSessionsLens(page);
    await expect(tabs(page)).toHaveCount(2, { timeout: 10_000 });
    await neonIsInFront();
  });
});
