// A phone in a landscape video: the mobile client runs in a phone-sized iframe (its own viewport,
// so its media queries see a phone), drawn as a handset beside an optional caption panel, with
// real touch input dispatched through CDP (headless Chromium has no touch screen of its own).
//
//   import {openPhone, tap, swipe} from '../../lib/phone.mjs';
//   const phone = await openPhone(d.page, `${d.env.UPSTREAM_URL}mobile.html`, {title: 'On your phone'});
//   await tap(d.page, phone.locator('.card').first());
//   await swipe(d.page, phone.locator('.card').first(), {dx: -260});
//
// `phone` is a Playwright FrameLocator for the app; locators inside it resolve in the iframe and
// their boxes are page coordinates, which is what the touch helpers dispatch at.
import {glide} from './beagle.mjs';

const FRAME_ID = '__phone_app';
/** With `desk` (a window's URL) the desktop app stands beside the handset, live as well. */
export const DESK_ID = '__phone_desk';

export async function openPhone(page, url, {width = 390, height = 844, scale, title = '', sub = '', side = 'left', desk = ''} = {}) {
  const vp = page.viewportSize();
  // Fit the handset (screen + 2x14px bezel) into the take's height with a margin.
  const s = scale ?? Math.min(1, (vp.height - 48) / (height + 28));
  const html = `<!doctype html><html><head><meta charset="utf-8"><style>
    html,body{margin:0;height:100%;background:#0f1117;color:#e6e8ef;font-family:Inter,'Noto Sans',system-ui,sans-serif;overflow:hidden}
    .stage{display:flex;height:100%;align-items:center;justify-content:center;gap:${desk ? 48 : 72}px;flex-direction:${side === 'left' ? 'row' : 'row-reverse'}}
    .hand{width:${width + 28}px;height:${height + 28}px;transform:scale(${s});transform-origin:center;flex:none;
      margin:${-((height + 28) * (1 - s)) / 2}px ${-((width + 28) * (1 - s)) / 2}px;
      border-radius:54px;background:#1b1e27;box-shadow:0 0 0 2px #2c313d,0 30px 80px rgba(0,0,0,.6);padding:14px;box-sizing:border-box;position:relative}
    .hand iframe{width:${width}px;height:${height}px;border:0;border-radius:40px;background:#000;display:block}
    .text{max-width:440px}
    .text h1{font-size:40px;line-height:1.15;margin:0 0 16px;font-weight:700}
    .desk{width:820px;height:512px;flex:none;border-radius:10px;overflow:hidden;box-shadow:0 0 0 1px #2c313d,0 30px 80px rgba(0,0,0,.6)}
    .desk iframe{width:1440px;height:900px;border:0;transform:scale(.5694);transform-origin:0 0;display:block}
    .text p{font-size:22px;line-height:1.45;margin:0;color:#aab0c0}
  </style></head><body><div class="stage">
    <div class="hand"><iframe id="${FRAME_ID}" src="${url}" allow="clipboard-read; clipboard-write"></iframe></div>
    ${title || sub ? `<div class="text"><h1 id="__phone_title">${title}</h1><p id="__phone_sub">${sub}</p></div>` : ''}
    ${desk ? `<div class="desk"><iframe id="${DESK_ID}" src="${desk}"></iframe></div>` : ''}
  </div></body></html>`;
  await page.setContent(html, {waitUntil: 'load'});
  // Touch: on for the page (and its iframe) through CDP.
  const cdp = await page.context().newCDPSession(page);
  await cdp.send('Emulation.setTouchEmulationEnabled', {enabled: true, maxTouchPoints: 5});
  await cdp.send('Emulation.setEmitTouchEventsForMouse', {enabled: true, configuration: 'mobile'});
  page.__phoneCdp = cdp;
  return page.frameLocator(`#${FRAME_ID}`);
}

/** Change the caption beside the handset. */
export async function phoneCaption(page, title, sub = '') {
  await page.evaluate(([t, s]) => {
    const h = document.getElementById('__phone_title'); if (h) h.textContent = t;
    const p = document.getElementById('__phone_sub'); if (p) p.textContent = s;
  }, [title, sub]);
}

async function centre(locator) {
  await locator.waitFor({state: 'visible', timeout: 15_000});
  const b = await locator.boundingBox();
  return {x: b.x + b.width / 2, y: b.y + b.height / 2, box: b};
}

const touch = (page, type, points) => page.__phoneCdp.send('Input.dispatchTouchEvent', {
  type, touchPoints: points.map(([x, y]) => ({x: Math.round(x), y: Math.round(y), radiusX: 8, radiusY: 8, force: 1})),
});

/** A finger tap on an element (the cursor dot glides there first, so the viewer sees where). */
export async function tap(page, locator, {hold = 90} = {}) {
  const {x, y} = await centre(locator);
  await glide(page, x, y);
  await touch(page, 'touchStart', [[x, y]]);
  await page.waitForTimeout(hold);
  await touch(page, 'touchEnd', []);
  await page.waitForTimeout(250);
}

/** Drag a finger across an element: dx/dy in page px, over `ms`. */
export async function swipe(page, locator, {dx = -240, dy = 0, ms = 380, steps = 14, from} = {}) {
  const c = await centre(locator);
  const x0 = from ? c.box.x + from.x : c.x;
  const y0 = from ? c.box.y + from.y : c.y;
  await glide(page, x0, y0);
  await touch(page, 'touchStart', [[x0, y0]]);
  for (let i = 1; i <= steps; i++) {
    const t = i / steps;
    await touch(page, 'touchMove', [[x0 + dx * t, y0 + dy * t]]);
    await page.mouse.move(x0 + dx * t, y0 + dy * t);
    await page.waitForTimeout(ms / steps);
  }
  await touch(page, 'touchEnd', []);
  await page.waitForTimeout(300);
}

/** Two-finger pinch centred on an element: factor > 1 zooms in. */
export async function pinch(page, locator, {factor = 1.6, ms = 500, steps = 12, gap = 60} = {}) {
  const {x, y} = await centre(locator);
  await touch(page, 'touchStart', [[x - gap / 2, y], [x + gap / 2, y]]);
  for (let i = 1; i <= steps; i++) {
    const g = (gap / 2) * (1 + (factor - 1) * (i / steps));
    await touch(page, 'touchMove', [[x - g, y], [x + g, y]]);
    await page.waitForTimeout(ms / steps);
  }
  await touch(page, 'touchEnd', []);
  await page.waitForTimeout(300);
}

/** The handset's screen off (dark) or on. */
export const phoneScreen = (page, on) => page.evaluate(([id, on]) => {
  const f = document.getElementById(id);
  f.style.transition = 'opacity 500ms';
  f.style.opacity = on ? '1' : '0';
}, [FRAME_ID, on]);
