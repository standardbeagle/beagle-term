// The image viewer offers zoom only when zooming would change something (#178).
import {installCursor, openApp, runCommand, newDesktop, showDesktop, clickButton, clickOn, spotlight, say} from '../../lib/beagle.mjs';
import {stackSh, bridgeLoopback} from '../../lib/stack.mjs';

const MAKE = `cd ~/beagle-demo && python3 - <<'PY'
from PIL import Image, ImageDraw
def card(w, h, path, label):
    im = Image.new('RGB', (w, h), (16, 34, 58)); d = ImageDraw.Draw(im)
    for i in range(0, w, max(8, w // 24)): d.line([(i, 0), (i, h)], fill=(30, 60, 96))
    for j in range(0, h, max(8, h // 16)): d.line([(0, j), (w, j)], fill=(30, 60, 96))
    d.ellipse([w*0.3, h*0.2, w*0.7, h*0.8], outline=(255, 204, 51), width=max(2, w // 200))
    d.text((12, 10), label, fill=(223, 233, 245)); im.save(path)
card(220, 150, 'badge.png', 'badge.png 220x150')
card(3200, 2000, 'architecture.png', 'architecture.png 3200x2000')
PY`;

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await stackSh(MAKE).catch((e) => console.log('  viewer: make:', e.message));
  await bridgeLoopback(page);
  // The restored desktop may have a terminal in front (no "Enter command"): wait for the app, not a ready bar.
  await openApp(page, d.env.UPSTREAM_URL, {ready: 'app'});
  const desk = await newDesktop(page);
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  d.mark('go');
  await showDesktop(page, desk);
  await runCommand(page, 'beaglectl viewer open badge.png');
  await page.waitForTimeout(1500);
  d.mark('small');
  const zoomUi = page.locator('[data-testid="image-zoom-toggle"], [data-testid="image-zoom-in"]');
  console.log(`  viewer: small image zoom controls = ${await zoomUi.count()}`);
  await say(d, 'n15');
  await clickButton(page, 'Close');
  await page.waitForTimeout(800);
  await showDesktop(page, desk);
  await runCommand(page, 'beaglectl viewer open architecture.png');
  await page.waitForTimeout(1500);
  d.mark('large');
  console.log(`  viewer: large image zoom controls = ${await zoomUi.count()}`);
  const n16 = say(d, 'n16', {wait: false});
  if (await zoomUi.count()) {
    await spotlight(page, zoomUi.first(), {ms: 1800});
    await page.waitForTimeout(1200);
    await clickOn(page, zoomUi.first());
  }
  await n16;
  await d.sleep(1500);
  await clickButton(page, 'Close');
  await d.sleep(600);
};
