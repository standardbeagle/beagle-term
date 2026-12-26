// e2e: linux
/**
 * A button on a page an agent posted and does not wait on (docs/features/surfaces.md, "A press is kept on the surface"): the press is
 * marked at once, the card says who was told, pressing on sends nothing more, and it is still so after a reload. It
 * looks like the buttons of a question. In the window, and in one as wide as a phone.
 */
import { test, expect, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, waitForSession } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';

const active = '.desktop-content:not(.hidden)';
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;

test.afterEach(() => closeAllSessions().catch(() => {}));

async function posted(page: Page, id: string): Promise<void> {
  const data = JSON.stringify({ html: '<h1>Two pictures</h1><p>Which one goes in?</p>' });
  const actions = JSON.stringify([
    { id: 'ship', label: 'Looks good, add it', style: 'primary' },
    { id: 'change', label: 'Needs changes' }
  ]);
  const script = `$actions = ${psQuote(actions)}; & ${psQuote(buildBctl())} surface post ${id} --kind frame --placement panel --title 'Two pictures' `
    + `--data ${psQuote(data)} --actions $actions`;
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
  await textarea(page).press('Enter');
}

for (const [name, viewport] of [['window', { width: 1280, height: 800 }], ['phone', { width: 390, height: 844 }]] as const) {
  test(`a pressed button says it was sent, once (${name} width)`, async ({ page }) => {
    test.setTimeout(240_000);
    const id = `press-${randomUUID().slice(0, 8)}`;
    const sent: string[] = [];
    page.on('websocket', (ws) => ws.on('framesent', (f) => {
      if (String(f.payload).includes('"surface:action"')) sent.push(String(f.payload));
    }));
    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await posted(page, id);
    const card = page.locator(`${active} [data-testid="surface-${id}"]`);
    await expect(card, 'the page never reached the window').toBeVisible({ timeout: 60_000 });
    await page.setViewportSize(viewport);

    const ship = card.getByRole('button', { name: 'Looks good, add it' });
    const change = card.getByRole('button', { name: 'Needs changes' });
    const told = card.getByTestId('surface-told');
    // The rail takes a moment to fold in a window this narrow.
    if (name === 'phone') await expect.poll(async () => (await page.locator('.sidebar').first().boundingBox())!.width).toBeLessThan(60);
    await page.screenshot({ path: test.info().outputPath(`button-${name}-1-open.png`) });
    await ship.click();
    await expect(told).toContainText('Looks good, add it');
    await expect(told).toContainText(/Sent to (pwsh|PowerShell):/);
    await expect(ship).toHaveAttribute('aria-pressed', 'true');
    await expect(change).toBeDisabled();
    await ship.click({ force: true });
    await change.click({ force: true });
    expect(sent).toHaveLength(1);
    await page.screenshot({ path: test.info().outputPath(`button-${name}-2-sent.png`) });

    // The daemon keeps it, so a window opened later shows it too.
    await page.setViewportSize({ width: 1280, height: 800 });
    await page.reload();
    await expect(told).toContainText('Looks good, add it', { timeout: 60_000 });

    // A change of mind is a step of its own.
    await page.setViewportSize(viewport);
    await card.getByRole('button', { name: 'Change answer' }).click();
    await change.click();
    await expect(told).toContainText('Needs changes');
    await expect(change).toHaveAttribute('aria-pressed', 'true');
    await expect.poll(() => sent.length).toBe(2);
    // The answer that was taken back is grey: neither its fill nor its border says "chosen".
    const paint = (b: typeof ship) => b.evaluate((el) => { const s = getComputedStyle(el); return [s.backgroundColor, s.borderColor, s.color]; });
    const grey = await page.evaluate(() => {
      const probe = document.body.appendChild(document.createElement('i'));
      probe.style.cssText = 'background:var(--bg-secondary);border:1px solid var(--border);color:var(--text-primary)';
      const s = getComputedStyle(probe);
      const is = [s.backgroundColor, s.borderColor, s.color];
      probe.remove();
      return is;
    });
    await expect.poll(() => paint(ship)).toEqual(grey);
    await page.screenshot({ path: test.info().outputPath(`button-${name}-3-changed.png`) });
  });
}
