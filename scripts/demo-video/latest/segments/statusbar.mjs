// The slim status bar's ⋯ menu, labelled Settings (and Ctrl+,), and the described power menu (#173/#176).
import {installCursor, openApp, clickOn, spotlight, say, glide, keycap} from '../../lib/beagle.mjs';

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL);
  await page.waitForTimeout(2500);
  d.mark('go');
  await clickOn(page, page.getByTestId('status-more'));
  const menu = page.getByTestId('status-more-menu');
  await menu.waitFor({timeout: 5000});
  await say(d, 'n9');
  await page.keyboard.press('Escape');
  await page.waitForTimeout(500);

  const settings = page.getByTestId('status-settings');
  await spotlight(page, settings, {ms: 1800});
  await page.waitForTimeout(600);
  await page.locator('.desktop-content:not(.hidden) .command-input textarea').click().catch(() => {});
  await keycap(page, 'Ctrl + ,');
  await page.waitForTimeout(500);
  await page.keyboard.press('Control+Comma');
  await page.getByRole('dialog', {name: /Settings/i}).waitFor({timeout: 6000}).catch(() => console.log('  statusbar: no settings dialog'));
  d.mark('settings');
  await say(d, 'n10');
  await page.keyboard.press('Escape');
  await page.waitForTimeout(600);

  await clickOn(page, page.getByTestId('status-power'));
  const power = page.getByTestId('power-menu');
  await power.waitFor({timeout: 5000}).catch(() => console.log('  statusbar: no power menu'));
  d.mark('power');
  const items = power.getByRole('menuitem');
  for (let i = 0; i < await items.count(); i++) {
    const b = await items.nth(i).boundingBox();
    if (b) await glide(page, b.x + b.width * 0.3, b.y + b.height / 2);
    await page.waitForTimeout(900);
  }
  await say(d, 'n11');
  await page.keyboard.press('Escape');
  await d.sleep(600);
};
