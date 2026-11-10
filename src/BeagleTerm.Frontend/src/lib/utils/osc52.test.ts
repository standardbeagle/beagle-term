import { describe, expect, it } from 'vitest';
import { OSC52_MAX_BYTES, encodeOsc52Reply, isClipboardPolicy, parseOsc52Request } from './osc52';

const b64 = (s: string) => btoa(String.fromCharCode(...new TextEncoder().encode(s)));
const text = (data: string) => {
  const r = parseOsc52Request(data);
  return r?.kind === 'write' ? r.text : undefined;
};

describe('parseOsc52Request', () => {
  it('decodes a set, whatever selection it names', () => {
    expect(text(`c;${b64('hello')}`)).toBe('hello');
    expect(parseOsc52Request(`;${b64('x')}`)).toEqual({ kind: 'write', selection: 'c', text: 'x' });
    expect(parseOsc52Request(`p;${b64('x')}`)).toMatchObject({ selection: 'p' });
  });
  it('decodes UTF-8', () => {
    expect(text(`c;${b64('héllo ✓')}`)).toBe('héllo ✓');
  });
  it('reports a query as a read of the named selection', () => {
    expect(parseOsc52Request('c;?')).toEqual({ kind: 'read', selection: 'c' });
    expect(parseOsc52Request(';?')).toEqual({ kind: 'read', selection: 'c' });
  });
  it('refuses an empty set and malformed payloads', () => {
    expect(parseOsc52Request('c;')).toBeUndefined();
    expect(parseOsc52Request('nonsense')).toBeUndefined();
    expect(parseOsc52Request('c;!!!not base64!!!')).toBeUndefined();
    expect(parseOsc52Request(`c;${btoa('\xff\xfe')}`)).toBeUndefined();
  });
  it('refuses a payload over the cap', () => {
    expect(text(`c;${btoa('a'.repeat(OSC52_MAX_BYTES + 1))}`)).toBeUndefined();
    expect(text(`c;${btoa('a'.repeat(OSC52_MAX_BYTES))}`)).toHaveLength(OSC52_MAX_BYTES);
  });
});

describe('encodeOsc52Reply', () => {
  it('round-trips through the parser, for any selection', () => {
    const reply = encodeOsc52Reply('c', 'héllo ✓');
    expect(reply.startsWith('\x1b]52;c;') && reply.endsWith('\x1b\\')).toBe(true);
    expect(text(reply.slice(5, -2))).toBe('héllo ✓');
  });
  it('answers a refusal with an empty payload', () => {
    expect(encodeOsc52Reply('p', '')).toBe('\x1b]52;p;\x1b\\');
  });
  it('never replies with more than the cap', () => {
    const reply = encodeOsc52Reply('c', 'a'.repeat(OSC52_MAX_BYTES + 100));
    expect(text(reply.slice(5, -2))).toHaveLength(OSC52_MAX_BYTES);
  });
});

describe('isClipboardPolicy', () => {
  it('accepts exactly the three policies', () => {
    for (const ok of ['allow', 'ask', 'deny']) expect(isClipboardPolicy(ok)).toBe(true);
    for (const bad of ['', 'Allow', null, undefined, 1]) expect(isClipboardPolicy(bad)).toBe(false);
  });
});
