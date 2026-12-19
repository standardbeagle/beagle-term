#!/usr/bin/env node
/**
 * Regenerates every raster icon, .ico file and copied SVG from the sources in assets/icon/.
 *
 *   node tools/icon/build-icons.mjs
 *
 * (Once per clone: `pnpm install` in tests/playwright, which provides Chromium.)
 *
 * Sources (hand-maintained; each carries its design notes in a comment):
 *   assets/icon/beagle-term.svg           full mark on the tube-black tile, 128 px and up
 *   assets/icon/beagle-term-mid.svg       simplified beagle, heavier beam, 64 px
 *   assets/icon/beagle-term-small.svg     the beagle alone, 24-48 px
 *   assets/icon/beagle-term-tiny.svg      the beagle on the 16 px pixel grid, 16-20 px
 *   assets/icon/beagle-term-mark-small.svg  the whole mark (S, B and beagle) for the .ico's 16-48 px
 *   assets/icon/beagle-term-maskable.svg  full bleed, mark in the safe zone: the maskable 512
 *   assets/icon/beagle-term-touch.svg     full bleed, mark at desktop size: iOS 180 and the 192
 *   assets/icon/sb-mark.svg               the mark on transparent (websites, other projects)
 *   assets/icon/sb-lockup.svg             mark + "STANDARD BEAGLE", for dark backgrounds
 *   assets/icon/sb-lockup-light.svg       the same on its own dark panel, for light backgrounds
 *   site/src/brand/social-card.svg        the docs site's social card (og:image)
 *
 * Rendering goes through Playwright's Chromium, already a dev dependency for the E2E suite
 * (tests/playwright), so this adds no toolchain. Chromium implements the SVG filters the
 * glow is made of (feGaussianBlur + feBlend screen); rsvg and some other renderers draw
 * them differently, so render with this script rather than a converter.
 *
 * Every raster is rendered at its exact pixel size from the drawing meant for that size,
 * never downscaled from a big PNG: an .ico is a container of independent images, and the
 * small entries have their own art.
 */
import { readFile, writeFile, mkdir, readdir } from 'node:fs/promises';
import { existsSync } from 'node:fs';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { createRequire } from 'node:module';
import os from 'node:os';
import path from 'node:path';

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const r = (...p) => path.join(repoRoot, ...p);

// Playwright lives in tests/playwright/node_modules (run `pnpm install` there once). A bare
// import resolves from THIS file's directory, so resolve against the package that has it.
const requireFromTests = createRequire(pathToFileURL(r('tests/playwright/package.json')));
const { chromium } = requireFromTests('@playwright/test');

/** Launches Playwright's own Chromium, else the newest headless shell already in its cache. */
async function launch() {
  try {
    return await chromium.launch();
  } catch (err) {
    const cache = process.env.PLAYWRIGHT_BROWSERS_PATH || path.join(os.homedir(), '.cache', 'ms-playwright');
    const dirs = existsSync(cache) ? (await readdir(cache)).filter((d) => d.startsWith('chromium_headless_shell-')) : [];
    dirs.sort((a, b) => Number(b.split('-')[1]) - Number(a.split('-')[1]));
    for (const d of dirs) {
      for (const exe of ['chrome-headless-shell-linux64/chrome-headless-shell',
                         'chrome-headless-shell-win64/chrome-headless-shell.exe',
                         'chrome-headless-shell-mac-arm64/chrome-headless-shell',
                         'chrome-headless-shell-mac-x64/chrome-headless-shell']) {
        const p = path.join(cache, d, exe);
        if (existsSync(p)) return chromium.launch({ executablePath: p });
      }
    }
    throw err;
  }
}

const SRC = {
  full: r('assets/icon/beagle-term.svg'),
  mid: r('assets/icon/beagle-term-mid.svg'),
  small: r('assets/icon/beagle-term-small.svg'),
  tiny: r('assets/icon/beagle-term-tiny.svg'),
  markSmall: r('assets/icon/beagle-term-mark-small.svg'),
  maskable: r('assets/icon/beagle-term-maskable.svg'),
  touch: r('assets/icon/beagle-term-touch.svg'),
  lockup: r('assets/icon/sb-lockup.svg'),
  card: r('site/src/brand/social-card.svg'),
};

/** Which drawing serves a square app-icon size. */
const variantFor = (size) => (size <= 20 ? 'tiny' : size <= 48 ? 'small' : size <= 64 ? 'mid' : 'full');

/**
 * Which drawing serves an .ico entry. The Windows icon is the whole mark, letters included, at
 * every size (title bar and tray at 16-32, taskbar and Alt+Tab at 24-48, Explorer and the Start
 * menu above), so the small entries come from the letters-and-beagle drawing, not the beagle alone.
 */
const icoVariantFor = (size) => (size <= 48 ? 'markSmall' : variantFor(size));

/** Every .ico entry. 20 and 40 are the 125% DPI small and large icons Windows asks for. */
const ICO_SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256];

const svgText = {};
for (const [k, f] of Object.entries(SRC)) svgText[k] = await readFile(f, 'utf8');

