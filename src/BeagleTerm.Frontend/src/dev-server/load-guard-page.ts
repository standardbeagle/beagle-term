import { readFileSync } from 'node:fs';
import type { Plugin } from 'vite';

const TAG = '<script src="/load-guard.js"></script>';

/** The page with the guard written into it in place of the tag that asks for it. */
export function withGuard(html: string, guard: string): string {
  if (!html.includes(TAG)) throw new Error('the page does not ask for load-guard.js');
  if (/<\/script/i.test(guard)) throw new Error('load-guard.js would end its own script');
  return html.replace(TAG, () => `<script>\n${guard}</script>`);
}

/**
 * Writes `public/load-guard.js` into the pages the dev server serves. As a file of its own it is lost with the others
 * when the network changes, and the page stays blank. Built pages keep the tag: the web host's policy forbids scripts
 * written into a page.
 */
export function loadGuardPlugin(file: string): Plugin {
  return {
    name: 'beagle-load-guard',
    apply: 'serve',
    transformIndexHtml: { order: 'pre', handler: (html) => withGuard(html, readFileSync(file, 'utf8')) }
  };
}
