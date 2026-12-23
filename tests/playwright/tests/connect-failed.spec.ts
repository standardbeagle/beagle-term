// e2e: linux
/**
 * A machine that cannot be reached (docs/features/cli.md, Decision 7): the console says why, in the output, with what
 * to do next, and the command line goes back to the machine that works. The host name is reserved never to resolve.
 */
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand, waitForSession } from '../fixtures';

const DEAD = 'nobody@nohost.invalid';
/** The button shortens a long name; its accessible name says the whole of it. */
const ON_DEAD = /Runs on nobody@nohost\.invalid/;

test('a failed connect says why in the output and gives the command line back', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  await resetAppState(page);
  const target = page.getByTestId('console-target');
  await expect(target).toBeVisible({ timeout: 15_000 });
  const home = (await target.textContent())!.trim();

  await runCommand(page, `/workspace ${DEAD}`);

  const entry = page.locator('.desktop-content:not(.hidden) .execution-block').filter({ has: page.getByTestId('connect-failed-acts') });
  await expect(entry).toHaveCount(1, { timeout: 60_000 });
  const folded = page.locator('.desktop-content:not(.hidden) .execution-block').filter({ hasText: `Connect to ${DEAD}` });
  await expect(entry).toContainText('nohost.invalid');
  await expect(entry).toContainText(/could not be resolved/i);
  await expect(target).toHaveText(home);
  await expect(entry.getByRole('button', { name: /^Back to/ })).toHaveCount(0);

  await runCommand(page, "Write-Output ('still-' + 'here')");
  await expect(page.locator('.execution-block').filter({ hasText: 'still-here' })).toHaveCount(1, { timeout: 30_000 });

  // The next command folds the entry, which still says why; its acts are in its output.
  await expect(folded).toContainText(/could not be resolved/i);
  await folded.getByRole('button', { name: 'Expand the output' }).click();
  await entry.getByRole('button', { name: 'Edit' }).click();
  await expect(textarea(page)).toHaveValue(`/workspace ${DEAD}`);
  await expect(textarea(page)).toBeFocused();
  await expect(page.getByTestId('connect-failed-acts')).toHaveCount(0);
});

test('what is typed for the machine that failed stays aimed at it until the user moves it', async ({ browser }) => {
  test.setTimeout(120_000);
  const context = await browser.newContext();
  try {
    const page = await context.newPage();
    // The name fails to resolve in milliseconds, so the connect is held until something is typed.
    const connects: Array<() => void> = [];
    await page.routeWebSocket(/\/ws$/, (ws) => {
      const server = ws.connectToServer();
      server.onMessage((m) => ws.send(m));
      ws.onMessage((m) => {
        const text = String(m);
        if (text.includes('"type":"sm:connect"') && text.includes('nohost.invalid')) connects.push(() => server.send(m));
        else server.send(m);
      });
    });
    await waitForSession(page, '/?auto-session');
    await resetAppState(page);
    const target = page.getByTestId('console-target');
    await expect(target).toBeVisible({ timeout: 15_000 });
    const home = (await target.textContent())!.trim();

    connects.length = 0;
    await runCommand(page, `/workspace ${DEAD}`);
    await expect.poll(() => connects.length, { timeout: 15_000 }).toBe(1);
    await expect(target).toHaveAccessibleName(ON_DEAD);
    await textarea(page).fill('rm build.log');
    connects[0]();

    const acts = page.getByTestId('connect-failed-acts');
    await expect(acts).toHaveCount(1, { timeout: 60_000 });
    await expect(target).toHaveAccessibleName(ON_DEAD);
    await expect(textarea(page)).toHaveValue('rm build.log');

    await acts.getByRole('button', { name: /^Back to/ }).click();
    await expect(target).toHaveText(home);
    await expect(textarea(page)).toHaveValue('rm build.log');
  } finally {
    await context.close();
  }
});
