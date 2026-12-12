// Renders the social preview image (public/og/beagle-term.png, 1200x630) from src/brand/og.svg, inlining the
// mark and the Standard Beagle lockup that src/brand/brand.mjs names in assets/icon/. Run it after the
// mark, the colours or the wording change:   npm run og
// The PNG is committed so the build does not depend on the fonts of whichever machine runs it.
import { readFile, writeFile } from 'node:fs/promises';
import sharp from 'sharp';
import { brand } from '../src/brand/brand.mjs';

const root = new URL('../', import.meta.url);

/** An SVG file as a nested <svg> placed at x,y,w,h, with its ids prefixed so two files cannot collide. */
async function nested(path, prefix, x, y, w, h) {
  let svg = (await readFile(new URL(path, root), 'utf-8')).replace(/<!--[\s\S]*?-->/g, '').replace(/<\?xml[^>]*>/, '');
  const ids = [...svg.matchAll(/\bid="([^"]+)"/g)].map((m) => m[1]);
  for (const id of ids) {
    svg = svg
      .replaceAll(`id="${id}"`, `id="${prefix}-${id}"`)
      .replaceAll(`url(#${id})`, `url(#${prefix}-${id})`)
      .replaceAll(`href="#${id}"`, `href="#${prefix}-${id}"`);
  }
  const viewBox = svg.match(/viewBox="([^"]+)"/)?.[1];
  return svg.replace(/<svg[^>]*>/, `<svg x="${x}" y="${y}" width="${w}" height="${h}" viewBox="${viewBox}">`);
}

const og = (await readFile(new URL('src/brand/og.svg', root), 'utf-8'))
  .replace('<!--MARK-->', await nested(brand.assets.mark, 'mark', 760, 135, 360, 360))
  .replace('<!--LOCKUP-->', await nested(brand.assets.lockup, 'lockup', 72, 64, 266, 70));
const png = await sharp(Buffer.from(og)).png({ compressionLevel: 9 }).toBuffer();
await writeFile(new URL('public/og/beagle-term.png', root), png);
console.log(`public/og/beagle-term.png: ${png.length} bytes`);
