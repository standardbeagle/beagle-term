/** A spec that also makes a film to show: BEAGLE_E2E_CLIP=<folder> records it with captions, at a pace a person can follow. */
import os from 'node:os';
import type { Browser, Page } from '@playwright/test';
import { waitForSession } from './index';

export const CLIP = process.env.BEAGLE_E2E_CLIP;

/** Words under the picture, and time to read them; nothing without a recording. */
export async function say(page: Page, text: string, seconds = 6) {
  if (!CLIP) return;
  await page.evaluate((text) => {
    const id = 'e2e-caption';
    const el = document.getElementById(id) ?? document.body.appendChild(Object.assign(document.createElement('div'), { id }));
    el.style.cssText = 'position:fixed;left:50%;bottom:28px;transform:translateX(-50%);z-index:2147483647;max-width:78%;padding:12px 20px;border-radius:10px;background:#0b1512;color:#fff;font:600 21px/1.35 system-ui;text-align:center;pointer-events:none;box-shadow:0 4px 24px #0009';
    el.textContent = text;
  }, text);
  await page.waitForTimeout(seconds * 1000);
}
/** A film for other people does not name the machine it was made on. */
const hideHost = (page: Page) => page.addInitScript((name) => {
  const hide = () => {
    const texts = document.createTreeWalker(document.documentElement, NodeFilter.SHOW_TEXT);
    for (let t = texts.nextNode(); t; t = texts.nextNode()) {
      if (t.nodeValue?.includes(name)) t.nodeValue = t.nodeValue.replaceAll(name, 'workbench');
      // A narrow prompt shortens it in the middle.
      const [, start, end] = /^\s*(\S+)…(\S+)\s*$/.exec(t.nodeValue ?? '') ?? [];
      if (start && name.startsWith(start) && name.endsWith(end)) t.nodeValue = 'workbench';
    }
  };
  new MutationObserver(hide).observe(document, { childList: true, subtree: true, characterData: true });
}, os.hostname());
export const shot = async (page: Page, name: string) => { if (CLIP) await page.screenshot({ path: `${CLIP}/${name}.png` }); };

/** A window of its own that is filmed until its context closes; null without a recording. */
export async function filmed(browser: Browser, baseURL: string | undefined): Promise<Page | null> {
  if (!CLIP) return null;
  const size = { width: 1280, height: 800 };
  const context = await browser.newContext({ baseURL, viewport: size, recordVideo: { dir: CLIP, size } });
  const page = await context.newPage();
  await hideHost(page);
  await waitForSession(page, '/');
  return page;
}
