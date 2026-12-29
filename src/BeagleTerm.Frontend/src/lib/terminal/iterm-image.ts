/**
 * iTerm2 inline images (`OSC 1337;File=…:base64`) that iTerm2 draws and @xterm/addon-image 0.9.0
 * does not, put into the form the addon takes. Two programs need it (tests/playwright/cli-apps):
 *
 * - The protocol makes `size` optional and iTerm2 does not check it; the addon demands the exact number
 *   of decoded bytes. ranger states the length of the base64 text, chafa states nothing.
 * - chafa sends a TIFF; the addon knows PNG, JPEG and GIF. It becomes a PNG.
 *
 * The addon still draws and still judges everything else: a header it refuses, it goes on refusing.
 *
 * The daemon's screen decides from the same bytes whether an image is drawn and how large
 * (third_party/XTerm.NET/Images/InlineImageDecoder.cs). A rule changed here changes there, or text after
 * an image lands on other rows after a reattach. xterm.js hands on at most 10,000,000 characters of a
 * sequence; a longer one is the addon's alone, there as here.
 *
 * The addon's 0.10 beta ignores `size` as well, but takes no TIFF either.
 */

/** The addon's own handler of `OSC 1337`, as xterm.js drives it. */
export interface OscStreamHandler {
  start(): void;
  put(data: Uint32Array, start: number, end: number): void;
  end(success: boolean): boolean | Promise<boolean>;
}

/** The addon's image handler. It offers none in public; without one, images are the addon's alone. */
export function imageHandlerOf(addon: unknown): OscStreamHandler | null {
  const handlers = (addon as { _handlers?: unknown } | null)?._handlers;
  const handler = handlers instanceof Map ? (handlers.get('iip') as OscStreamHandler | undefined) : undefined;
  return handler && typeof handler.put === 'function' ? handler : null;
}

/**
 * Draws an image the addon would refuse as it stands. False when there is nothing to put right: the addon,
 * which has seen the same bytes, then does what it does.
 */
export function drawItermImage(handler: OscStreamHandler | null, data: string): boolean | Promise<boolean> {
  const image = handler && normalizeItermImage(data);
  if (!handler || !image) return false;
  handler.start();
  // Its decoder is made for the pieces xterm's parser hands on, at most 2^17 characters.
  const piece = new Uint32Array(1 << 16);
  for (let at = 0; at < image.length; at += piece.length) {
    const length = Math.min(piece.length, image.length - at);
    for (let i = 0; i < length; i++) piece[i] = image.charCodeAt(at + i);
    handler.put(piece, 0, length);
  }
  const drawn = handler.end(true);
  // A picture the browser cannot decode must not stop the terminal: xterm waits for this promise.
  return typeof drawn === 'boolean' ? true : drawn.then(() => true, () => true);
}

/** `data` (from `File=` on) as the addon takes it, or null when it already does or no change would help. */
export function normalizeItermImage(data: string): string | null {
  if (!data.startsWith('File=')) return null; // SetUserVar and iTerm2's other commands
  const colon = data.indexOf(':');
  if (colon < 0) return null;
  // Without its last `;`: an empty field would empty the one before it.
  const header = data.slice(0, colon).replace(/;$/, '');
  if (!/[=;]inline=0*[1-9]/.test(header)) return null; // a download, which nothing draws
  const body = data.slice(colon + 1);
  const png = tiffBodyToPng(body);
  if (png) return `${header};size=${png.length}:${toBase64(png)}`;
  const length = decodedLength(body);
  // A field given twice counts as given last, so a wrong size stays where it is and a malformed one is still refused.
  return length === 0 || length === declaredSize(header) ? null : `${header};size=${length}:${body}`;
}

function declaredSize(header: string): number | null {
  const sizes = [...header.matchAll(/[=;]size=(\d+)(?=;|$)/g)];
  return sizes.length ? Number(sizes[sizes.length - 1][1]) : null;
}

/** How many bytes a base64 text holds; 0 when it is none. Its characters are the addon's to check. */
function decodedLength(body: string): number {
  let chars = body.length;
  while (chars > 0 && body[chars - 1] === '=') chars--;
  return chars % 4 === 1 ? 0 : Math.floor((chars * 3) / 4);
}

function toBase64(bytes: Uint8Array): string {
  let text = '';
  for (let at = 0; at < bytes.length; at += 0x8000) text += String.fromCharCode(...bytes.subarray(at, at + 0x8000));
  return btoa(text);
}

/** `II*\0` and `MM\0*` in base64. */
const TIFF_START = /^(SUkqA|TU0AK)/;

function tiffBodyToPng(body: string): Uint8Array | null {
  if (!TIFF_START.test(body)) return null;
  let text: string;
  try {
    text = atob(body);
  } catch {
    return null;
  }
  return tiffToPng(Uint8Array.from(text, (c) => c.charCodeAt(0)));
}

/** Tags read from a TIFF directory; a longer one is not a terminal program's. */
const MAX_TAGS = 64;
/** The addon's pixelLimit. */
const PIXEL_LIMIT = 16_777_216;

/**
 * A TIFF as terminal programs write one: a single uncompressed strip of 8-bit RGB or RGBA, top row first.
 * Everything that decides is in the directory's own entries, because the daemon keeps no more of the file.
 */
