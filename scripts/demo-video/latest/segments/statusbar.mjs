// The slim status bar's ⋯ menu, and the rail's ≡ app menu: Settings (and Ctrl+,) and the described
// window acts that were the status bar's Exit… menu (#173/#176, then the app menu).
import {installCursor, openApp, clickOn, spotlight, say, glide, keycap, openMoreMenu, appMenu} from '../../lib/beagle.mjs';

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL);
  await page.waitForTimeout(2500);
  d.mark('go');
  await openMoreMenu(page);
  await say(d, 'n9');
  await page.keyboard.press('Escape');
  await page.waitForTimeout(500);

  // Settings is the first entry of the ≡ menu at the top left of the rail.
  const list = await appMenu(page);
  await spotlight(page, list.getByTestId('app-menu-settings'), {ms: 1800});
  await page.waitForTimeout(600);
  await page.keyboard.press('Escape');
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

  const power = await appMenu(page).catch((e) => { console.log('  statusbar: no app menu', e.message); return page.getByTestId('app-menu-list'); });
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
