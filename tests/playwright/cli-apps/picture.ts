import { deflateSync } from 'node:zlib';

/**
 * The test picture: four solid quarters, red and green above blue and yellow. A program that shows it puts four colours
 * in four places, which a test can check on the screen whatever the size, the scaling or the protocol.
 */
export function quarterPicture(width = 320, height = 240): Buffer {
  const rows: Buffer[] = [];
  for (let y = 0; y < height; y++) {
    const row = Buffer.alloc(1 + width * 3); // filter byte 0, then RGB
    for (let x = 0; x < width; x++) {
      row.set(quarterColour(x / width, y / height), 1 + x * 3);
    }
    rows.push(row);
  }
  const header = Buffer.alloc(13);
  header.writeUInt32BE(width, 0);
  header.writeUInt32BE(height, 4);
  header.set([8, 2, 0, 0, 0], 8); // 8 bits, RGB
  return Buffer.concat([
    Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
    chunk('IHDR', header),
    chunk('IDAT', deflateSync(Buffer.concat(rows))),
    chunk('IEND', Buffer.alloc(0)),
  ]);
}

function quarterColour(x: number, y: number): number[] {
  const left = x < 0.5;
  return y < 0.5 ? (left ? [255, 0, 0] : [0, 255, 0]) : left ? [0, 0, 255] : [255, 255, 0];
}

/** The same picture as the TIFF chafa 1.18 sends: plain RGBA pixels, and the directory behind them. */
export function quarterTiff(width = 320, height = 240): Buffer {
  const pixels = Buffer.alloc(width * height * 4, 255);
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) pixels.set(quarterColour(x / width, y / height), (y * width + x) * 4);
  }
  const SHORT = 3, LONG = 4, behind = 8 + pixels.length;
  const entries = [
    [256, LONG, 1, width], [257, LONG, 1, height],
    [258, SHORT, 4, behind + 2 + 11 * 12 + 4], // 8 bits a sample, four times, at the very end
    [262, SHORT, 1, 2], [273, LONG, 1, 8], [274, SHORT, 1, 1], [277, SHORT, 1, 4],
    [278, LONG, 1, height], [279, LONG, 1, pixels.length], [284, SHORT, 1, 1], [338, SHORT, 1, 2],
  ];
  const header = Buffer.from([0x49, 0x49, 42, 0, 0, 0, 0, 0]);
  header.writeUInt32LE(behind, 4);
  const directory = Buffer.alloc(2 + entries.length * 12 + 4 + 8);
  directory.writeUInt16LE(entries.length, 0);
  entries.forEach(([tag, type, count, value], i) => {
    directory.writeUInt16LE(tag, 2 + i * 12);
    directory.writeUInt16LE(type, 4 + i * 12);
    directory.writeUInt32LE(count, 6 + i * 12);
    directory.writeUInt32LE(value, 10 + i * 12);
  });
  for (let i = 0; i < 4; i++) directory.writeUInt16LE(8, directory.length - 8 + i * 2);
  return Buffer.concat([header, pixels, directory]);
}

function chunk(type: string, data: Buffer): Buffer {
  const body = Buffer.concat([Buffer.from(type, 'latin1'), data]);
  const out = Buffer.alloc(body.length + 8);
  out.writeUInt32BE(data.length, 0);
  body.copy(out, 4);
  out.writeUInt32BE(crc32(body), body.length + 4);
  return out;
}

function crc32(data: Buffer): number {
  let crc = 0xffffffff;
  for (const byte of data) {
    crc ^= byte;
    for (let bit = 0; bit < 8; bit++) crc = crc & 1 ? (crc >>> 1) ^ 0xedb88320 : crc >>> 1;
  }
  return (crc ^ 0xffffffff) >>> 0;
}

/**
 * What the screen shows of it: a letter per cell. `R G B Y` a cell an image covers, `r g b y` a cell a program coloured
 * itself (block characters), `.` anything else.
 */
export type Grid = string[];

/** 'shown', or what is wrong with the picture in `grid`. `how`: as an image, or as coloured cells. */
export function judgePicture(grid: Grid, how: 'image' | 'cells'): string {
  const letters = how === 'image' ? ['R', 'G', 'B', 'Y'] : ['r', 'g', 'b', 'y'];
  const centres = letters.map((letter) => {
    let n = 0, x = 0, y = 0;
    grid.forEach((row, r) => [...row].forEach((c, col) => { if (c === letter) { n++; x += col; y += r; } }));
    return n < 2 ? null : { x: x / n, y: y / n };
  });
  const absent = letters.filter((_, i) => !centres[i]);
  if (absent.length) return `no ${absent.join(', ')} in the picture`;
  const [red, green, blue, yellow] = centres as { x: number; y: number }[];
  const placed = red.x < green.x && blue.x < yellow.x && red.y < blue.y && green.y < yellow.y;
  return placed ? 'shown' : 'the quarters are not where they belong';
}
