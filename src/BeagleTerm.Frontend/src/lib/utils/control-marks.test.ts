import { describe, expect, it } from 'vitest';
import { showControls, showPath } from './control-marks';

describe('showPath', () => {
  it.each([
    ['/work/My Backups', '/work/My Backups'],
    ['C:\\Users\\dev\\OneDrive - Work', 'C:\\Users\\dev\\OneDrive - Work'],
    ['/work/a\n\tb', '/work/a⟨U+000A⟩⟨U+0009⟩b'],
    ['/work/a   b', '/work/a⟨3 spaces⟩b'],
    ['/work/a /b ', '/work/a⟨1 space⟩/b⟨1 space⟩'],
    ['/work/ a', '/work/⟨1 space⟩a']
  ])('%j reads %j', (path, shown) => expect(showPath(path)).toBe(shown));

  it.each(['\u00a0', '\u1680', '\u2003', '\u202f', '\u205f', '\u3000', '\u202e', '\u{1d173}'])('marks the blank or hidden %j', (c) => {
    const code = c.codePointAt(0)!.toString(16).toUpperCase().padStart(4, '0');
    expect(showPath(`/work/a${c}b`).replaceAll('\u200e', '')).toBe(`/work/a⟨U+${code}⟩b`);
  });

  it('keeps names in a right-to-left script in their order', () => {
    expect(showPath('/\u05d0/\u05d1')).toBe('/\u200e\u05d0/\u200e\u05d1');
  });
});

it.each(['\u{13430}', '\u{1bca0}', '\u{1d17a}'])('showControls marks %j', (c) => {
  expect(showControls(`a${c}b`)).toMatch(/^a⟨U\+[0-9A-F]+⟩b$/);
});
