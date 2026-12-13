// Proves that every URL the old sites published still answers in this build, the way GitHub Pages
// would serve it: `/x/` from `x/index.html`, `/x` from `x.html` or (with a 301 to `/x/`) `x/index.html`.
// A page that is an Astro redirect stub (meta refresh) is followed to its destination, which must exist.
//
//   node scripts/check-old-urls.mjs            # the snapshot in scripts/old-urls.txt
//   node scripts/check-old-urls.mjs --live     # also fetch the live sitemaps now and check those URLs
//
// Run after `npm run build`. Exit 1 when any URL would 404.
import { existsSync, readFileSync, statSync } from 'node:fs';

const SITE = 'https://dev.standardbeagle.com';
const BASE = '/beagle-term';
const dist = new URL('../dist/', import.meta.url);
const LIVE_SITEMAPS = [`${SITE}${BASE}/sitemap.xml`, `${SITE}${BASE}/guide/sitemap-0.xml`, `${SITE}${BASE}/sitemap-0.xml`];

const fromFile = readFileSync(new URL('old-urls.txt', import.meta.url), 'utf-8')
  .split('\n')
  .map((l) => l.trim())
  .filter((l) => l && !l.startsWith('#'));

let urls = [...fromFile];
if (process.argv.includes('--live')) {
  for (const sm of LIVE_SITEMAPS) {
    try {
      const res = await fetch(sm);
      if (!res.ok) continue;
      const locs = [...(await res.text()).matchAll(/<loc>([^<]+)<\/loc>/g)].map((m) => m[1]);
      console.log(`live ${sm}: ${locs.length} URLs`);
      urls.push(...locs);
    } catch (e) {
      console.warn(`live ${sm}: ${e.message}`);
    }
  }
}
urls = [...new Set(urls)];

const isFile = (rel) => {
  const u = new URL(rel, dist);
  return existsSync(u) && statSync(u).isFile();
};

/** What GitHub Pages serves for a path under the base: [status, file] or [404]. */
function serve(path) {
  const rel = decodeURIComponent(path.replace(/^\//, ''));
  if (rel === '' || rel.endsWith('/')) return isFile(`${rel}index.html`) ? [200, `${rel}index.html`] : [404];
  if (isFile(rel)) return [200, rel];
  if (isFile(`${rel}.html`)) return [200, `${rel}.html`];
  if (isFile(`${rel}/index.html`)) return [301, `${rel}/index.html`];
  return [404];
}

const redirectTarget = (file) => {
  const html = readFileSync(new URL(file, dist), 'utf-8');
  const m = html.match(/<meta\s+http-equiv="refresh"\s+content="\d+;\s*url=([^"]+)"/i);
  return m?.[1];
};

let failed = 0;
const counts = { 200: 0, 301: 0, redirect: 0 };
for (const url of urls) {
  const { pathname } = new URL(url);
  if (!pathname.startsWith(BASE)) {
    console.log(`SKIP ${url} (outside ${BASE})`);
    continue;
  }
  const [status, file] = serve(pathname.slice(BASE.length) || '/');
  if (status === 404) {
    failed++;
    console.log(`404  ${url}`);
    continue;
  }
  const target = redirectTarget(file);
  if (target) {
    const t = new URL(target, url);
    const [tStatus] = t.pathname.startsWith(BASE) ? serve(t.pathname.slice(BASE.length) || '/') : [404];
    if (tStatus === 404) {
      failed++;
      console.log(`404  ${url} -> redirect to ${t.href}, which does not exist`);
      continue;
    }
    counts.redirect++;
    console.log(`OK   ${url} -> redirect ${t.pathname}`);
    continue;
  }
  counts[status]++;
  console.log(`OK   ${url} (${status}${status === 301 ? ` to ${pathname}/` : ''})`);
}
console.log(
  `\n${urls.length} old URLs: ${counts[200]} serve 200, ${counts[301]} serve 301 to the trailing-slash URL, ${counts.redirect} redirect, ${failed} broken.`,
);
process.exit(failed ? 1 : 0);
