import { inflateSync } from 'node:zlib';
import { describe, expect, it } from 'vitest';
import { drawItermImage, imageHandlerOf, normalizeItermImage, tiffToPng, type OscStreamHandler } from './iterm-image';

const base64 = (bytes: Uint8Array) => Buffer.from(bytes).toString('base64');

interface TiffOptions { little?: boolean; samples?: number; extra?: number; tags?: Record<number, number>; without?: number[] }

/** A TIFF laid out as chafa 1.18 writes it: header, pixels, and only then the directory. */
function tiff(width: number, height: number, pixels: number[], o: TiffOptions = {}): Uint8Array {
  const { little = true, samples = 4, extra = 2 } = o;
  const entries = new Map<number, number>([
    [256, width], [257, height], [262, 2], [273, 8], [274, 1], [277, samples], [278, height], [279, pixels.length], [284, 1]
  ]);
  if (samples === 4) entries.set(338, extra);
  for (const [tag, value] of Object.entries(o.tags ?? {})) entries.set(Number(tag), value);
  for (const tag of o.without ?? []) entries.delete(tag);
  const directory = 8 + pixels.length;
  const file = new Uint8Array(directory + 2 + (entries.size + 1) * 12 + 4);
  const view = new DataView(file.buffer);
  file.set(little ? [0x49, 0x49] : [0x4d, 0x4d]);
  view.setUint16(2, 42, little);
  view.setUint32(4, directory, little);
  file.set(pixels, 8);
  view.setUint16(directory, entries.size + 1, little);
  let at = directory + 2;
  const entry = (tag: number, count: number, value: number) => {
    view.setUint16(at, tag, little);
    view.setUint16(at + 2, 4, little);
    view.setUint32(at + 4, count, little);
    view.setUint32(at + 8, value, little);
    at += 12;
  };
  entry(258, samples, 0); // BitsPerSample: a list elsewhere in the file, which is not read
  for (const [tag, value] of entries) entry(tag, 1, value);
  return file;
}

/** What a PNG holds: its size, colour type and pixel bytes. Fails on a wrong checksum of the data. */
function readPng(png: Uint8Array) {
  const buffer = Buffer.from(png);
  expect(buffer.subarray(0, 8).toString('latin1')).toBe('\x89PNG\r\n\x1a\n');
  const chunks = new Map<string, Buffer>();
  for (let at = 8; at < buffer.length; ) {
    const length = buffer.readUInt32BE(at);
    chunks.set(buffer.toString('latin1', at + 4, at + 8), buffer.subarray(at + 8, at + 8 + length));
    at += 12 + length;
  }
  const header = chunks.get('IHDR')!;
  const width = header.readUInt32BE(0), height = header.readUInt32BE(4), colour = header[9];
  const row = 1 + width * (colour === 6 ? 4 : 3);
  const raw = inflateSync(chunks.get('IDAT')!); // checks adler32
  expect(raw.length).toBe(row * height);
  const pixels = Array.from({ length: height }, (_, y) => [...raw.subarray(y * row + 1, (y + 1) * row)]).flat();
  return { width, height, colour, pixels, header: buffer.subarray(8, 33), chunks };
}

const RED = [255, 0, 0, 255], BLUE = [0, 0, 255, 128];

describe('an image header the addon refuses', () => {
  const file = new Uint8Array(100).fill(7);
  const body = base64(file);

  it('is given the size it leaves out', () => {
    expect(normalizeItermImage(`File=inline=1;width=5:${body}`)).toBe(`File=inline=1;width=5;size=100:${body}`);
  });

  it('is given the right size for the length of its base64 text, which ranger sends', () => {
    expect(normalizeItermImage(`File=inline=1;preserveAspectRatio=0;size=${body.length};width=40px:${body}`))
      .toBe(`File=inline=1;preserveAspectRatio=0;size=${body.length};width=40px;size=100:${body}`);
  });

  it.each([98, 99, 100])('counts %i bytes, padded or not', (length) => {
    const text = base64(new Uint8Array(length));
    expect(normalizeItermImage(`File=inline=1:${text}`)).toContain(`;size=${length}:`);
    expect(normalizeItermImage(`File=inline=1:${text.replace(/=+$/, '')}`)).toContain(`;size=${length}:`);
  });

  it('does not lose its last field to an empty one', () => {
    expect(normalizeItermImage(`File=inline=1;:${body}`)).toBe(`File=inline=1;size=100:${body}`);
  });

  it.each([
    ['is right already', `File=inline=1;size=100:${body}`],
    ['is a download', `File=name=Zm9v:${body}`],
    ['is a download that says so', `File=inline=0:${body}`],
    ['has no data', 'File=inline=1:'],
    ['is not finished', 'File=inline=1'],
    ['is not base64', 'File=inline=1:AAAAA'],
    ['is another command', 'SetUserVar=a=b']
  ])('is left alone when it %s', (_, data) => {
    expect(normalizeItermImage(data)).toBeNull();
  });
});

