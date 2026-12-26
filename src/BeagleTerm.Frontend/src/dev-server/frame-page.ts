import { readFileSync } from 'node:fs';
import type { IncomingMessage, ServerResponse } from 'node:http';
import type { Plugin } from 'vite';

/** The empty page programs' pages are drawn in (public/frame.html). */
export const FRAME_PAGE_PATH = '/frame.html';

/** The policy the page carries itself, which holds where no headers can be sent (the packaged window). */
export function framePolicy(html: string): string {
  const m = /<meta http-equiv="Content-Security-Policy" content="([^"]+)">/.exec(html);
  if (!m) throw new Error('public/frame.html carries no policy');
  return m[1];
}

/** What it is served with, as the web host serves it (`WebRequestPolicy.FramePageHeaders`; frame-page.test.ts holds the two together). */
export function framePageHeaders(html: string): Record<string, string> {
  return {
    'Content-Security-Policy': `sandbox allow-scripts; ${framePolicy(html)}; frame-ancestors 'self'`,
    'Referrer-Policy': 'no-referrer',
    'X-Frame-Options': 'SAMEORIGIN',
    'X-Content-Type-Options': 'nosniff',
    'Cache-Control': 'no-store'
  };
}

/** Whether an address leads to the page, in every spelling the static files after this one would still find it under. */
export function isFramePage(url: string): boolean {
  let path = url.split(/[?#]/)[0];
  try { path = decodeURIComponent(path); } catch { /* not found by anyone */ }
  return path.replace(/[\\/]+(\.[\\/]+)*/g, '/').toLowerCase() === FRAME_PAGE_PATH;
}

/** Serves it from the dev and preview servers with those headers. */
export function framePagePlugin(file: string): Plugin {
  const serve = (req: IncomingMessage, res: ServerResponse, next: () => void) => {
    if (!isFramePage(req.url ?? '')) return next();
    const html = readFileSync(file, 'utf8');
    res.setHeader('Content-Type', 'text/html; charset=utf-8');
    for (const [name, value] of Object.entries(framePageHeaders(html))) res.setHeader(name, value);
    res.end(html);
  };
  return {
    name: 'beagle-frame-page',
    configureServer: (server) => void server.middlewares.use(serve),
    configurePreviewServer: (server) => void server.middlewares.use(serve)
  };
}
