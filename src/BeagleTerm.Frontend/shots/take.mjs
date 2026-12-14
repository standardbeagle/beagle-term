import { chromium } from 'playwright';
const browser = await chromium.launch();
for (const c of ['before', 'after']) {
  for (const theme of ['dark']) {
    const page = await browser.newPage({ viewport: { width: 340, height: 120 }, deviceScaleFactor: 2, colorScheme: theme });
    await page.goto(`http://127.0.0.1:5399/shots/index.html?case=${c}`);
    await page.waitForSelector('#case .connection-badge', { timeout: 15000 });
    await page.waitForTimeout(300);
    if (c === 'after') await page.hover('#case .connection-badge');
    const buf = await page.locator('#case').screenshot();
    console.log(`SHOT ${c} ${buf.toString('base64')}`);
    console.log(`TITLE ${c} ${await page.locator('#case .connection-badge').getAttribute('title')}`);
  }
}
await browser.close();