export function tiffToPng(file: Uint8Array): Uint8Array | null {
  if (file.length < 8) return null;
  const view = new DataView(file.buffer, file.byteOffset, file.byteLength);
  const little = file[0] === 0x49;
  if (view.getUint16(2, little) !== 42) return null;
  const directory = view.getUint32(4, little);
  if (directory < 8 || directory + 2 > file.length) return null;
  const count = view.getUint16(directory, little);
  if (count > MAX_TAGS || directory + 2 + count * 12 > file.length) return null;

  const tags = new Map<number, number>();
  for (let i = 0; i < count; i++) {
    const at = directory + 2 + i * 12;
    const type = view.getUint16(at + 2, little);
    // SHORT and LONG, one of them: anything longer is a list kept elsewhere in the file.
    if (view.getUint32(at + 4, little) !== 1 || (type !== 3 && type !== 4)) continue;
    tags.set(view.getUint16(at, little), type === 3 ? view.getUint16(at + 8, little) : view.getUint32(at + 8, little));
  }

  const width = tags.get(256) ?? 0;
  const height = tags.get(257) ?? 0;
  const samples = tags.get(277) ?? 0;
  const offset = tags.get(273);
  const plain = (tags.get(259) ?? 1) === 1 && tags.get(262) === 2 && (tags.get(274) ?? 1) === 1 && (tags.get(284) ?? 1) === 1;
  if (!plain || (samples !== 3 && samples !== 4) || offset === undefined) return null;
  if (width < 1 || height < 1 || width * height >= PIXEL_LIMIT) return null;
  const bytes = width * height * samples; // which 8 bits a sample make, and nothing else
  if (tags.get(279) !== bytes || offset + bytes > file.length) return null;
  return encodePng(width, height, file.subarray(offset, offset + bytes), samples, tags.get(338) ?? 0);
}

/** What a TIFF's fourth sample is (ExtraSamples): colours already multiplied by it, or plain alpha; else unknown. */
const ASSOCIATED = 1, UNASSOCIATED = 2;

function encodePng(width: number, height: number, pixels: Uint8Array, samples: number, extra: number): Uint8Array {
  const alpha = samples === 4 && (extra === ASSOCIATED || extra === UNASSOCIATED);
  const out = alpha ? 4 : 3;
  const row = 1 + width * out;
  const raw = new Uint8Array(row * height); // each row starts with filter 0
  for (let y = 0, from = 0; y < height; y++) {
    for (let x = 0, to = y * row + 1; x < width; x++, from += samples, to += out) {
      const a = pixels[from + 3];
      for (let c = 0; c < 3; c++) {
        const value = pixels[from + c];
        raw[to + c] = extra === ASSOCIATED && alpha && a > 0 ? Math.min(255, Math.round((value * 255) / a)) : value;
      }
      if (alpha) raw[to + 3] = a;
    }
  }

  const header = new Uint8Array(13);
  const view = new DataView(header.buffer);
  view.setUint32(0, width);
  view.setUint32(4, height);
  header.set([8, alpha ? 6 : 2, 0, 0, 0], 8);
  return concat([
    Uint8Array.of(0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a),
    chunk('IHDR', header),
    chunk('IDAT', zlibStored(raw)),
    chunk('IEND', new Uint8Array(0))
  ]);
}

/** A zlib stream that stores its data: it is read again at once, so compressing it would only cost time. */
function zlibStored(data: Uint8Array): Uint8Array {
  const parts: Uint8Array[] = [Uint8Array.of(0x78, 0x01)];
  for (let at = 0; at < data.length; at += 0xffff) {
    const block = data.subarray(at, at + 0xffff);
    const last = at + block.length === data.length ? 1 : 0;
    parts.push(Uint8Array.of(last, block.length & 255, block.length >> 8, ~block.length & 255, (~block.length >> 8) & 255), block);
  }
  let a = 1, b = 0;
  for (let i = 0; i < data.length; ) {
    // 5552: the most bytes whose sums stay below 2^32.
    for (const end = Math.min(i + 5552, data.length); i < end; i++) b += a += data[i];
    a %= 65521;
    b %= 65521;
  }
  parts.push(uint32(((b << 16) | a) >>> 0));
  return concat(parts);
}

function chunk(type: string, data: Uint8Array): Uint8Array {
  const body = concat([Uint8Array.from(type, (c) => c.charCodeAt(0)), data]);
  return concat([uint32(data.length), body, uint32(crc32(body))]);
}

const CRC_TABLE = Uint32Array.from({ length: 256 }, (_, n) => {
  for (let bit = 0; bit < 8; bit++) n = n & 1 ? (n >>> 1) ^ 0xedb88320 : n >>> 1;
  return n;
});

function crc32(data: Uint8Array): number {
  let crc = 0xffffffff;
  for (let i = 0; i < data.length; i++) crc = CRC_TABLE[(crc ^ data[i]) & 255] ^ (crc >>> 8);
  return (crc ^ 0xffffffff) >>> 0;
}

function uint32(n: number): Uint8Array {
  return Uint8Array.of(n >>> 24, n >>> 16, n >>> 8, n);
}

function concat(parts: Uint8Array[]): Uint8Array {
  const all = new Uint8Array(parts.reduce((sum, p) => sum + p.length, 0));
  let at = 0;
  for (const p of parts) {
    all.set(p, at);
    at += p.length;
  }
  return all;
}
