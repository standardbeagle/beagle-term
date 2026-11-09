import { describe, expect, it } from 'vitest';
import { OSC52_MAX_BYTES, parseOsc52 } from './osc52';

const b64 = (s: string) => btoa(String.fromCharCode(...new TextEncoder().encode(s)));

describe('parseOsc52', () => {
  it('decodes a set, whatever selection it names', () => {
    expect(parseOsc52(`c;${b64('hello')}`)).toBe('hello');
    expect(parseOsc52(`;${b64('x')}`)).toBe('x');
  });
  it('decodes UTF-8', () => {
    expect(parseOsc52(`c;${b64('héllo ✓')}`)).toBe('héllo ✓');
  });
  it('refuses a query, an empty set and malformed payloads', () => {
    expect(parseOsc52('c;?')).toBeUndefined();
    expect(parseOsc52('c;')).toBeUndefined();
    expect(parseOsc52('nonsense')).toBeUndefined();
    expect(parseOsc52('c;!!!not base64!!!')).toBeUndefined();
    expect(parseOsc52(`c;${btoa('\xff\xfe')}`)).toBeUndefined();
  });
  it('refuses a payload over the cap', () => {
    expect(parseOsc52(`c;${btoa('a'.repeat(OSC52_MAX_BYTES + 1))}`)).toBeUndefined();
    expect(parseOsc52(`c;${btoa('a'.repeat(OSC52_MAX_BYTES))}`)).toHaveLength(OSC52_MAX_BYTES);
  });
});
