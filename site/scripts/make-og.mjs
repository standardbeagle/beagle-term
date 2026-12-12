// Renders the social preview image (public/og/beagle-term.png, 1200x630) from src/brand/og.svg, with the
// logo from src/brand/logo.svg inlined. Run it after changing the logo, colours or wording:
//   node scripts/make-og.mjs
// The PNG is committed so the build does not depend on the fonts of whichever machine runs it.
import { readFile, writeFile } from 'node:fs/promises';
import sharp from 'sharp';

const root = new URL('../', import.meta.url);
const logo = (await readFile(new URL('src/brand/logo.svg', root), 'utf-8'))
  .replace(/<!--[\s\S]*?-->/g, '')
  .replace(/<svg[^>]*>/, '<svg x="760" y="135" width="360" height="360" viewBox="0 0 256 256">');
const og = (await readFile(new URL('src/brand/og.svg', root), 'utf-8')).replace('<!--LOGO-->', logo);
const png = await sharp(Buffer.from(og)).png({ compressionLevel: 9 }).toBuffer();
await writeFile(new URL('public/og/beagle-term.png', root), png);
console.log(`public/og/beagle-term.png: ${png.length} bytes`);
