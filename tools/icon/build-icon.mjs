#!/usr/bin/env node
/**
 * Builds src/BeagleTerm/beagle-term.ico from the SVGs in assets/icon/.
 *
 * Rendering goes through Playwright's Chromium — already a dev dependency for the E2E suite,
 * so this adds no new toolchain. ImageMagick/Inkscape are not installed on this machine and
 * requiring them would make the icon unbuildable for anyone who clones the repo.
 *
 * Two source drawings, not one: the small sizes use art drawn for them (see the comments in
 * beagle-term-small.svg). An .ico is a container of independent images, so this is what the
 * format is for.
 *
 * Usage:  node tools/icon/build-icon.mjs [--out <path>] [--png-dir <path>]
 */
import { readFile, writeFile, mkdir } from 'node:fs/promises';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { createRequire } from 'node:module';
import path from 'node:path';

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');

// Playwright lives in tests/playwright/node_modules, and a bare `import 'playwright'` resolves
// from THIS file's directory, not the cwd — so it is never found however you invoke the
// script. Resolve it against the package that actually depends on it.
const requireFromTests = createRequire(
  pathToFileURL(path.join(repoRoot, 'tests/playwright/package.json'))
);
// Playwright is CommonJS, so a dynamic import wraps its exports in `default`.
const playwright = await import(pathToFileURL(requireFromTests.resolve('playwright')).href);
const chromium = playwright.chromium ?? playwright.default?.chromium;
if (!chromium) throw new Error('could not load chromium from playwright');

const args = process.argv.slice(2);
const argVal = (name, fallback) => {
  const i = args.indexOf(name);
  return i >= 0 && args[i + 1] ? args[i + 1] : fallback;
};

const OUT_ICO = path.resolve(argVal('--out', path.join(repoRoot, 'src/BeagleTerm/beagle-term.ico')));
const PNG_DIR = path.resolve(argVal('--png-dir', path.join(repoRoot, 'assets/icon/png')));

/** Which drawing serves which size. 32 and below get the simplified art. */
const SIZES = [
  { size: 16, variant: 'small' },
  { size: 24, variant: 'small' },
  { size: 32, variant: 'small' },
  { size: 48, variant: 'full' },
  { size: 64, variant: 'full' },
  { size: 128, variant: 'full' },
  { size: 256, variant: 'full' },
];

/**
 * Renders an SVG at an exact pixel size on a transparent background.
 *
 * deviceScaleFactor is pinned to 1 and the viewport set to the target size: letting Chromium
 * pick either would silently produce a 2x image on a HiDPI host, and an .ico entry whose
 * declared size disagrees with its bitmap renders as garbage.
 */
async function renderPng(page, svg, size) {
  await page.setViewportSize({ width: size, height: size });
  await page.setContent(
    `<!doctype html><meta charset="utf-8">
     <style>
       html,body { margin:0; padding:0; background:transparent; }
       svg { display:block; width:${size}px; height:${size}px; }
     </style>
     ${svg}`,
    { waitUntil: 'load' }
  );
  return page.screenshot({ omitBackground: true, type: 'png' });
}

/**
 * Assembles PNG buffers into an .ico.
 *
 * Entries are stored as PNG rather than BMP — supported by Windows since Vista, and it keeps
 * the 256px entry from bloating the file to megabytes. Note the two format quirks that make
 * a hand-built .ico silently wrong:
 *   - a 256px image is written as 0 in the one-byte width/height fields
 *   - the directory is fixed at 6 + 16*N bytes, so every offset must account for the whole
 *     directory before the first image, not just the entries preceding it
 */
function buildIco(images) {
  const HEADER = 6;
  const ENTRY = 16;
  const dirSize = HEADER + ENTRY * images.length;

  const header = Buffer.alloc(HEADER);
  header.writeUInt16LE(0, 0); // reserved
  header.writeUInt16LE(1, 2); // 1 = icon
  header.writeUInt16LE(images.length, 4);

  const entries = [];
  let offset = dirSize;

  for (const { size, data } of images) {
    const e = Buffer.alloc(ENTRY);
    e.writeUInt8(size >= 256 ? 0 : size, 0); // width  (0 means 256)
    e.writeUInt8(size >= 256 ? 0 : size, 1); // height (0 means 256)
    e.writeUInt8(0, 2);   // palette count — 0 for truecolour
    e.writeUInt8(0, 3);   // reserved
    e.writeUInt16LE(1, 4);  // colour planes
    e.writeUInt16LE(32, 6); // bits per pixel
    e.writeUInt32LE(data.length, 8);
    e.writeUInt32LE(offset, 12);
    entries.push(e);
    offset += data.length;
  }

  return Buffer.concat([header, ...entries, ...images.map((i) => i.data)]);
}

const svgs = {
  full: await readFile(path.join(repoRoot, 'assets/icon/beagle-term.svg'), 'utf8'),
  small: await readFile(path.join(repoRoot, 'assets/icon/beagle-term-small.svg'), 'utf8'),
};

await mkdir(PNG_DIR, { recursive: true });
await mkdir(path.dirname(OUT_ICO), { recursive: true });

const browser = await chromium.launch();
const page = await browser.newPage();

const images = [];
for (const { size, variant } of SIZES) {
  const data = await renderPng(page, svgs[variant], size);
  images.push({ size, data });
  // Keep the PNGs: they are what you inspect when the icon looks wrong, and they feed
  // any future Linux/macOS packaging without re-deriving them from the .ico.
  await writeFile(path.join(PNG_DIR, `beagle-term-${size}.png`), data);
  console.log(`  ${String(size).padStart(3)}px  ${variant.padEnd(5)}  ${data.length} bytes`);
}

await browser.close();

await writeFile(OUT_ICO, buildIco(images));
console.log(`\nWrote ${OUT_ICO}`);
console.log(`PNGs  ${PNG_DIR}`);
