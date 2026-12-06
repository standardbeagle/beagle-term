import { describe, expect, it } from 'vitest';
import { encodeQr, qrSvgPath } from './qr-code';

// Decoded with OpenCV's QRCodeDetector when written: "hello" at version 1, boosted to level H, mask 6.
const HELLO = [
  '111111100000101111111',
  '100000100000001000001',
  '101110101101001011101',
  '101110101010001011101',
  '101110100011101011101',
  '100000100010001000001',
  '111111101010101111111',
  '000000000111000000000',
  '000110110111000001100',
  '101001010110001111100',
  '110101101101010100111',
  '110011010100110110100',
  '010011111000001111010',
  '000000001010111001010',
  '111111101010001000100',
  '100000100111010001111',
  '101110101010100011011',
  '101110101011110010000',
  '101110100011011111111',
  '100000100111111111111',
  '111111100010010000000'
];

describe('qr-code', () => {
  it('encodes a known symbol module for module', () => {
    const qr = encodeQr('hello', 'M');
    expect([qr.version, qr.ecc, qr.mask]).toEqual([1, 'H', 6]);
    expect(qr.modules.map((r) => r.map((c) => (c ? '1' : '0')).join(''))).toEqual(HELLO);
  });

  it('fits a pairing URL in a small symbol', () => {
    const qr = encodeQr('https://mybox.tail1234.ts.net:8443/pair#c=0123456789abcdefghjkmnpqrs', 'M');
    expect(qr.version).toBe(5);
    expect(qr.size).toBe(37);
  });

  it('refuses text too long for version 40', () => {
    expect(() => encodeQr('x'.repeat(3000), 'H')).toThrow();
  });

  it('draws one path with a quiet zone', () => {
    const { viewBox, d } = qrSvgPath(encodeQr('hello'));
    expect(viewBox).toBe('0 0 29 29');
    expect(d.startsWith('M4,4h1v1h-1z')).toBe(true);
  });
});
