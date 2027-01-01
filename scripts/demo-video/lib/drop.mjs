// A real drag from the desktop: Chromium's own drag events carry files from this machine's disk, so the page reads
// what a person would drop. The pointer cannot show a drag in a headless browser; a small picture of the folder does.
import {glide} from './beagle.mjs';

/** Drag `paths` (files or folders on the recording machine) from `from` onto `target`; `label` is what the pointer carries. */
export async function dropFiles(page, target, paths, {label, icon = '\u{1F4C1}', from = {x: 1180, y: 60}} = {}) {
  await target.waitFor({state: 'visible', timeout: 15_000});
  const box = await target.boundingBox();
  const to = {x: Math.round(box.x + box.width / 2), y: Math.round(box.y + Math.min(box.height / 2, 140))};
  const cdp = await page.context().newCDPSession(page);
  const drag = (type, {x, y}) => cdp.send('Input.dispatchDragEvent', {type, x, y, data: {items: [], files: paths, dragOperationsMask: 1}});
  await page.evaluate(({label, icon, from}) => {
    const g = Object.assign(document.createElement('div'), {id: '__demo_drag', textContent: `${icon} ${label}`});
    g.style.cssText = 'position:fixed;z-index:2147483645;pointer-events:none;padding:8px 14px;border-radius:8px;background:rgba(79,140,255,.94);'
      + "color:#fff;font:600 18px Inter,'Noto Sans',system-ui,sans-serif;box-shadow:0 6px 20px rgba(0,0,0,.45);transform:translate(14px,14px)";
    const at = (e) => { g.style.left = `${e.clientX}px`; g.style.top = `${e.clientY}px`; };
    at({clientX: from.x, clientY: from.y});
    document.body.appendChild(g);
    addEventListener('mousemove', at, true);
  }, {label, icon, from});
  await glide(page, from.x, from.y, {steps: 1});
  await page.waitForTimeout(900);
  await glide(page, to.x, to.y, {steps: 60});
  await drag('dragEnter', to);
  await drag('dragOver', to);
  await page.waitForTimeout(1100);
  await drag('drop', to);
  await page.evaluate(() => document.getElementById('__demo_drag')?.remove());
  await cdp.detach();
}
