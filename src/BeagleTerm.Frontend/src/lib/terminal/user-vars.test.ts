import { describe, it, expect } from 'vitest';
import {
  parseSetUserVar,
  createUserVars,
  sanitizeTerminalText,
  MAX_USER_VARS,
  MAX_USER_VAR_VALUE,
  MAX_USER_VAR_PAYLOAD
} from './user-vars';

const b64 = (s: string) => btoa(String.fromCharCode(...new TextEncoder().encode(s)));

describe('OSC 1337 SetUserVar', () => {
  it('decodes a base64 UTF-8 value', () => {
    expect(parseSetUserVar(`SetUserVar=WEZTERM_PROG=${b64('nvim ü')}`)).toEqual({ name: 'WEZTERM_PROG', value: 'nvim ü' });
  });

  it('an empty value is an unset', () => {
    expect(parseSetUserVar('SetUserVar=branch=')).toEqual({ name: 'branch', value: '' });
  });

  it('leaves other 1337 sub-commands alone', () => {
    expect(parseSetUserVar('File=inline=1:AAAA')).toBeNull();
    expect(parseSetUserVar('CurrentDir=/tmp')).toBeNull();
  });

  it('refuses malformed names, bad base64 and invalid UTF-8', () => {
    expect(parseSetUserVar(`SetUserVar==${b64('x')}`)).toBeNull();
    expect(parseSetUserVar(`SetUserVar=bad name=${b64('x')}`)).toBeNull();
    expect(parseSetUserVar(`SetUserVar=${'n'.repeat(65)}=${b64('x')}`)).toBeNull();
    expect(parseSetUserVar('SetUserVar=x=!!!')).toBeNull();
    expect(parseSetUserVar(`SetUserVar=x=${btoa('\xff\xfe')}`)).toBeNull();
  });

  it('refuses an oversized payload before decoding it', () => {
    expect(parseSetUserVar(`SetUserVar=x=${'A'.repeat(MAX_USER_VAR_PAYLOAD)}`)).toBeNull();
  });

  it('strips control and bidi-override characters and clamps the value', () => {
    const v = parseSetUserVar(`SetUserVar=x=${b64('a\x1b[31mb‮c\x07')}`);
    expect(v?.value).toBe('a[31mbc');
    const long = parseSetUserVar(`SetUserVar=x=${b64('y'.repeat(2000))}`);
    expect(long?.value.length).toBe(MAX_USER_VAR_VALUE);
  });

  it('sanitizeTerminalText removes C1 controls too', () => {
    expect(sanitizeTerminalText('\u009b2Jok', 10)).toBe('2Jok');
  });
});

describe('user variable store', () => {
  it('sets, updates and unsets', () => {
    const s = createUserVars();
    expect(s.apply({ name: 'a', value: '1' })).toBe(true);
    expect(s.apply({ name: 'a', value: '1' })).toBe(false);
    expect(s.apply({ name: 'a', value: '2' })).toBe(true);
    expect(s.snapshot()).toEqual({ a: '2' });
    expect(s.apply({ name: 'a', value: '' })).toBe(true);
    expect(s.get('a')).toBeUndefined();
  });

  it('refuses new names past the cap instead of evicting', () => {
    const s = createUserVars();
    for (let i = 0; i < MAX_USER_VARS; i++) s.apply({ name: `v${i}`, value: 'x' });
    expect(s.apply({ name: 'extra', value: 'x' })).toBe(false);
    expect(s.get('v0')).toBe('x');
    expect(s.apply({ name: 'v0', value: 'y' })).toBe(true);
  });
});
