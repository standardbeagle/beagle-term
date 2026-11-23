import { describe, it, expect } from 'vitest';
import { base64ToBytes, base64ToBytesFallback } from './base64';
import { bytesToBase64 } from '$lib/stores/process.svelte';

describe.each([
  ['base64ToBytes', base64ToBytes],
  ['the fallback', base64ToBytesFallback]
])('%s', (_, decode) => {
  it('gives back every byte value, high bit included', () => {
    const all = Uint8Array.from({ length: 256 }, (_, i) => i);
    expect(decode(bytesToBase64(all))).toEqual(all);
  });

  it('keeps a UTF-8 sequence byte-exact, so xterm reassembles it', () => {
    const bytes = new TextEncoder().encode('● Update(src/x.ts) ⎿ 漢字 🙂\r\n');
    expect(decode(bytesToBase64(bytes))).toEqual(bytes);
  });

  it('decodes an empty chunk to no bytes', () => {
    expect(decode('')).toEqual(new Uint8Array(0));
  });

  it('decodes a chunk the size the daemon sends', () => {
    const big = Uint8Array.from({ length: 32 * 1024 }, (_, i) => (i * 31) & 0xff);
    expect(decode(bytesToBase64(big))).toEqual(big);
  });
});
