// Usage: node take-containers.mjs <label>  (vite serving the frontend on 127.0.0.1:5399)
import { createRequire } from 'node:module';
const require = createRequire(process.env.PW_FROM);
const { chromium } = require('@playwright/test');
const label = process.argv[2];
const browser = await chromium.launch();
const only = process.env.SHOT_CASES ? process.env.SHOT_CASES.split(',') : null;
const cases = [
  ['shell', 760, 'bottom'], ['xterm', 760, 'bottom'], ['xterm', 760, 'top'], ['fullscreen', 760, 'bottom'], ['xterm', 380, 'bottom'], ['xterm', 380, 'top']
].filter(([c, w, i]) => !only || only.includes(`${c}-${w}-${i}`));
for (const theme of ['dark', 'light']) {
  for (const [c, w, input] of cases) {
    const page = await browser.newPage({ viewport: { width: w + 40, height: 520 }, deviceScaleFactor: 1, colorScheme: theme });
    page.on('pageerror', (e) => console.error(`PAGEERROR ${c} ${e.message}\n${e.stack}`));
    page.on('console', (m) => { if (m.type() === 'error' || m.type() === 'warning') console.error(`CONSOLE ${c} ${m.text().slice(0, 400)}`); });
    await page.goto(`http://127.0.0.1:5399/shots/containers.html?case=${c}&w=${w}&theme=${theme}&input=${input}`);
    try {
      await page.waitForSelector('body[data-ready]', { timeout: 30000, state: 'attached' });
    } catch (e) {
      console.error(`NOTREADY ${c} ${(await page.content()).slice(0, 3000)}`);
      throw e;
    }
    await page.waitForTimeout(1200);
    const buf = await page.locator('#case').screenshot();
    console.log(`SHOT ${label}-${c}-${w}-${input}-${theme} ${buf.toString('base64')}`);
    await page.close();
  }
}
await browser.close();