describe('a TIFF', () => {
  it.each([true, false])('becomes a PNG of the same pixels (little endian: %s)', (little) => {
    const png = readPng(tiffToPng(tiff(2, 2, [...RED, ...BLUE, ...BLUE, ...RED], { little }))!);
    expect(png).toMatchObject({ width: 2, height: 2, colour: 6, pixels: [...RED, ...BLUE, ...BLUE, ...RED] });
    // The one fixed part, against a checksum computed elsewhere (python: zlib.crc32).
    expect([...png.header.subarray(-4)]).toEqual([0x72, 0xb6, 0x0d, 0x24]);
  });

  it('may have no transparency', () => {
    expect(readPng(tiffToPng(tiff(1, 2, [1, 2, 3, 4, 5, 6], { samples: 3 }))!))
      .toMatchObject({ width: 1, height: 2, colour: 2, pixels: [1, 2, 3, 4, 5, 6] });
  });

  it('has its colours divided by the alpha they were multiplied by', () => {
    expect(readPng(tiffToPng(tiff(2, 1, [50, 0, 100, 128, 0, 0, 0, 0], { extra: 1 }))!).pixels)
      .toEqual([100, 0, 199, 128, 0, 0, 0, 0]);
  });

  it('of many blocks is whole', () => {
    const pixels = Array.from({ length: 200 * 100 * 4 }, (_, i) => (i * 31) & 255);
    expect(readPng(tiffToPng(tiff(200, 100, pixels))!).pixels).toEqual(pixels);
  });

  it.each<[string, TiffOptions]>([
    ['compressed', { tags: { 259: 5 } }],
    ['not RGB', { tags: { 262: 1 } }],
    ['turned', { tags: { 274: 6 } }],
    ['in separate planes', { tags: { 284: 2 } }],
    ['of another sample size', { tags: { 256: 1 } }],
    ['without its pixels in the file', { tags: { 273: 4000 } }],
    ['without a width', { without: [256] }],
    ['too large', { tags: { 256: 1 << 20, 257: 1 << 20 } }]
  ])('%s is left to the addon', (_, options) => {
    expect(tiffToPng(tiff(2, 1, [...RED, ...BLUE], options))).toBeNull();
  });

  it('cut short anywhere is refused, never read past its end', () => {
    const file = tiff(2, 1, [...RED, ...BLUE]);
    for (let length = 0; length < file.length - 16; length++) expect(tiffToPng(file.subarray(0, length))).toBeNull();
  });

  it('without a size is sent on as a PNG with one', () => {
    const sent = normalizeItermImage(`File=inline=1;width=2:${base64(tiff(2, 1, [...RED, ...BLUE]))}`)!;
    const [, size, body] = /^File=inline=1;width=2;size=(\d+):(.*)$/.exec(sent)!;
    const png = Buffer.from(body, 'base64');
    expect(png.length).toBe(Number(size));
    expect(readPng(png).pixels).toEqual([...RED, ...BLUE]);
  });
});

describe('drawing', () => {
  function addon(end: () => boolean | Promise<boolean> = () => true) {
    const seen: string[] = [];
    let text = '';
    const handler: OscStreamHandler = {
      start: () => { text = ''; },
      put: (data, start, stop) => { for (let i = start; i < stop; i++) text += String.fromCharCode(data[i]); },
      end: () => { seen.push(text); return end(); }
    };
    return { handler, seen };
  }

  it('hands the addon the whole image, however long', () => {
    const { handler, seen } = addon();
    const body = base64(new Uint8Array(150_000).map((_, i) => i));
    expect(drawItermImage(handler, `File=inline=1:${body}`)).toBe(true);
    expect(seen).toEqual([`File=inline=1;size=150000:${body}`]);
  });

  it('holds the terminal until the picture is there, also when it cannot be decoded', async () => {
    const drawn = drawItermImage(addon(() => Promise.reject(new Error('no picture'))).handler, 'File=inline=1:AAAA');
    expect(drawn).toBeInstanceOf(Promise);
    await expect(drawn).resolves.toBe(true);
  });

  it('leaves the addon what it can take, and everything when the addon has no handler', () => {
    const { handler, seen } = addon();
    expect(drawItermImage(handler, 'File=inline=1;size=3:AAAA')).toBe(false);
    expect(seen).toEqual([]);
    expect(drawItermImage(null, 'File=inline=1:AAAA')).toBe(false);
  });

  it('finds the handler of the addon', () => {
    const { handler } = addon();
    expect(imageHandlerOf({ _handlers: new Map([['iip', handler]]) })).toBe(handler);
    for (const other of [null, {}, { _handlers: new Map() }, { _handlers: 1 }]) expect(imageHandlerOf(other)).toBeNull();
  });
});