function viewBoxOf(svg) {
  const m = svg.match(/viewBox="\s*0\s+0\s+([\d.]+)\s+([\d.]+)\s*"/);
  if (!m) throw new Error('svg has no 0-origin viewBox');
  return { w: Number(m[1]), h: Number(m[2]) };
}

/**
 * Renders an SVG at exactly width x height pixels on a transparent background.
 * deviceScaleFactor is pinned to 1: a HiDPI default would silently produce a 2x bitmap, and
 * an .ico entry whose declared size disagrees with its bitmap renders as garbage.
 */
async function render(page, svg, width, height = width) {
  await page.setViewportSize({ width, height });
  await page.setContent(
    `<!doctype html><meta charset="utf-8"><style>html,body{margin:0;padding:0;background:transparent}
     svg{display:block;width:${width}px;height:${height}px}</style>${svg}`,
    { waitUntil: 'load' });
  return page.screenshot({ omitBackground: true, type: 'png', clip: { x: 0, y: 0, width, height } });
}

/**
 * Assembles PNG buffers into an .ico. PNG entries are valid since Vista and keep the 256 px
 * entry small. Two format quirks: 256 is written as 0 in the one-byte size fields, and every
 * offset counts the whole directory (6 + 16*N bytes) before the first image.
 */
function buildIco(images) {
  const header = Buffer.alloc(6);
  header.writeUInt16LE(0, 0);
  header.writeUInt16LE(1, 2);
  header.writeUInt16LE(images.length, 4);
  let offset = 6 + 16 * images.length;
  const entries = images.map(({ size, data }) => {
    const e = Buffer.alloc(16);
    e.writeUInt8(size >= 256 ? 0 : size, 0);
    e.writeUInt8(size >= 256 ? 0 : size, 1);
    e.writeUInt16LE(1, 4);
    e.writeUInt16LE(32, 6);
    e.writeUInt32LE(data.length, 8);
    e.writeUInt32LE(offset, 12);
    offset += data.length;
    return e;
  });
  return Buffer.concat([header, ...entries, ...images.map((i) => i.data)]);
}

const outputs = new Map(); // abs path -> Buffer
const put = (rel, data) => outputs.set(r(rel), data);

const browser = await launch();
const page = await browser.newPage({ deviceScaleFactor: 1 });
const square = {};
// One page, so renders must run one at a time: never Promise.all() over these.
const sq = async (size, variant = variantFor(size)) => {
  const key = `${variant}@${size}`;
  square[key] ??= await render(page, svgText[variant], size);
  return square[key];
};

// --- Windows app icon (exe, window title bar, tray, taskbar, Velopack installer) -----------
const icoOf = async (sizes) => {
  const images = [];
  for (const size of sizes) images.push({ size, data: await sq(size, icoVariantFor(size)) });
  return buildIco(images);
};
const ico = await icoOf(ICO_SIZES);
put('src/BeagleTerm/beagle-term.ico', ico);
put('assets/icon/beagle-term.ico', ico);

// --- PNG sets ----------------------------------------------------------------------------
for (const size of [16, 24, 32, 48, 64, 128, 256]) put(`assets/icon/png/beagle-term-${size}.png`, await sq(size));
for (const size of [16, 32, 48, 64, 128, 256, 512]) put(`assets/icon/beagle-term-${size}.png`, await sq(size));
put('assets/icon/beagle-term.png', await sq(1024));

// --- Phone web app (/m/): full bleed; only the 512 is listed as maskable ---------------------
put('src/BeagleTerm.Frontend/public/m/apple-touch-icon.png', await render(page, svgText.touch, 180));
put('src/BeagleTerm.Frontend/public/m/icon-192.png', await render(page, svgText.touch, 192));
put('src/BeagleTerm.Frontend/public/m/icon-512.png', await render(page, svgText.maskable, 512));

// --- Favicons and site logos (copies, so a site can never drift from the app icon) ----------
// A tab draws its favicon at 16 px (32 on a HiDPI screen): the pixel-grid drawing is the one for it.
put('src/BeagleTerm.Frontend/public/favicon.svg', Buffer.from(svgText.tiny));
// The docs site (site/) copies nothing: it reads the logo and favicon from assets/icon/ by path
// (site/src/brand/brand.mjs).

// --- Social card and the demo video's brand overlay -----------------------------------------
{
  const { w, h } = viewBoxOf(svgText.card);
  put('site/public/og/beagle-term.png', await render(page, svgText.card, w, h));
}
{
  // The overlay is drawn 220 px wide over a 1440 px frame; 4x that keeps it sharp when the
  // video is scaled up.
  const { w, h } = viewBoxOf(svgText.lockup);
  const width = 880;
  put('scripts/demo-video/assets/sb-logo-light.png', await render(page, svgText.lockup, width, Math.round((width * h) / w)));
}

await browser.close();

for (const [file, data] of outputs) {
  await mkdir(path.dirname(file), { recursive: true });
  await writeFile(file, data);
  console.log(`  ${String(data.length).padStart(7)}  ${path.relative(repoRoot, file)}`);
}
